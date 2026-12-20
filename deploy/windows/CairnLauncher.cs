using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using System.IO;
using System.Reflection;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;

internal static class CairnLauncher
{
    private static readonly string Install = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
    private static readonly string Server = Path.Combine(Install, "cairn-server.exe");
    private const string StopEvent = @"Local\CairnServerTrayStop";

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--service")
        {
            ServiceBase.Run(new Service());
            return;
        }

        if (args.Length == 1 && args[0] == "--has-firewall")
        {
            try { Environment.ExitCode = ReadTrayRule() == null ? 1 : 0; }
            catch (Exception) { Environment.ExitCode = 2; }
            return;
        }

        bool first;
        using (var instance = new Mutex(true, @"Local\CairnServerTray", out first))
        {
            if (args.Length == 1 && args[0] == "--stop")
            {
                EventWaitHandle stop;
                if (EventWaitHandle.TryOpenExisting(StopEvent, out stop))
                {
                    using (stop) stop.Set();
                    if (!first && !instance.WaitOne(TimeSpan.FromSeconds(90))) Environment.ExitCode = 1;
                }
                return;
            }
            if (!first) return;
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cairn");
            using (var stop = new EventWaitHandle(false, EventResetMode.AutoReset, StopEvent))
            using (var process = Start(data))
            using (var tray = new NotifyIcon())
            using (var menu = new ContextMenuStrip())
            {
                tray.Icon = System.Drawing.SystemIcons.Application;
                tray.Text = "Cairn Server";
                tray.ContextMenuStrip = menu;
                var firewall = new TrayFirewall(data, process.StartTime.ToUniversalTime(), tray);
                menu.Items.Add("检查局域网防火墙设置", null, delegate { firewall.Retry(); });
                menu.Items.Add("停止 Cairn 服务端", null, delegate { stop.Set(); });
                tray.Visible = true;
                using (var timer = new System.Windows.Forms.Timer())
                {
                    timer.Interval = 500;
                    timer.Tick += delegate
                    {
                        firewall.Poll(!process.HasExited && !stop.WaitOne(0));
                        if (firewall.CanExit) Application.Exit();
                    };
                    timer.Start();
                    try { Application.Run(); }
                    finally { Stop(process); tray.Visible = false; instance.ReleaseMutex(); }
                }
            }
        }
    }

    private static Process Start(string data)
    {
        var start = new ProcessStartInfo(Server)
        {
            WorkingDirectory = Install,
            UseShellExecute = false,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        start.EnvironmentVariables["CAIRN_DATA_DIR"] = data;
        start.EnvironmentVariables["CAIRN_STOP_ON_STDIN"] = "true";
        return Process.Start(start);
    }

    private static void Stop(Process process)
    {
        if (process.HasExited) return;
        try { process.StandardInput.Close(); }
        catch (IOException) { }
        if (!process.WaitForExit(85000))
        {
            process.Kill();
            process.WaitForExit();
        }
    }

    private static string ReadTrayRule()
    {
        string name;
        using (var sha = SHA256.Create())
        {
            var canonical = Path.GetFullPath(Install).ToUpperInvariant();
            name = "CairnServer-Tray-" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(canonical))).Replace("-", "");
        }

        dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true));
        string existing = null;
        foreach (dynamic rule in policy.Rules)
        {
            string displayName = rule.Name;
            bool legacy = string.Equals(displayName, "Cairn Server LAN", StringComparison.OrdinalIgnoreCase);
            if (!legacy && !string.Equals(displayName, name, StringComparison.OrdinalIgnoreCase)) continue;
            bool sameProgram = string.Equals((string)rule.ApplicationName, Server, StringComparison.OrdinalIgnoreCase);
            // An empty result is a rule that needs reconciliation, including both legacy enable and disable.
            if (legacy)
            {
                if (sameProgram) return "";
                continue;
            }
            bool matches = sameProgram
                && string.Equals((string)rule.RemoteAddresses, "LocalSubnet", StringComparison.OrdinalIgnoreCase)
                && (bool)rule.Enabled && (int)rule.Direction == 1 && (int)rule.Action == 1
                && (int)rule.Protocol == 6 && (int)rule.Profiles == 2;
            existing = matches ? (string)rule.LocalPorts : "";
        }
        return existing;
    }

    private sealed class TrayFirewall
    {
        private readonly string data;
        private readonly DateTime started;
        private readonly NotifyIcon tray;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private DateTime nextCheck;
        private string attempted;
        private bool readFailed;
        private Process helper;
        private bool stopping;

        internal TrayFirewall(string data, DateTime started, NotifyIcon tray)
        {
            this.data = data;
            this.started = started;
            this.tray = tray;
        }

        internal bool CanExit { get { return stopping && helper == null; } }

        internal void Retry()
        {
            attempted = null;
            readFailed = false;
            nextCheck = DateTime.MinValue;
        }

        internal void Poll(bool running)
        {
            stopping |= !running;
            if (helper != null)
            {
                if (!helper.HasExited) return;
                if (helper.ExitCode != 0) Report("无法更新 Cairn 局域网防火墙规则。");
                helper.Dispose();
                helper = null;
            }
            if (stopping || DateTime.UtcNow < nextCheck) return;
            nextCheck = DateTime.UtcNow.AddSeconds(2);

            try
            {
                var settings = Path.Combine(data, "server.json");
                if (File.GetLastWriteTimeUtc(settings) < started) return;
                string contents;
                using (var file = new FileStream(settings, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file)) contents = reader.ReadToEnd();
                var configuration = json.Deserialize<Dictionary<string, object>>(contents);
                object effective;
                if (!configuration.TryGetValue("effectiveLanEnabled", out effective)) return;
                var enabled = object.Equals(effective, true);
                var port = (int)configuration["port"];
                if (port < 1 || port > 65535) return;
                var desired = enabled ? port.ToString(CultureInfo.InvariantCulture) : null;
                var existing = ReadTrayRule();
                readFailed = false;
                var change = (existing ?? "-") + ">" + (desired ?? "-");
                if (existing == desired)
                {
                    attempted = null;
                    return;
                }
                if (attempted == change) return;
                attempted = change;

                var script = Path.Combine(Install, "ManageCairn.ps1");
                var args = "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" -Mode TrayFirewall -InstallDir \"" +
                    Install + "\" -DataDir \"" + data + "\"";
                var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                helper = Process.Start(new ProcessStartInfo(powershell, args)
                    { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
            }
            catch (IOException) { } // Settings may be replaced between these reads.
            catch (Win32Exception error)
            {
                Report(error.NativeErrorCode == 1223
                    ? "已取消防火墙授权。可从托盘重新检查。"
                    : "无法启动 Cairn 防火墙更新。");
            }
            catch (Exception)
            {
                if (!readFailed) Report("无法检查 Cairn 局域网防火墙规则。");
                readFailed = true;
            }
        }

        private void Report(string message)
        {
            tray.ShowBalloonTip(5000, "Cairn Server", message, ToolTipIcon.Warning);
        }
    }

    private sealed class Service : ServiceBase
    {
        private Process child;

        internal Service()
        {
            ServiceName = "CairnServer";
            CanShutdown = true;
        }

        protected override void OnStart(string[] args)
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Cairn");
            var process = CairnLauncher.Start(data);
            child = process;
            process.Exited += delegate
            {
                if (Interlocked.CompareExchange(ref child, null, process) == process)
                    Environment.Exit(process.ExitCode == 0 ? 1 : process.ExitCode);
            };
            process.EnableRaisingEvents = true;
        }

        protected override void OnShutdown() { StopChild(); }

        protected override void OnStop()
        {
            RequestAdditionalTime(90000);
            StopChild();
        }

        private void StopChild()
        {
            var process = Interlocked.Exchange(ref child, null);
            if (process != null)
                using (process) CairnLauncher.Stop(process);
        }
    }
}
