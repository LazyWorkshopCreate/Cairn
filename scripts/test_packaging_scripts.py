"""Check the installer and deployment contracts without installing services."""

import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import subprocess
import tempfile
import unittest
import zipfile
import xml.etree.ElementTree as ET

from package_skill import PLATFORMS, required_entries
from validate_release_assets import CMAP_INVENTORY, validate

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8")


def resolve_bash():
    if os.name != "nt":
        return "bash"
    candidates = [
        os.environ.get("BASH"),
        r"C:\Program Files\Git\bin\bash.exe",
        r"C:\Program Files\Git\usr\bin\bash.exe",
        *[str(Path(entry) / "bash.exe") for entry in os.environ.get("PATH", "").split(os.pathsep) if entry],
    ]
    for candidate in candidates:
        if not candidate:
            continue
        path = Path(candidate)
        if path.is_file() and "system32" not in {part.lower() for part in path.parts}:
            return str(path)
    return "bash"


class PackagingTests(unittest.TestCase):
    def test_shell_syntax(self):
        bash = resolve_bash()
        scripts = [*ROOT.glob("deploy/**/*.sh"), *ROOT.glob("scripts/*.sh"), *ROOT.glob(".github/scripts/*.sh")]
        scripts += [ROOT / name for name in ("deploy/macos/scripts/preinstall", "deploy/macos/scripts/postinstall", "deploy/linux/postinst", "deploy/linux/prerm", "deploy/linux/postrm")]
        for script in scripts:
            with self.subTest(script=script.name):
                subprocess.run([bash, "-n", script.as_posix()], check=True)

    def test_database_is_internal(self):
        compose = read("deploy/compose.yaml")
        postgres = compose.split("\n  postgres:\n", 1)[1].split("\nnetworks:", 1)[0]
        self.assertIn("image: postgres:18", postgres)
        self.assertIn("user: postgres", postgres)
        self.assertIn("networks: [database]", postgres)
        self.assertNotIn("ports:", postgres)
        self.assertRegex(compose, r"(?s)\n  database:\n    driver: bridge\n    internal: true")
        self.assertIn("127.0.0.1:18760:18760", compose)
        self.assertIn("CAIRN_DB_MODE: External", compose)
        self.assertIn("CREATE EXTENSION IF NOT EXISTS pg_trgm", read("deploy/linux/init-postgres.sql"))
        if shutil.which("docker"):
            compose_available = subprocess.run(["docker", "compose", "version"], capture_output=True)
            if compose_available.returncode == 0:
                env = os.environ | {"CAIRN_IMAGE": "cairn-server:local", "CAIRN_PUBLIC_BASE_URL": "https://cairn.example.com",
                                    "CAIRN_POSTGRES_PASSWORD": "verification-placeholder", "CAIRN_KNOWN_PROXIES": "172.31.187.1"}
                output = subprocess.check_output(["docker", "compose", "-f", str(ROOT / "deploy/compose.yaml"),
                                                  "config", "--format", "json"], env=env)
                service = json.loads(output)["services"]["postgres"]
                self.assertFalse(service.get("ports"))
                self.assertEqual(set(service["networks"]), {"database"})

    def test_proxy_transport_and_response_headers(self):
        for path in ("deploy/Caddyfile.example", "deploy/nginx.conf.example"):
            with self.subTest(proxy=path):
                config = read(path)
                for value in ("cairn.example.com", "sites.example.com", "*.sites.example.com",
                              "127.0.0.1:18760", "CAIRN_KNOWN_PROXIES", "CAIRN_SITES_WILDCARD_ENABLED=true",
                              "X-Forwarded-For", "X-Forwarded-Proto", "Host", "Range", "If-Range"):
                    self.assertIn(value, config)
                self.assertNotRegex(config, r"(?im)^\s*(add_header|proxy_hide_header)\b")
        self.assertIn("proxy_request_buffering off;", read("deploy/nginx.conf.example"))
        self.assertIn("max_size 150MB", read("deploy/Caddyfile.example"))

    def test_non_root_linux_install(self):
        service = read("deploy/systemd/cairn-server.service")
        self.assertIn("User=cairn\nGroup=cairn", service)
        self.assertIn("CAIRN_DATA_DIR=/var/lib/cairn", service)
        user = read("deploy/systemd/cairn-server-user.service")
        self.assertNotIn("CAIRN_DATA_DIR=", user)
        for unit in (service, user):
            self.assertIn("KillMode=mixed", unit)
            self.assertIn("KillSignal=SIGTERM", unit)
            self.assertIn("TimeoutStopSec=90s", unit)
        self.assertIn("adduser --system", read("deploy/linux/postinst"))
        self.assertIn("/var/backups/cairn", read("deploy/linux/postinst"))
        self.assertIn("PrivateTmp=false", service)
        self.assertIn("ReadWritePaths=-/var/backups/cairn", service)
        self.assertIn("systemctl disable --now cairn-server.service", read("deploy/linux/prerm"))
        self.assertIn("systemctl daemon-reload", read("deploy/linux/postrm"))
        self.assertIn("ca-certificates", read("deploy/linux/Dockerfile"))
        pkg_linux = read("scripts/package_linux_server.sh")
        self.assertIn("RuntimeDirectory=cairn\nRuntimeDirectoryMode=0700", service)
        self.assertIn("Environment=TMPDIR=/run/cairn", service)
        self.assertIn("scripts/package_linux_deb.sh", pkg_linux)
        self.assertIn("scripts/package_linux_deb.sh", read(".github/workflows/release.yml"))
        self.assertIn("postrm", pkg_linux)

    @unittest.skipUnless(shutil.which("dpkg-deb") and shutil.which("dpkg"), "requires Debian tools")
    def test_debian_upgrade_order_for_server_and_desktop(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            tree = root / "tree"
            (tree / "DEBIAN").mkdir(parents=True)
            previous = None
            for version in ("0.1.0-rc.1", "0.1.0-rc.2", "0.1.0-rc.10", "0.1.0", "0.1.1-rc.1"):
                (tree / "DEBIAN/control").write_text(
                    f"Package: cairn-test\nVersion: {version}\nArchitecture: all\n"
                    "Maintainer: Cairn contributors\nDescription: package test\n")
                archive = root / "original.deb"
                subprocess.run(["dpkg-deb", "--build", tree, archive], check=True, capture_output=True)
                for source in (tree, archive):
                    output = root / "result.deb"
                    subprocess.run([ROOT / "scripts/package_linux_deb.sh", version, source, output],
                                   check=True, capture_output=True)
                    actual = subprocess.check_output(["dpkg-deb", "-f", output, "Version"], text=True).strip()
                    if previous is None:
                        self.assertEqual(actual, "0.1.0-rc.1")
                    else:
                        subprocess.run(["dpkg", "--compare-versions", actual, "gt", previous], check=True)
                previous = actual

    def test_windows_components_and_firewall(self):
        installer = read("deploy/windows/cairn-installer.nsi")
        manager = read("deploy/windows/ManageCairn.ps1")
        for value in ("MUI_PAGE_COMPONENTS", 'InstType "Full (Cairn Server + Cairn Desktop)"',
                      'InstType "Server Only"', 'InstType "Desktop Only"', "RequestExecutionLevel user",
                      "URL Protocol", "SMSTARTUP", "RemoveService", "RemoveTrayFirewall", "-Elevate"):
            self.assertIn(value, installer)
        self.assertNotIn("ExecShellWait", installer)
        self.assertIn("[switch]$Elevate", manager)
        self.assertIn("-Verb RunAs -WindowStyle Hidden -Wait -PassThru", manager)
        self.assertGreaterEqual(len(re.findall(r"^Section (?:/o )?\"", installer, re.MULTILINE)), 4)
        for value in (r"NT SERVICE\CairnServer", "icacls.exe", "EffectiveLanEnabled -eq $true",
                      "New-NetFirewallRule", "Remove-NetFirewallRule", "Unregister-ScheduledTask"):
            self.assertIn(value, manager)
        self.assertNotIn("Local" + "System", manager)

    def test_tray_rule_identity_migration_disable_and_uninstall(self):
        launcher = read("deploy/windows/CairnLauncher.cs")
        manager = read("deploy/windows/ManageCairn.ps1")
        name = re.search(r"['\"](CairnServer-Tray-[^'\"]*)['\"]", launcher).group(1)
        for path in (launcher, manager):
            for value in (name, "GetFullPath(", "ToUpperInvariant()", "SHA256", "UTF8", "ToString("):
                self.assertIn(value, path)
        reader = launcher.split("private static string ReadTrayRule()", 1)[1].split("private sealed class TrayFirewall", 1)[0]
        for value in ('displayName = rule.Name', 'string.Equals(displayName, name', 'rule.LocalPorts',
                      'bool legacy = string.Equals(displayName, "Cairn Server LAN"', 'if (sameProgram) return "";'):
            self.assertIn(value, reader)
        self.assertIn("Environment.ExitCode = ReadTrayRule() == null ? 1 : 0", launcher)

        setter = manager.split("function Set-LanFirewall", 1)[1].split("function Remove-LegacyLanFirewall", 1)[0]
        for value in ("Get-NetFirewallRule -Name $Name", "Name = $Name; DisplayName = $Name",
                      "$existing.DisplayName -eq $Name", '$port.LocalPort -eq [string]$configuration.Port',
                      "LocalPort = $configuration.Port", "} elseif ($existing) {"):
            self.assertIn(value, setter)
        self.assertLess(setter.index("$existing | Remove-NetFirewallRule"), setter.index("New-NetFirewallRule @rule"))
        legacy = manager.split("function Remove-LegacyLanFirewall", 1)[1].split("function Get-TrayRule", 1)[0]
        self.assertIn("Get-NetFirewallRule -DisplayName 'Cairn Server LAN'", legacy)
        self.assertIn("Get-NetFirewallApplicationFilter).Program -eq $Program", legacy)
        self.assertIn("Get-NetFirewallRule -Name $Name", legacy)
        self.assertIn("Remove-LegacyLanFirewall $Name $Program", legacy)
        self.assertIn("Set-LanFirewall (Get-TrayRule)", manager)
        self.assertIn("'RemoveTrayFirewall' {\n        Remove-LanFirewall (Get-TrayRule)", manager)

        uninstall = read("deploy/windows/cairn-installer.nsi").split('Section "Uninstall"', 1)[1]
        self.assertLess(uninstall.index("--has-firewall"), uninstall.index("-Mode RemoveTrayFirewall"))
        self.assertIn('$0 != 1', uninstall)
        self.assertIn('firewall-managed', uninstall)
        self.assertNotIn("firewall-managed", launcher)

    def test_tray_polls_skip_steady_state_and_remember_uac_cancellation(self):
        launcher = read("deploy/windows/CairnLauncher.cs")
        poll = launcher.split("internal void Poll(bool running)", 1)[1].split("private void Report", 1)[0]
        for value in ('effectiveLanEnabled', 'configuration["port"]', 'enabled ? port.ToString',
                      "NativeErrorCode == 1223", "ReadTrayRule()"):
            self.assertIn(value, poll)
        self.assertRegex(poll, r"if \(existing == desired\)\s*\{\s*attempted = null;\s*return;")
        self.assertLess(poll.index("if (existing == desired)"), poll.index("if (attempted == change) return;"))
        self.assertLess(poll.index("attempted = change;"), poll.index('Verb = "runas"'))
        helper = poll.split("if (helper != null)", 1)[1].split("if (stopping", 1)[0]
        self.assertNotIn("attempted", helper)
        cancellation = poll.split("catch (Win32Exception error)", 1)[1].split("catch (Exception)", 1)[0]
        self.assertNotIn("attempted", cancellation)
        self.assertNotIn("attempted", poll.split("catch (Exception)", 1)[1])
        self.assertRegex(launcher, r"internal void Retry\(\)\s*\{\s*attempted = null;")

    def test_service_install_rollback_and_live_mode_cleanup(self):
        installer = read("deploy/windows/cairn-installer.nsi")
        server = installer.split('Section "Cairn Server (user tray)"', 1)[1].split("SectionEnd")[0]
        self.assertLess(server.index("--stop"), server.index("Call RemovePreviousService"))
        self.assertLess(server.index("Call RemovePreviousService"), server.index("File /r"))
        cleanup = installer.split("Function RemovePreviousService", 1)[1].split("FunctionEnd")[0]
        self.assertIn("${IfNot} ${SectionIsSelected} ${Service}", cleanup)
        self.assertLess(cleanup.index("CheckLiveService"), cleanup.index("RemoveLiveService"))
        self.assertLess(cleanup.index("RemoveLiveService"), cleanup.index("DeleteRegValue"))
        self.assertNotIn("ReadRegDWORD", cleanup)
        uninstall = installer.split('Section "Uninstall"', 1)[1]
        self.assertLess(uninstall.index("--stop"), uninstall.index("CheckLiveService"))
        self.assertLess(uninstall.index("CheckLiveService"), uninstall.index("RemoveLiveService"))
        self.assertNotIn("ReadRegDWORD", uninstall)
        self.assertIn("-Mode CheckService", installer)
        self.assertIn("-Mode RemoveService", installer)

        manager = read("deploy/windows/ManageCairn.ps1")
        check = manager.split("'CheckService' {", 1)[1].split("'InstallService' {", 1)[0]
        for command in ("Get-Service $service", "Get-ServiceFirewallTask", "Test-Path -LiteralPath $serviceDir"):
            self.assertIn(command, check)
        self.assertIn("Get-ScheduledTask -TaskName $task -TaskPath $taskPath", manager)
        service = manager.split("'InstallService' {", 1)[1].split("'RemoveService' {", 1)[0]
        self.assertLess(service.index("try {"), service.index("Start-Service"))
        self.assertLess(service.index("Start-Service"), service.index("Register-ScheduledTask"))
        self.assertLess(service.index("Start-ScheduledTask"), service.index("Get-TrayRule"))
        rollback = service.split("} catch {", 1)[1]
        for variable, command in (("hadTask", "Remove-ServiceFirewallTask"), ("hadService", "Remove-CairnService"),
                                  ("hadRule", "Remove-NetFirewallRule")):
            self.assertLess(service.index(f"${variable} ="), service.index("try {"))
            self.assertRegex(rollback, rf"(?s)if \(!\${variable}\)\s*\{{.*?{command}")
        self.assertLess(rollback.index("Remove-ServiceFirewallTask"), rollback.index("Remove-NetFirewallRule"))
        self.assertNotIn("Remove-Item -LiteralPath $serviceData", rollback)
        self.assertIn("throw", rollback)
        removed = manager.split("'RemoveService' {", 1)[1].split("'ServiceFirewall' {", 1)[0]
        for command in ("Remove-ServiceFirewallTask", "Remove-CairnService", "Remove-LanFirewall (Get-TrayRule)"):
            self.assertIn(command, removed)
        self.assertNotIn("$serviceData", removed)
        self.assertIn("Unregister-ScheduledTask -TaskName $task -TaskPath $taskPath", manager)
        self.assertRegex(manager, r"Stop-Service \$service\s+Invoke-Native sc.exe @\('delete', \$service\)")

    def test_compose_first_pair_command_resolves_on_non_root_container_path(self):
        docs = read("docs/architecture/03-packaging-and-platforms.md")
        command = shlex.split(re.search(r"`(docker compose exec cairn-server [^`]+)`", docs).group(1))
        self.assertEqual(command[4:], ["cairn-server", "pair", "web", "--data-dir", "/var/lib/cairn"])
        dockerfile = read("deploy/linux/Dockerfile")
        executable, = json.loads(re.search(r"^ENTRYPOINT (.+)$", dockerfile, re.M).group(1))
        bin_dir, binary = executable.rsplit("/", 1)
        self.assertEqual(binary, command[4])
        self.assertIn(f"COPY publish/ {bin_dir}/", dockerfile)
        self.assertIn(f'ENV PATH="{bin_dir}:${{PATH}}"', dockerfile)
        user = re.findall(r"^USER (.+)$", dockerfile, re.M)[-1]
        self.assertRegex(user, r"^[1-9]\d*:[1-9]\d*$")
        self.assertIn(f'user: "{user}"', read("deploy/compose.yaml").split("\n  postgres:\n", 1)[0])
        self.assertIn(f'USER {user}\nRUN test "$(command -v {binary})" = {executable}', dockerfile)

    def test_macos_choices_and_gui_identity(self):
        mac = ROOT / "deploy/macos"
        distribution = ET.parse(mac / "distribution.xml").getroot()
        self.assertEqual({entry.get("id") for entry in distribution.findall("choice")}, {"server", "desktop"})
        for plist in mac.glob("*.plist*"):
            ET.parse(plist)
        postinstall = read("deploy/macos/scripts/postinstall")
        preinstall = read("deploy/macos/scripts/preinstall")
        for value in ("stat -f %u /dev/console", "NFSHomeDirectory", 'gui/$uid', "launchctl bootstrap", "launchctl print", 'sudo -u "#$uid"'):
            self.assertIn(value, postinstall)
        self.assertIn("launchctl bootout", preinstall)
        self.assertIn("launchctl print", preinstall)
        signing = read("deploy/macos/scripts/sign_and_notarize_macos.sh")
        self.assertIn("--options runtime", signing)
        notarize = signing.split("notarize() {", 1)[1].split("case ", 1)[0]
        self.assertLess(notarize.index("notarytool submit"), notarize.index("stapler staple"))
        self.assertLess(notarize.index("stapler staple"), notarize.index("stapler validate"))
        self.assertIn("--wait", notarize)
        app = signing.split("    app)", 1)[1].split("        ;;")[0]
        self.assertLess(app.index('sign_tree "$app"'), app.index("ditto -c -k --keepParent"))
        self.assertLess(app.index("ditto -c -k --keepParent"), app.index('notarize "$stage/Cairn.app.zip" "$app"'))
        self.assertIn('notarize "$artifact" "$artifact"', signing)
        self.assertIn("adhoc)", signing)
        pkg_script = read("deploy/macos/scripts/build_macos_pkg.sh")
        dmg_script = read("deploy/macos/scripts/build_macos_dmg.sh")
        self.assertIn("--unsigned", pkg_script)
        self.assertIn('--scripts "$stage/scripts"', pkg_script)
        self.assertNotIn('--scripts "$root/scripts"', pkg_script)
        self.assertIn("--unsigned", dmg_script)
        workflow = read(".github/workflows/release.yml")
        for format in ("pkg", "dmg"):
            self.assertLess(workflow.index('sign_and_notarize_macos.sh app "$app"'),
                            workflow.index(f"build_macos_{format}.sh"))
            script = read(f"deploy/macos/scripts/build_macos_{format}.sh")
            self.assertLess(script.index('stapler validate "$desktop"'), script.index('ditto "$desktop"'))
            self.assertIn('staple "$output"', script)

    def test_macos_arm64_cross_compile_contract(self):
        build_pg = read("deploy/macos/scripts/build_postgres.sh")
        for token in ("--arch", "--host=", "PG_SYSROOT", "ZIC=", "lipo -archs", "Asia/Shanghai"):
            self.assertIn(token, build_pg)

        skill_wf = read(".github/workflows/build-skill-packages.yml")
        release_wf = read(".github/workflows/release.yml")
        for name, text in (("build-skill-packages.yml", skill_wf), ("release.yml", release_wf)):
            with self.subTest(workflow=name):
                self.assertIn("macos-15-intel", text)
                self.assertIn("aarch64-apple-darwin", text)
                self.assertNotRegex(text, r"(?m)\bos:\s*macos-15\s*$")
        self.assertIn("--allow-cross", skill_wf)
        self.assertIn("build_postgres.sh --arch", release_wf)
        self.assertIn("lipo -archs", release_wf)

    def test_release_workflow_and_identifier_isolation(self):
        workflow = read(".github/workflows/release.yml")
        for value in ("build-skill-packages.yml", "ci.yml", "merge-multiple: true", "CairnRequireReleaseAssets=true",
                      "RestoreLockedMode=true", "package_linux_server.sh", "cairn-installer.nsi",
                      "build_macos_pkg.sh", "build_macos_dmg.sh", "check-release-assets.sh",
                      "SHA256SUMS", "--prerelease", "docs/releases/"):
            self.assertIn(value, workflow)
        installer_name = "cairn-desktop-windows-x64.exe"
        self.assertIn(installer_name, workflow)
        self.assertIn(installer_name, read("src/Cairn.Server/Downloads/DownloadsController.cs"))
        self.assertIn("desktop-linux-arm64", read("src/Cairn.Server/Downloads/DownloadsController.cs"))
        self.assertIn("cairn-desktop-linux-arm64.deb", read("src/Cairn.Server/Downloads/DownloadsController.cs"))
        for wf in (ROOT / ".github/workflows").glob("*.yml"):
            text = wf.read_text(encoding="utf-8")
            for match in re.finditer(r"uses:\s+dtolnay/rust-toolchain@([^\s#]+)", text):
                self.assertRegex(match.group(1), r"^[0-9a-f]{40}$", wf.name)
        for path in [*ROOT.glob("deploy/**/*"), *ROOT.glob(".github/**/*")]:
            if path.is_file():
                content = path.read_bytes()
                self.assertFalse(content.startswith(b"\xef\xbb\xbf") or b"\r" in content, path.name)
                for retired in (":80" + "80", "vista" + "china", "team" + "druid", "knowledge-" + "desktop"):
                    self.assertNotIn(retired, content.decode("utf-8").lower(), path.name)

    def test_check_release_assets_script(self):
        bash = resolve_bash()
        script = ROOT / ".github/scripts/check-release-assets.sh"
        version = "0.1.0-rc.1"
        expected = [
            "cairn-desktop-linux-arm64.deb",
            "cairn-desktop-linux-x64.deb",
            "cairn-desktop-macos-arm64.dmg",
            "cairn-desktop-macos-x64.dmg",
            "cairn-desktop-windows-x64.exe",
            "cairn-macos-arm64.pkg",
            "cairn-macos-x64.pkg",
            f"cairn-server_{version}_amd64.deb",
            f"cairn-server_{version}_amd64.tar.gz",
            f"cairn-server_{version}_arm64.deb",
            f"cairn-server_{version}_arm64.tar.gz",
            "cairn-skill-linux-x64.zip",
            "cairn-skill-macos-arm64.zip",
            "cairn-skill-macos-x64.zip",
            "cairn-skill-windows-x64.zip",
        ]
        with tempfile.TemporaryDirectory(prefix="cairn-release-assets-") as tmp:
            root = Path(tmp)
            for name in expected:
                (root / name).write_bytes(f"fixture:{name}".encode("ascii"))
            subprocess.run([bash, script.as_posix(), root.as_posix(), version], check=True)
            sums = (root / "SHA256SUMS").read_text(encoding="ascii").splitlines()
            self.assertEqual(len(sums), len(expected))

            extra = root / "unexpected.zip"
            extra.write_bytes(b"extra")
            bad_extra = subprocess.run([bash, script.as_posix(), root.as_posix(), version],
                                       capture_output=True, text=True, check=False)
            self.assertNotEqual(bad_extra.returncode, 0)
            self.assertIn("Unexpected release asset", bad_extra.stderr)
            extra.unlink()

            (root / expected[0]).unlink()
            bad_missing = subprocess.run([bash, script.as_posix(), root.as_posix(), version],
                                         capture_output=True, text=True, check=False)
            self.assertNotEqual(bad_missing.returncode, 0)
            self.assertIn("Missing or invalid release asset", bad_missing.stderr)

    def test_pages_workflow_visibility_gate_and_pinning(self):
        workflow = read(".github/workflows/pages.yml")
        for expected in (
            "github.event.repository.private == false && github.event.repository.fork == false",
            "branches: [main]",
            "landing/**",
            "docs/releases/**",
            "workflow_dispatch:",
            "group: pages",
            "cancel-in-progress: false",
            "name: github-pages",
            "pages: write",
            "id-token: write",
            ".github/scripts/stage-pages-site.sh",
            "Settings -> Pages -> Custom domain",
        ):
            self.assertIn(expected, workflow)
        uses_entries = re.findall(r"uses:\s+(\S+)", workflow)
        self.assertGreaterEqual(len(uses_entries), 4)
        for entry in uses_entries:
            self.assertRegex(entry, r"^[^@]+@[0-9a-f]{40}$", entry)

    def test_stage_pages_site_script_and_landing_contract(self):
        bash = resolve_bash()
        script = ROOT / ".github/scripts/stage-pages-site.sh"
        expected_domain = "cairn.lazyworkshop.site"
        expected_url = f"https://{expected_domain}/"
        expected_repo = "https://github.com/LazyWorkshopCreate/Cairn"
        required_files = ("index.html", "styles.css", "main.js", "404.html", "robots.txt", "sitemap.xml", "CNAME")

        with tempfile.TemporaryDirectory(prefix="cairn-pages-stage-") as tmp:
            root = Path(tmp)
            staged = root / "staged"
            subprocess.run([bash, script.as_posix(), (ROOT / "landing").as_posix(), staged.as_posix()], check=True)
            for name in required_files:
                self.assertTrue((staged / name).is_file(), name)
            self.assertTrue((staged / "assets").is_dir())
            self.assertFalse((staged / "README.md").exists())
            self.assertEqual((staged / "CNAME").read_text(encoding="utf-8"), f"{expected_domain}\n")
            index_html = (staged / "index.html").read_text(encoding="utf-8")
            self.assertIn(expected_url, index_html)
            self.assertIn(expected_repo, index_html)
            self.assertNotIn("deron" + "qi", index_html.lower())

            # Negative fixtures: each violation must fail non-zero.
            cases = [
                ("invalid-cname", lambda d: (d / "CNAME").write_text(f"{expected_url}\n", encoding="utf-8")),
                (
                    "private-repo-leak",
                    lambda d: (d / "index.html").write_text(
                        (d / "index.html").read_text(encoding="utf-8") + f"\n<!-- {'Deron' + 'Qi'}/Cairn -->\n",
                        encoding="utf-8",
                    ),
                ),
                (
                    "inline-style",
                    lambda d: (d / "index.html").write_text(
                        (d / "index.html").read_text(encoding="utf-8").replace("<body>", '<body style="margin:0">', 1),
                        encoding="utf-8",
                    ),
                ),
                (
                    "inline-script",
                    lambda d: (d / "index.html").write_text(
                        (d / "index.html").read_text(encoding="utf-8").replace("</head>", "<script>1</script></head>", 1),
                        encoding="utf-8",
                    ),
                ),
                ("missing-asset", lambda d: (d / "assets/favicon.svg").unlink()),
            ]
            for label, mutate in cases:
                with self.subTest(case=label):
                    source_copy = root / f"src-{label}"
                    shutil.copytree(ROOT / "landing", source_copy)
                    mutate(source_copy)
                    out_dir = root / f"out-{label}"
                    result = subprocess.run(
                        [bash, script.as_posix(), source_copy.as_posix(), out_dir.as_posix()],
                        capture_output=True,
                        text=True,
                        check=False,
                    )
                    self.assertNotEqual(result.returncode, 0, f"{label} unexpectedly succeeded")
                    self.assertFalse(out_dir.exists(), f"{label} must not create output dir on failure")



class AssetTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="cairn-assets-")
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        self.web, self.viewer, self.skills = (root / folder for folder in ("web", "viewer", "skills"))
        for path in (self.web / ".vite", self.viewer / "cmaps", self.viewer / "assets", self.skills):
            path.mkdir(parents=True)
        (self.web / ".vite/manifest.json").write_text(json.dumps({
            "index.html": {"name": "main", "isEntry": True, "file": "main.js", "imports": ["base"]},
            "src/share/main.ts": {"name": "share", "isEntry": True, "file": "share.js",
                                  "dynamicImports": ["lazy"]},
            "base": {"file": "base.js", "imports": ["transitive"]},
            "transitive": {"file": "transitive.js", "css": ["style.css"], "assets": ["icon.png"]},
            "lazy": {"file": "lazy.js", "imports": ["base"]},
        }))
        (self.web / "index.html").write_text(
            '<!doctype html><html><head><script src="/layout-init.js"></script>'
            '<script type="module" src="/main.js"></script>'
            '<link rel="modulepreload" href="/direct-preload.js">'
            '<link rel="stylesheet" href="/direct.css"><link rel="icon" href="/favicon.svg">'
            '</head><body><div id="app"></div></body></html>', encoding="utf-8")
        for name in ("layout-init.js", "direct-preload.js", "direct.css", "favicon.svg", "main.js", "share.js",
                     "base.js", "transitive.js", "style.css", "icon.png", "lazy.js"):
            (self.web / name).write_bytes(b"web asset")
        (self.viewer / "index.html").write_text('<script type="module" src="/_viewer/pdf/assets/main.js"></script>')
        (self.viewer / "assets/main.js").write_text('let worker=`/_viewer/pdf/assets/pdf.worker-test.mjs`')
        (self.viewer / "assets/pdf.worker-test.mjs").write_text("viewer worker")
        for filename in CMAP_INVENTORY.read_text().splitlines():
            (self.viewer / "cmaps" / filename).write_bytes(b"map fixture")
        for platform in PLATFORMS:
            self.write_skill(platform)

    def write_skill(self, platform, missing=None):
        archive = self.skills / f"cairn-skill-{platform}.zip"
        fixture = b"packaging validation fixture"
        with zipfile.ZipFile(archive, "w") as package:
            for name in sorted(required_entries(platform) - {missing}):
                contents = json.dumps({"platform": platform, "cliSha256": hashlib.sha256(fixture).hexdigest()})
                package.writestr(name, contents if name == "cairn/manifest.json" else fixture)
        archive.with_suffix(".zip.sha256").write_text(
            f"{hashlib.sha256(archive.read_bytes()).hexdigest()}  {archive.name}\n")

    def check(self):
        validate(self.web, self.viewer, self.skills)

    def test_complete_release_assets(self):
        self.check()

    def test_stale_html_module_with_valid_manifest(self):
        index = self.web / "index.html"
        index.write_text(index.read_text().replace("/main.js", "/share.js"))
        with self.assertRaisesRegex(ValueError, "must match manifest entry 'main.js'"):
            self.check()

    def test_missing_direct_layout_initialization(self):
        (self.web / "layout-init.js").unlink()
        with self.assertRaisesRegex(ValueError, "layout-init.js"):
            self.check()

    def test_empty_direct_link_targets(self):
        for name in ("direct-preload.js", "direct.css", "favicon.svg"):
            with self.subTest(name=name):
                asset = self.web / name
                asset.write_bytes(b"")
                with self.assertRaisesRegex(ValueError, re.escape(name)):
                    self.check()
                asset.write_bytes(b"web asset")

    def test_emitted_share_html_must_match_share_entry(self):
        share = self.web / "share/index.html"
        share.parent.mkdir()
        share.write_text('<script type="module" src="../share.js"></script>')
        self.check()
        share.write_text('<script type="module" src="../main.js"></script>')
        with self.assertRaisesRegex(ValueError, "must match manifest entry 'share.js'"):
            self.check()

    def test_missing_transitive_chunk(self):
        (self.web / "transitive.js").unlink()
        with self.assertRaisesRegex(ValueError, "transitive.js"):
            self.check()

    def test_missing_dynamic_chunk(self):
        (self.web / "lazy.js").unlink()
        with self.assertRaisesRegex(ValueError, "lazy.js"):
            self.check()

    def test_missing_transitive_css_or_asset(self):
        for path in ("style.css", "icon.png"):
            with self.subTest(path=path):
                file = self.web / path
                file.unlink()
                with self.assertRaisesRegex(ValueError, path):
                    self.check()
                file.write_bytes(b"web asset")

    def test_missing_viewer_entry(self):
        (self.viewer / "assets/main.js").unlink()
        with self.assertRaisesRegex(ValueError, r"assets[/\\]main\.js"):
            self.check()

    def test_missing_viewer_worker(self):
        (self.viewer / "assets/pdf.worker-test.mjs").unlink()
        with self.assertRaisesRegex(ValueError, "pdf.worker-test.mjs"):
            self.check()

    def test_renamed_cmap(self):
        directory = self.viewer / "cmaps"
        next(directory.glob("*.bcmap")).rename(directory / "unexpected.bcmap")
        with self.assertRaisesRegex(ValueError, "incorrect PDF.js CMap inventory"):
            self.check()

    def test_missing_skill_body(self):
        self.write_skill("macos-arm64", "cairn/SKILL.md")
        with self.assertRaisesRegex(ValueError, "cairn/SKILL.md"):
            self.check()

    def test_missing_skill_reference(self):
        path = next(entry for entry in sorted(required_entries("windows-x64")) if "/references/" in entry)
        self.write_skill("windows-x64", path)
        with self.assertRaisesRegex(ValueError, path):
            self.check()

    def test_invalid_skill_sidecar(self):
        (self.skills / "cairn-skill-linux-x64.zip").write_bytes(b"corrupted")
        with self.assertRaisesRegex(ValueError, "invalid SHA-256"):
            self.check()


if __name__ == "__main__":
    unittest.main(verbosity=2)
