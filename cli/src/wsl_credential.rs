//! WSL2 native credential backend support for `cairn`.
//!
//! On WSL2 (Linux) there is usually no Secret Service (D-Bus / gnome-keyring)
//! daemon, so the native Linux keyring backend cannot persist tokens. Instead
//! this module bridges to the Windows Credential Manager through WSL interop,
//! sharing the same entry that the Windows `cairn.exe` writes.
//!
//! All secret material (`targetName`, token JSON, lock metadata) travels only
//! over UTF-8 `stdin`/`stdout` pipes. The `powershell.exe` command line carries
//! only a fixed, secret-free bootstrap script (passed via `-EncodedCommand`),
//! so tokens never appear in `argv`, environment variables, temp files or logs.

use std::{
    ffi::{OsStr, OsString},
    io::{BufRead, BufReader, Read, Write},
    path::{Path, PathBuf},
    process::{Child, ChildStderr, ChildStdout, Command, ExitStatus, Stdio},
    sync::{
        OnceLock,
        mpsc::{self, RecvTimeoutError},
    },
    time::{Duration, Instant},
};

use serde_json::{Value, json};

use crate::{Result, failure};

#[cfg(test)]
use std::sync::Arc;

/// Upper bound for a single credential bridge round trip.
const CREDENTIAL_INVOKE_TIMEOUT: Duration = Duration::from_secs(20);
/// Upper bound for releasing the Windows refresh lock before killing the helper.
const LOCK_RELEASE_TIMEOUT: Duration = Duration::from_secs(5);
/// Hard cap on a single bridge request payload (secret JSON + metadata).
const MAX_BRIDGE_PAYLOAD_BYTES: usize = 1024 * 1024;

/// The Windows Credential Manager service name used by the native `keyring`
/// backend. The `keyring` 4.2 (v1) Windows store builds the target name as
/// `"{user}.{service}"` (default delimiters `["", ".", ""]`) and stores the
/// secret as a `CRED_TYPE_GENERIC` (`1`) blob encoded in UTF-16LE.
pub(crate) const KEYRING_SERVICE: &str = "cairn-cli";

/// Credential backend routing.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum CredentialBackend {
    /// Native platform keyring (Linux Secret Service, macOS Keychain, Windows
    /// Credential Manager). Unchanged behaviour outside WSL2.
    LinuxKeyring,
    /// WSL2 → Windows Credential Manager bridge via `powershell.exe`.
    WslWindows,
}

/// Reproduce the exact target name the Windows `keyring` v1 store uses for
/// `Entry::new("cairn-cli", server)`.
pub(crate) fn windows_target_name(server: &str) -> String {
    format!("{server}.{KEYRING_SERVICE}")
}

/// Resolve the effective backend from an explicit override and environment
/// signals. `auto` picks WSL2 + interop → Windows bridge, otherwise the native
/// keyring. Unknown values and misconfiguration fail closed.
pub(crate) fn select_backend(
    override_value: Option<&str>,
    is_linux: bool,
    wsl2: bool,
    interop: bool,
) -> Result<CredentialBackend> {
    match override_value.map(str::trim).filter(|value| !value.is_empty()) {
        Some("linux-keyring") => Ok(CredentialBackend::LinuxKeyring),
        Some("windows-wsl") => {
            if !is_linux {
                return Err(failure(
                    "CAIRN_CLI_CREDENTIAL_BACKEND=windows-wsl 仅在 Linux（WSL2）环境可用；当前平台请使用 linux-keyring 或本机系统凭据库",
                )
                .into());
            }
            if !wsl2 {
                return Err(failure(
                    "未检测到 WSL2 环境，无法使用 windows-wsl 凭据后端；请改用 linux-keyring 或在本机系统凭据库登录",
                )
                .into());
            }
            if !interop {
                return Err(interop_fail_closed_error());
            }
            Ok(CredentialBackend::WslWindows)
        }
        None | Some("auto") => {
            if is_linux && wsl2 {
                if interop {
                    Ok(CredentialBackend::WslWindows)
                } else {
                    Err(interop_fail_closed_error())
                }
            } else {
                Ok(CredentialBackend::LinuxKeyring)
            }
        }
        Some(other) => Err(failure(format!(
            "未知的 CAIRN_CLI_CREDENTIAL_BACKEND 值：{other}（可选 auto、windows-wsl、linux-keyring）"
        ))
        .into()),
    }
}

fn interop_fail_closed_error() -> Box<dyn std::error::Error + Send + Sync> {
    failure(
        "WSL2 检测到但 Windows 互操作不可用，无法访问 Windows 凭据管理器。请确认已启用 WSL interop（/proc/sys/fs/binfmt_misc/WSLInterop），或设置 CAIRN_CLI_CREDENTIAL_BACKEND=linux-keyring 并启用 Linux Secret Service。为安全起见不会回退到明文磁盘存储",
    )
    .into()
}

/// Build a fail-closed diagnostic for an unavailable Windows credential bridge.
pub(crate) fn bridge_unavailable_error(reason: &str) -> std::io::Error {
    failure(format!(
        "无法访问 Windows 凭据管理器（{reason}）。请确认 WSL2 已启用 interop（/proc/sys/fs/binfmt_misc/WSLInterop）且 powershell.exe 可执行，或在 Linux 桌面启用 Secret Service。为安全起见不会回退到明文磁盘存储"
    ))
}

/// Pure WSL2 detection used by both the real environment probe and unit tests.
pub(crate) fn detect_wsl2_from(
    distro_name: Option<&str>,
    interop: Option<&str>,
    proc_version: Option<&str>,
    kernel_osrelease: Option<&str>,
) -> bool {
    let non_empty = |value: Option<&str>| value.map(str::trim).is_some_and(|v| !v.is_empty());
    if non_empty(distro_name) || non_empty(interop) {
        return true;
    }
    [proc_version, kernel_osrelease]
        .into_iter()
        .flatten()
        .any(|text| {
            let lower = text.to_ascii_lowercase();
            lower.contains("microsoft") || lower.contains("wsl")
        })
}

/// Detect whether the current Linux process is running under WSL2.
pub(crate) fn detect_wsl2() -> bool {
    let distro = std::env::var("WSL_DISTRO_NAME").ok();
    let interop = std::env::var("WSL_INTEROP").ok();
    let proc_version = std::fs::read_to_string("/proc/version").ok();
    let osrelease = std::fs::read_to_string("/proc/sys/kernel/osrelease").ok();
    detect_wsl2_from(
        distro.as_deref(),
        interop.as_deref(),
        proc_version.as_deref(),
        osrelease.as_deref(),
    )
}

pub(crate) fn interop_available_from(interop: Option<&str>, binfmt_wslinterop: &Path) -> bool {
    interop
        .map(str::trim)
        .is_some_and(|value| !value.is_empty())
        || binfmt_wslinterop.exists()
}

/// Whether Windows interop appears usable (WSL_INTEROP env or binfmt registration).
pub(crate) fn interop_available() -> bool {
    let interop = std::env::var("WSL_INTEROP").ok();
    interop_available_from(
        interop.as_deref(),
        Path::new("/proc/sys/fs/binfmt_misc/WSLInterop"),
    )
}

/// Resolve `powershell.exe`: honour `PATH` first, then the canonical System32
/// location (WSL2 sessions often do not expose System32 on `PATH`).
pub(crate) fn resolve_powershell_from(
    path_var: Option<&OsStr>,
    fallback: &Path,
    exists: impl Fn(&Path) -> bool,
) -> Option<PathBuf> {
    if let Some(paths) = path_var {
        for dir in std::env::split_paths(paths) {
            let candidate = dir.join("powershell.exe");
            if exists(&candidate) {
                return Some(candidate);
            }
        }
    }
    if exists(fallback) {
        Some(fallback.to_path_buf())
    } else {
        None
    }
}

pub(crate) fn resolve_powershell() -> Option<PathBuf> {
    let path_var = std::env::var_os("PATH");
    resolve_powershell_from(
        path_var.as_deref(),
        Path::new("/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe"),
        |path| path.exists(),
    )
}

/// True when `value` is an absolute Windows drive path (`C:\...` or `C:/...`),
/// rejecting drive-relative forms like `C:relative`.
pub(crate) fn is_windows_absolute(value: &str) -> bool {
    let bytes = value.as_bytes();
    bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && (bytes[2] == b'\\' || bytes[2] == b'/')
}

/// Parse `[automount] root` from an `/etc/wsl.conf` body.
pub(crate) fn parse_automount_root(wsl_conf: &str) -> Option<String> {
    let mut in_automount = false;
    for raw in wsl_conf.lines() {
        let line = raw.trim();
        if line.is_empty() || line.starts_with('#') || line.starts_with(';') {
            continue;
        }
        if line.starts_with('[') && line.ends_with(']') {
            in_automount = line.eq_ignore_ascii_case("[automount]");
            continue;
        }
        if !in_automount {
            continue;
        }
        if let Some((key, value)) = line.split_once('=')
            && key.trim().eq_ignore_ascii_case("root")
        {
            let value = value.trim().trim_matches('"').trim();
            // Only an absolute root is usable; keep `/` itself intact.
            if value.starts_with('/') {
                let trimmed = value.trim_end_matches('/');
                let normalized = if trimmed.is_empty() {
                    "/".to_string()
                } else {
                    trimmed.to_string()
                };
                return Some(normalized);
            }
        }
    }
    None
}

/// Decode octal escapes (`\040` space, `\134` backslash, ...) used in
/// `/proc/mounts` fields.
pub(crate) fn decode_mount_field(value: &str) -> String {
    let bytes = value.as_bytes();
    let mut out = String::with_capacity(value.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'\\'
            && i + 3 < bytes.len()
            && bytes[i + 1..i + 4]
                .iter()
                .all(|b| (b'0'..=b'7').contains(b))
        {
            let code = u32::from(bytes[i + 1] - b'0') * 64
                + u32::from(bytes[i + 2] - b'0') * 8
                + u32::from(bytes[i + 3] - b'0');
            if let Some(ch) = char::from_u32(code) {
                out.push(ch);
                i += 4;
                continue;
            }
        }
        let ch = value[i..].chars().next().unwrap();
        out.push(ch);
        i += ch.len_utf8();
    }
    out
}

/// Does a decoded mount source (`C:\`, `C:`, `c:/`) refer to `drive`?
fn drive_matches_source(source: &str, drive: char) -> bool {
    let bytes = source.as_bytes();
    bytes.len() >= 2
        && bytes[0].eq_ignore_ascii_case(&(drive as u8))
        && bytes[1] == b':'
        && (bytes.len() == 2 || (bytes.len() == 3 && matches!(bytes[2], b'\\' | b'/')))
}

/// Find the WSL mount point for a drive from a `/proc/mounts` body. The drive is
/// matched by mount *source* (e.g. `C:\`), octal escapes are decoded, and only
/// real DrvFs/9p mounts are considered.
pub(crate) fn find_drive_mount(mounts: &str, drive: char) -> Option<PathBuf> {
    for line in mounts.lines() {
        let fields: Vec<&str> = line.split_whitespace().collect();
        if fields.len() < 4 {
            continue;
        }
        if !drive_matches_source(&decode_mount_field(fields[0]), drive) {
            continue;
        }
        let fstype = fields[2];
        if fstype != "9p" && fstype != "drvfs" {
            continue;
        }
        if fstype == "9p" && !fields[3].contains("drvfs") {
            continue;
        }
        return Some(PathBuf::from(decode_mount_field(fields[1])));
    }
    None
}

/// Resolve the WSL mount point for a drive from injected `/etc/wsl.conf` and
/// `/proc/mounts` bodies, requiring the mapping to exist (`exists`).
pub(crate) fn resolve_drive_mount_from(
    drive: char,
    wsl_conf: Option<&str>,
    mounts: Option<&str>,
    exists: impl Fn(&Path) -> bool,
) -> Option<PathBuf> {
    // Prefer the verified /proc/mounts drive-source match over a guessed path.
    if let Some(mounts) = mounts
        && let Some(mount) = find_drive_mount(mounts, drive)
        && exists(&mount)
    {
        return Some(mount);
    }
    if let Some(root) = wsl_conf.and_then(parse_automount_root) {
        let candidate = Path::new(&root).join(drive.to_ascii_lowercase().to_string());
        if exists(&candidate) {
            return Some(candidate);
        }
    }
    None
}

/// Resolve the actual WSL mount point for a drive. Returns `None` when the
/// drive is not mounted (callers must treat that as "shared config unavailable").
pub(crate) fn resolve_drive_mount(drive: char) -> Option<PathBuf> {
    let conf = std::fs::read_to_string("/etc/wsl.conf").ok();
    let mounts = std::fs::read_to_string("/proc/mounts").ok();
    resolve_drive_mount_from(drive, conf.as_deref(), mounts.as_deref(), |path| {
        path.is_dir()
    })
}

/// Map a validated absolute Windows path using the supplied drive mount point.
pub(crate) fn map_windows_path_with_mount(windows_path: &str, mount: &Path) -> Option<PathBuf> {
    let trimmed = windows_path.trim();
    if !is_windows_absolute(trimmed) {
        return None;
    }
    // Bytes 0/1 are ASCII (drive letter and ':'), so slicing at 2 is safe.
    let rest = trimmed[2..].trim_start_matches(['\\', '/']);
    if rest.is_empty() {
        return Some(mount.to_path_buf());
    }
    let segments: Vec<&str> = rest.split(['\\', '/']).collect();
    if segments
        .iter()
        .any(|segment| segment.is_empty() || *segment == "." || *segment == "..")
    {
        return None;
    }
    Some(mount.join(segments.join("/")))
}

/// Map a Windows absolute path (`C:\Users\name\AppData\Local`) to its WSL mount.
/// Rejects drive-relative (`C:relative`), traversal and unmounted drives.
pub(crate) fn map_windows_path_to_mnt(windows_path: &str) -> Option<PathBuf> {
    let trimmed = windows_path.trim();
    if !is_windows_absolute(trimmed) {
        return None;
    }
    let drive = trimmed.as_bytes()[0] as char;
    let mount = resolve_drive_mount(drive)?;
    map_windows_path_with_mount(trimmed, &mount)
}

/// Configuration file path shared with the Windows CLI (`config.json`).
pub(crate) fn windows_config_path_from(local_app_data: Option<&str>) -> Option<PathBuf> {
    local_app_data
        .and_then(map_windows_path_to_mnt)
        .map(|base| base.join("cairn").join("config.json"))
}

/// Validate a Windows `%LOCALAPPDATA%` value: non-empty and absolute drive path.
pub(crate) fn validate_local_app_data(raw: &str) -> Result<String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err(failure(
            "Windows 未返回可用的 LOCALAPPDATA（为空），无法定位共享配置与刷新锁目录",
        )
        .into());
    }
    if !is_windows_absolute(trimmed) {
        return Err(failure(format!(
            "Windows LOCALAPPDATA 不是绝对盘符路径（{trimmed}），拒绝使用共享配置与刷新锁目录"
        ))
        .into());
    }
    Ok(trimmed.to_string())
}

/// Raw Windows lock directory used by the Windows `LockFileEx` coordination.
pub(crate) fn windows_lock_dir_from(local_app_data: Option<&str>) -> Option<PathBuf> {
    let trimmed = local_app_data?.trim();
    if !is_windows_absolute(trimmed) {
        return None;
    }
    let trimmed = trimmed.trim_end_matches(['\\', '/']);
    Some(PathBuf::from(format!("{trimmed}\\cairn\\locks")))
}

static WINDOWS_LOCAL_APPDATA: OnceLock<String> = OnceLock::new();

#[cfg(windows)]
pub(crate) fn native_windows_local_app_data() -> Option<String> {
    #[link(name = "shell32")]
    unsafe extern "system" {
        fn SHGetFolderPathW(
            window: *mut std::ffi::c_void,
            folder: i32,
            token: *mut std::ffi::c_void,
            flags: u32,
            path: *mut u16,
        ) -> i32;
    }
    const CSIDL_LOCAL_APPDATA: i32 = 0x001c;
    let mut path = [0u16; 260]; // SHGetFolderPathW requires a MAX_PATH buffer.
    // Null handles query the current user and the buffer stays valid for the call.
    let status = unsafe {
        SHGetFolderPathW(
            std::ptr::null_mut(),
            CSIDL_LOCAL_APPDATA,
            std::ptr::null_mut(),
            0,
            path.as_mut_ptr(),
        )
    };
    if status != 0 {
        return None;
    }
    let end = path.iter().position(|&ch| ch == 0)?;
    String::from_utf16(&path[..end]).ok()
}

/// Query the current Windows user's Local Application Data folder. Successful values are cached;
/// transient bridge errors are returned (never cached as `None`).
pub(crate) fn windows_local_app_data() -> Result<String> {
    if let Some(value) = WINDOWS_LOCAL_APPDATA.get() {
        return Ok(value.clone());
    }
    let raw = PowershellBridge
        .local_app_data()?
        .ok_or_else(|| failure("Windows 未返回 LOCALAPPDATA，无法定位共享配置与刷新锁目录"))?;
    let validated = validate_local_app_data(&raw)?;
    let _ = WINDOWS_LOCAL_APPDATA.set(validated.clone());
    Ok(validated)
}

// ---------------------------------------------------------------------------
// PowerShell / Win32 interop bridge
// ---------------------------------------------------------------------------

const CREDENTIAL_BRIDGE_SCRIPT: &str = r####"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class CredBridge {
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CredWriteW(ref CREDENTIALW credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CredDeleteW(string target, uint type, uint flags);
    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern void CredFree(IntPtr buffer);
}

[StructLayout(LayoutKind.Sequential)]
public struct FILETIME {
    public uint dwLowDateTime;
    public uint dwHighDateTime;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct CREDENTIALW {
    public uint Flags;
    public uint Type;
    public string TargetName;
    public string Comment;
    public FILETIME LastWritten;
    public uint CredentialBlobSize;
    public IntPtr CredentialBlob;
    public uint Persist;
    public uint AttributeCount;
    public IntPtr Attributes;
    public string TargetAlias;
    public string UserName;
}
'@

$inStream = [Console]::OpenStandardInput()
$reader = New-Object System.IO.StreamReader($inStream, (New-Object System.Text.UTF8Encoding($false)))
$reqText = $reader.ReadToEnd()
$reader.Dispose()

$out = $null
try {
    $req = $reqText | ConvertFrom-Json
    $action = [string]$req.action
    if ($action -eq 'localappdata') {
        $out = @{ ok = $true; localAppData = [Environment]::GetFolderPath('LocalApplicationData') }
    } else {
        $target = [string]$req.target
        if ([string]::IsNullOrEmpty($target)) { throw 'missing target' }
        if ($action -eq 'get') {
            $ptr = [IntPtr]::Zero
            if ([CredBridge]::CredReadW($target, 1, 0, [ref]$ptr)) {
                try {
                    $cred = [System.Runtime.InteropServices.Marshal]::PtrToStructure($ptr, [System.Type][CREDENTIALW])
                    $size = [int]$cred.CredentialBlobSize
                    $bytes = New-Object byte[] $size
                    if ($size -gt 0) { [System.Runtime.InteropServices.Marshal]::Copy($cred.CredentialBlob, $bytes, 0, $size) }
                    # Return the raw UTF-16LE bytes; Rust decodes strictly (rejecting
                    # odd lengths and lone surrogates) like native keyring does.
                    $out = @{ ok = $true; found = $true; blobBase64 = [Convert]::ToBase64String($bytes) }
                } finally {
                    [CredBridge]::CredFree($ptr)
                }
            } elseif ([System.Runtime.InteropServices.Marshal]::GetLastWin32Error() -eq 1168) {
                $out = @{ ok = $true; found = $false }
            } else {
                throw ('CredReadW failed: ' + [System.Runtime.InteropServices.Marshal]::GetLastWin32Error())
            }
        } elseif ($action -eq 'set') {
            $secret = [string]$req.secret
            $user = [string]$req.user
            $bytes = [System.Text.Encoding]::Unicode.GetBytes($secret)
            if ($bytes.Length -gt 2560) { throw 'credential too large (max 2560 bytes / 1280 UTF-16 code units)' }
            # Preserve existing metadata on rewrite (matches windows-native-keyring-store 1.1.0).
            $entryExisted = $false
            $existingUser = ''
            $existingComment = ''
            $existingAlias = ''
            $persist = 3
            $oldPtr = [IntPtr]::Zero
            if ([CredBridge]::CredReadW($target, 1, 0, [ref]$oldPtr)) {
                $entryExisted = $true
                try {
                    $old = [System.Runtime.InteropServices.Marshal]::PtrToStructure($oldPtr, [System.Type][CREDENTIALW])
                    $existingUser = [string]$old.UserName
                    $existingComment = [string]$old.Comment
                    $existingAlias = [string]$old.TargetAlias
                    $oldPersist = [int]$old.Persist
                    if ($oldPersist -ge 1 -and $oldPersist -le 3) { $persist = $oldPersist }
                } finally {
                    [CredBridge]::CredFree($oldPtr)
                }
            }
            # A brand-new entry gets the server/account as UserName; an existing
            # entry (even with an intentionally empty username) is preserved.
            if (-not $entryExisted) { $existingUser = $user }
            $pin = [System.Runtime.InteropServices.GCHandle]::Alloc($bytes, [System.Runtime.InteropServices.GCHandleType]::Pinned)
            try {
                $cred = New-Object CREDENTIALW
                $cred.Flags = 0
                $cred.Type = 1
                $cred.TargetName = $target
                $cred.Comment = $existingComment
                $cred.CredentialBlobSize = [uint32]$bytes.Length
                $cred.CredentialBlob = $pin.AddrOfPinnedObject()
                $cred.Persist = $persist
                $cred.AttributeCount = 0
                $cred.Attributes = [IntPtr]::Zero
                $cred.TargetAlias = $existingAlias
                $cred.UserName = $existingUser
                if (-not [CredBridge]::CredWriteW([ref]$cred, 0)) {
                    $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
                    if ($err -eq 1783 -or $err -eq 87) {
                        throw ('CredWriteW rejected credential (Win32 ' + $err + '): invalid size or encoding')
                    }
                    throw ('CredWriteW failed: ' + $err)
                }
            } finally {
                $pin.Free()
            }
            $out = @{ ok = $true }
        } elseif ($action -eq 'delete') {
            if ([CredBridge]::CredDeleteW($target, 1, 0)) {
                $out = @{ ok = $true }
            } elseif ([System.Runtime.InteropServices.Marshal]::GetLastWin32Error() -eq 1168) {
                $out = @{ ok = $true; missing = $true }
            } else {
                throw ('CredDeleteW failed: ' + [System.Runtime.InteropServices.Marshal]::GetLastWin32Error())
            }
        } else {
            throw 'unsupported action'
        }
    }
} catch {
    $out = @{ ok = $false; message = [string]$_.Exception.Message }
}

$json = ($out | ConvertTo-Json -Compress -Depth 4)
$outStream = [Console]::OpenStandardOutput()
$writer = New-Object System.IO.StreamWriter($outStream, (New-Object System.Text.UTF8Encoding($false)))
$writer.Write($json)
$writer.Flush()
$writer.Dispose()
"####;

const LOCK_BRIDGE_SCRIPT: &str = r####"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class WinLock {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool LockFileEx(IntPtr handle, uint flags, uint reserved, uint low, uint high, ref OVERLAPPED ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool UnlockFileEx(IntPtr handle, uint reserved, uint low, uint high, ref OVERLAPPED ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);
}

[StructLayout(LayoutKind.Sequential)]
public struct OVERLAPPED {
    public IntPtr Internal;
    public IntPtr InternalHigh;
    public uint Offset;
    public uint OffsetHigh;
    public IntPtr hEvent;
}
'@

$inStream = [Console]::OpenStandardInput()
$reader = New-Object System.IO.StreamReader($inStream, (New-Object System.Text.UTF8Encoding($false)))
$outStream = [Console]::OpenStandardOutput()
$writer = New-Object System.IO.StreamWriter($outStream, (New-Object System.Text.UTF8Encoding($false)))
$handle = [IntPtr]::Zero
try {
    $line = $reader.ReadLine()
    if ([string]::IsNullOrEmpty($line)) { throw 'missing request' }
    $req = $line | ConvertFrom-Json
    $dir = [string]$req.dir
    $file = [string]$req.file
    $timeoutMs = [int]$req.timeoutMs
    if ([string]::IsNullOrEmpty($dir) -or [string]::IsNullOrEmpty($file)) { throw 'missing lock path' }
    [System.IO.Directory]::CreateDirectory($dir) | Out-Null
    $path = [System.IO.Path]::Combine($dir, $file)
    # Use an unsigned decimal literal: Windows PowerShell 5.1 parses 0xC0000000
    # as a signed Int32 (-1073741824) and `[uint32]` casts it would throw.
    $handle = [WinLock]::CreateFileW($path, [uint32]3221225472, [uint32]3, [IntPtr]::Zero, [uint32]4, [uint32]0x80, [IntPtr]::Zero)
    if ($handle.ToInt64() -eq 0 -or $handle.ToInt64() -eq -1) {
        throw ('CreateFileW failed: ' + [System.Runtime.InteropServices.Marshal]::GetLastWin32Error())
    }
    $flags = [uint32](0x2 -bor 0x1)
    $ov = New-Object OVERLAPPED
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    $locked = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        if ([WinLock]::LockFileEx($handle, $flags, 0, 1, 0, [ref]$ov)) { $locked = $true; break }
        $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
        if ($err -ne 33) { throw ('LockFileEx failed: ' + $err) }
        Start-Sleep -Milliseconds 25
    }
    if (-not $locked) {
        $writer.Write("TIMEOUT`n"); $writer.Flush()
        [WinLock]::CloseHandle($handle) | Out-Null
        exit 1
    }
    $writer.Write("LOCKED`n"); $writer.Flush()
    $null = $reader.ReadLine()
    $null = [WinLock]::UnlockFileEx($handle, 0, 1, 0, [ref]$ov)
    $null = [WinLock]::CloseHandle($handle)
    exit 0
} catch {
    try { $writer.Write("ERROR`n"); $writer.Flush() } catch {}
    if ($handle.ToInt64() -ne 0 -and $handle.ToInt64() -ne -1) { try { [WinLock]::CloseHandle($handle) | Out-Null } catch {} }
    exit 1
}
"####;

fn encode_powershell(script: &str) -> String {
    let utf16: Vec<u8> = script
        .encode_utf16()
        .flat_map(|unit| unit.to_le_bytes())
        .collect();
    base64_encode(&utf16)
}

fn base64_encode(bytes: &[u8]) -> String {
    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let b0 = u32::from(chunk[0]);
        let b1 = u32::from(*chunk.get(1).unwrap_or(&0));
        let b2 = u32::from(*chunk.get(2).unwrap_or(&0));
        let n = (b0 << 16) | (b1 << 8) | b2;
        out.push(TABLE[((n >> 18) & 63) as usize] as char);
        out.push(TABLE[((n >> 12) & 63) as usize] as char);
        out.push(if chunk.len() > 1 {
            TABLE[((n >> 6) & 63) as usize] as char
        } else {
            '='
        });
        out.push(if chunk.len() > 2 {
            TABLE[(n & 63) as usize] as char
        } else {
            '='
        });
    }
    out
}

fn base64_decode(input: &str) -> Option<Vec<u8>> {
    fn value(byte: u8) -> Option<u32> {
        match byte {
            b'A'..=b'Z' => Some(u32::from(byte - b'A')),
            b'a'..=b'z' => Some(u32::from(byte - b'a') + 26),
            b'0'..=b'9' => Some(u32::from(byte - b'0') + 52),
            b'+' => Some(62),
            b'/' => Some(63),
            _ => None,
        }
    }
    let cleaned: Vec<u8> = input
        .bytes()
        .filter(|byte| !byte.is_ascii_whitespace())
        .collect();
    if !cleaned.len().is_multiple_of(4) {
        return None;
    }
    let mut out = Vec::with_capacity(cleaned.len() / 4 * 3);
    for chunk in cleaned.chunks(4) {
        let padding = chunk.iter().rev().take_while(|byte| **byte == b'=').count();
        if padding > 2 {
            return None;
        }
        let mut packed = 0u32;
        for (index, byte) in chunk.iter().enumerate() {
            let part = if *byte == b'=' { 0 } else { value(*byte)? };
            packed |= part << (18 - 6 * index as u32);
        }
        out.push((packed >> 16) as u8);
        if padding < 2 {
            out.push((packed >> 8) as u8);
        }
        if padding < 1 {
            out.push(packed as u8);
        }
    }
    Some(out)
}

/// Decode a UTF-16LE credential blob strictly: odd byte lengths and lone
/// surrogates are rejected (matching native keyring's `String::from_utf16`).
#[allow(clippy::chunks_exact_to_as_chunks)]
pub(crate) fn strict_utf16le(bytes: &[u8]) -> Result<String> {
    if !bytes.len().is_multiple_of(2) {
        return Err(failure("Windows 凭据 blob 不是有效 UTF-16（奇数字节长度）").into());
    }
    let units: Vec<u16> = bytes
        .chunks_exact(2)
        .map(|pair| u16::from_le_bytes([pair[0], pair[1]]))
        .collect();
    String::from_utf16(&units)
        .map_err(|_| failure("Windows 凭据 blob 不是有效 UTF-16（孤立代理项）").into())
}

/// A credential operation plus its secret payload, serialized to the bridge.
pub(crate) enum BridgeRequest<'a> {
    Get {
        target: &'a str,
    },
    Set {
        target: &'a str,
        user: &'a str,
        secret: &'a str,
    },
    Delete {
        target: &'a str,
    },
    LocalAppData,
}

impl BridgeRequest<'_> {
    fn to_json(&self) -> Value {
        match self {
            BridgeRequest::Get { target } => json!({ "action": "get", "target": target }),
            BridgeRequest::Set {
                target,
                user,
                secret,
            } => json!({ "action": "set", "target": target, "user": user, "secret": secret }),
            BridgeRequest::Delete { target } => json!({ "action": "delete", "target": target }),
            BridgeRequest::LocalAppData => json!({ "action": "localappdata" }),
        }
    }
}

/// A fully-assembled bridge invocation: fixed argv plus the secret-bearing stdin.
pub(crate) struct BridgeInvocation {
    pub program: PathBuf,
    pub args: Vec<OsString>,
    pub stdin: Vec<u8>,
}

pub(crate) fn build_bridge_invocation(
    program: PathBuf,
    request: &BridgeRequest<'_>,
) -> Result<BridgeInvocation> {
    let payload = serde_json::to_vec(&request.to_json())?;
    let args = vec![
        OsString::from("-NoProfile"),
        OsString::from("-NonInteractive"),
        OsString::from("-EncodedCommand"),
        OsString::from(encode_powershell(CREDENTIAL_BRIDGE_SCRIPT)),
    ];
    Ok(BridgeInvocation {
        program,
        args,
        stdin: payload,
    })
}

#[derive(Debug, Default)]
struct BridgeReply {
    found: bool,
    blob_base64: Option<String>,
    local_app_data: Option<String>,
}

impl BridgeReply {
    fn parse(text: &str) -> Result<Self> {
        let value: Value = serde_json::from_str(text.trim())
            .map_err(|error| failure(format!("解析 Windows 凭据桥接响应失败：{error}")))?;
        if value.get("ok").and_then(Value::as_bool) != Some(true) {
            let message = value
                .get("message")
                .and_then(Value::as_str)
                .unwrap_or("Windows 凭据桥接返回错误");
            return Err(failure(format!("Windows 凭据管理器操作失败：{message}")).into());
        }
        Ok(Self {
            found: value.get("found").and_then(Value::as_bool).unwrap_or(false),
            blob_base64: value
                .get("blobBase64")
                .and_then(Value::as_str)
                .map(str::to_string),
            local_app_data: value
                .get("localAppData")
                .and_then(Value::as_str)
                .map(str::to_string),
        })
    }
}

/// Abstraction over the Windows Credential Manager; injectable for unit tests.
pub(crate) trait CredentialBridge: Send + Sync {
    fn get(&self, target: &str) -> Result<Option<String>>;
    fn set(&self, target: &str, user: &str, secret: &str) -> Result<()>;
    fn delete(&self, target: &str) -> Result<()>;
}

/// Owns a spawned child so every early return, error or panic reaps it.
/// `std::process::Child::drop` neither kills nor waits, so an unguarded early
/// `?` would leak a Windows helper that holds pipes/locks.
struct ChildGuard {
    child: Child,
}

impl ChildGuard {
    fn new(child: Child) -> Self {
        Self { child }
    }

    /// Poll until the child exits before `deadline` (returns its status) or the
    /// deadline passes (returns `None`). Never kills; success decisions use this
    /// so a child that exits 0 after the deadline cannot be accepted.
    fn wait_until(&mut self, deadline: Instant) -> Option<ExitStatus> {
        loop {
            match self.child.try_wait() {
                Ok(Some(status)) => return Some(status),
                Ok(None) => {
                    if Instant::now() >= deadline {
                        return None;
                    }
                    std::thread::sleep(Duration::from_millis(10));
                }
                Err(_) => return None,
            }
        }
    }

    /// Bounded kill + reap used only as cleanup after a timeout/error. Never
    /// upgrades an already-timed-out operation to success.
    fn terminate(&mut self) {
        drop(self.child.stdin.take());
        let _ = self.child.kill();
        let reap_deadline = Instant::now() + Duration::from_secs(1);
        loop {
            match self.child.try_wait() {
                Ok(Some(_)) => return,
                Ok(None) if Instant::now() < reap_deadline => {
                    std::thread::sleep(Duration::from_millis(10));
                }
                _ => return,
            }
        }
    }
}

impl Drop for ChildGuard {
    fn drop(&mut self) {
        // Closing stdin lets a well-behaved helper exit; if it already exited,
        // avoid any further wait.
        drop(self.child.stdin.take());
        if matches!(self.child.try_wait(), Ok(Some(_))) {
            return;
        }
        self.terminate();
    }
}

/// Drain stderr on a background thread so a full diagnostic pipe cannot deadlock.
fn drain_stderr(stderr: ChildStderr) {
    std::thread::spawn(move || {
        let mut reader = BufReader::new(stderr);
        let mut buffer = [0u8; 8192];
        while matches!(reader.read(&mut buffer), Ok(n) if n > 0) {}
    });
}

fn read_stdout_with_deadline(stdout: ChildStdout, timeout: Duration) -> Result<Vec<u8>> {
    let (tx, rx) = mpsc::channel();
    std::thread::spawn(move || {
        let mut reader = BufReader::new(stdout);
        let mut out = Vec::new();
        let result = reader.read_to_end(&mut out).map(|_| out);
        let _ = tx.send(result);
    });
    match rx.recv_timeout(timeout) {
        Ok(Ok(bytes)) => Ok(bytes),
        Ok(Err(error)) => {
            Err(bridge_unavailable_error(&format!("读取桥接输出失败：{error}")).into())
        }
        Err(RecvTimeoutError::Timeout) => {
            Err(bridge_unavailable_error("Windows 凭据桥接超时").into())
        }
        Err(RecvTimeoutError::Disconnected) => {
            Err(bridge_unavailable_error("Windows 凭据桥接异常退出").into())
        }
    }
}

/// Run a program with piped stdio under a single end-to-end deadline, draining
/// stderr concurrently and reaping the child with only bounded operations.
fn run_capture(
    program: &Path,
    args: &[OsString],
    stdin_bytes: &[u8],
    timeout: Duration,
) -> Result<Vec<u8>> {
    if stdin_bytes.len() > MAX_BRIDGE_PAYLOAD_BYTES {
        return Err(bridge_unavailable_error("桥接请求超过允许的最大大小").into());
    }
    let deadline = Instant::now() + timeout;
    let child = Command::new(program)
        .args(args)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .map_err(|error| bridge_unavailable_error(&format!("启动桥接进程失败：{error}")))?;
    // Install the owner immediately after spawn, before extracting pipes/writing.
    let mut guard = ChildGuard::new(child);
    let mut stdin = guard
        .child
        .stdin
        .take()
        .ok_or_else(|| bridge_unavailable_error("无法打开桥接 stdin 管道"))?;
    let stdout = guard
        .child
        .stdout
        .take()
        .ok_or_else(|| bridge_unavailable_error("无法打开桥接 stdout 管道"))?;
    let stderr = guard
        .child
        .stderr
        .take()
        .ok_or_else(|| bridge_unavailable_error("无法打开桥接 stderr 管道"))?;
    drain_stderr(stderr);
    // Write stdin from a helper thread so a stalled reader cannot block us past
    // the deadline. The write result is reported back for explicit handling.
    let payload = stdin_bytes.to_vec();
    let (write_tx, write_rx) = mpsc::channel();
    std::thread::spawn(move || {
        let result = stdin.write_all(&payload).and_then(|_| stdin.flush());
        let _ = write_tx.send(result);
    });
    let remaining = deadline.saturating_duration_since(Instant::now());
    if remaining.is_zero() {
        return Err(bridge_unavailable_error("Windows 凭据桥接超时").into());
    }
    let output = read_stdout_with_deadline(stdout, remaining)?;
    match write_rx.recv_timeout(deadline.saturating_duration_since(Instant::now())) {
        Ok(Ok(())) => {}
        Ok(Err(error)) => {
            return Err(bridge_unavailable_error(&format!("写入桥接 stdin 失败：{error}")).into());
        }
        Err(RecvTimeoutError::Timeout) => {
            return Err(bridge_unavailable_error("写入桥接 stdin 超时").into());
        }
        Err(RecvTimeoutError::Disconnected) => {
            return Err(bridge_unavailable_error("写入桥接 stdin 失败").into());
        }
    }
    // Accept success only if the child exits before the shared deadline. A child
    // that emits output early but exits 0 late must NOT be reported as success.
    match guard.wait_until(deadline) {
        Some(status) if status.success() => Ok(output),
        Some(status) => Err(bridge_unavailable_error(&format!(
            "桥接进程退出码 {}",
            status.code().unwrap_or(-1)
        ))
        .into()),
        None => {
            guard.terminate();
            Err(bridge_unavailable_error("桥接进程未能正常退出（超时）").into())
        }
    }
}

pub(crate) struct PowershellBridge;

impl PowershellBridge {
    fn invoke(&self, request: &BridgeRequest<'_>) -> Result<BridgeReply> {
        let program = resolve_powershell().ok_or_else(|| {
            bridge_unavailable_error(
                "未找到 powershell.exe，且 /mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe 不存在",
            )
        })?;
        let invocation = build_bridge_invocation(program, request)?;
        let output = run_capture(
            &invocation.program,
            &invocation.args,
            &invocation.stdin,
            CREDENTIAL_INVOKE_TIMEOUT,
        )?;
        let text = String::from_utf8(output)
            .map_err(|_| bridge_unavailable_error("桥接返回非 UTF-8 输出"))?;
        if text.trim().is_empty() {
            return Err(bridge_unavailable_error("桥接未返回响应").into());
        }
        BridgeReply::parse(&text)
    }

    fn local_app_data(&self) -> Result<Option<String>> {
        Ok(self.invoke(&BridgeRequest::LocalAppData)?.local_app_data)
    }
}

impl CredentialBridge for PowershellBridge {
    fn get(&self, target: &str) -> Result<Option<String>> {
        let reply = self.invoke(&BridgeRequest::Get { target })?;
        if !reply.found {
            return Ok(None);
        }
        let encoded = reply
            .blob_base64
            .ok_or_else(|| failure("Windows 凭据桥接未返回凭据 blob"))?;
        let bytes =
            base64_decode(&encoded).ok_or_else(|| failure("Windows 凭据 blob 不是有效 Base64"))?;
        Ok(Some(strict_utf16le(&bytes)?))
    }

    fn set(&self, target: &str, user: &str, secret: &str) -> Result<()> {
        self.invoke(&BridgeRequest::Set {
            target,
            user,
            secret,
        })?;
        Ok(())
    }

    fn delete(&self, target: &str) -> Result<()> {
        self.invoke(&BridgeRequest::Delete { target })?;
        Ok(())
    }
}

// ---------------------------------------------------------------------------
// Windows-side refresh lock (LockFileEx) — DrvFs flock cannot coordinate with
// the Windows CLI, so the lock must be taken by a Windows process.
// ---------------------------------------------------------------------------

pub(crate) trait WindowsLockHandle: Send {}

/// Acquire an exclusive Windows file lock, blocking until success or timeout.
pub(crate) trait WindowsLockProvider: Send + Sync {
    fn acquire(
        &self,
        dir: &str,
        file: &str,
        timeout: Duration,
    ) -> Result<Box<dyn WindowsLockHandle>>;
}

pub(crate) struct PowershellLockProvider;

#[derive(Debug, PartialEq, Eq)]
enum LockLine {
    Locked,
    Timeout,
    Error,
    Eof,
    Unknown,
}

/// Classify the single helper output line. Unrecognized content is never echoed
/// (defensive redaction); callers map each variant to a safe diagnostic.
fn classify_lock_line(line: &str) -> LockLine {
    match line.trim() {
        "LOCKED" => LockLine::Locked,
        "TIMEOUT" => LockLine::Timeout,
        "ERROR" => LockLine::Error,
        "" => LockLine::Eof,
        _ => LockLine::Unknown,
    }
}

struct PowershellLockHandle {
    guard: ChildGuard,
    /// Dropping this sender makes the writer thread close stdin (EOF), which is
    /// how the helper is told to release the lock. This never blocks.
    release_tx: Option<mpsc::Sender<()>>,
}

impl WindowsLockHandle for PowershellLockHandle {}

impl PowershellLockHandle {
    fn release(&mut self) {
        // EOF-based release: drop the sender so the writer thread drops stdin.
        // Poll (not a fixed sleep) so a clean EOF exit returns immediately; if
        // the helper does not exit, force a bounded kill/reap.
        self.release_tx.take();
        let deadline = Instant::now() + LOCK_RELEASE_TIMEOUT;
        if self.guard.wait_until(deadline).is_none() {
            self.guard.terminate();
        }
    }
}

impl Drop for PowershellLockHandle {
    fn drop(&mut self) {
        self.release();
    }
}

impl WindowsLockProvider for PowershellLockProvider {
    fn acquire(
        &self,
        dir: &str,
        file: &str,
        timeout: Duration,
    ) -> Result<Box<dyn WindowsLockHandle>> {
        let program = resolve_powershell().ok_or_else(|| {
            bridge_unavailable_error(
                "未找到 powershell.exe，且 /mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe 不存在",
            )
        })?;
        let payload = serde_json::to_vec(&json!({
            "dir": dir,
            "file": file,
            "timeoutMs": timeout.as_millis() as u64,
        }))?;
        let mut request = payload;
        request.push(b'\n');
        if request.len() > MAX_BRIDGE_PAYLOAD_BYTES {
            return Err(bridge_unavailable_error("锁请求超过允许的最大大小").into());
        }
        let args = vec![
            OsString::from("-NoProfile"),
            OsString::from("-NonInteractive"),
            OsString::from("-EncodedCommand"),
            OsString::from(encode_powershell(LOCK_BRIDGE_SCRIPT)),
        ];
        // One end-to-end deadline covers request write, response and teardown.
        let deadline = Instant::now() + timeout;
        let child = Command::new(program)
            .args(&args)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .map_err(|error| bridge_unavailable_error(&format!("启动锁进程失败：{error}")))?;
        let mut guard = ChildGuard::new(child);
        let mut stdin = guard
            .child
            .stdin
            .take()
            .ok_or_else(|| bridge_unavailable_error("无法打开锁进程 stdin 管道"))?;
        let stdout = guard
            .child
            .stdout
            .take()
            .ok_or_else(|| bridge_unavailable_error("无法打开锁进程 stdout 管道"))?;
        let stderr = guard
            .child
            .stderr
            .take()
            .ok_or_else(|| bridge_unavailable_error("无法打开锁进程 stderr 管道"))?;
        drain_stderr(stderr);

        // Write from a helper thread so a non-reading child cannot block us, then
        // hold stdin open only until release signals EOF.
        let (write_tx, write_rx) = mpsc::channel();
        let (release_tx, release_rx) = mpsc::channel::<()>();
        std::thread::spawn(move || {
            let result = stdin.write_all(&request).and_then(|_| stdin.flush());
            let _ = write_tx.send(result);
            let _ = release_rx.recv();
            drop(stdin);
        });

        let (tx, rx) = mpsc::channel();
        std::thread::spawn(move || {
            let mut reader = BufReader::new(stdout);
            let mut line = String::new();
            let outcome = reader.read_line(&mut line).map(|_| line);
            let _ = tx.send(outcome);
        });

        let timeout_error = || -> Box<dyn std::error::Error + Send + Sync> {
            failure("等待其他 CLI 进程刷新登录态超时，已保留本地凭据，请稍后重试").into()
        };
        let remaining = deadline.saturating_duration_since(Instant::now());
        if remaining.is_zero() {
            return Err(timeout_error());
        }
        let line = match rx.recv_timeout(remaining) {
            Ok(Ok(line)) => line,
            Ok(Err(error)) => {
                if let Ok(Err(write_error)) = write_rx.try_recv() {
                    return Err(bridge_unavailable_error(&format!(
                        "写入锁请求失败：{write_error}"
                    ))
                    .into());
                }
                return Err(
                    bridge_unavailable_error(&format!("读取锁进程输出失败：{error}")).into(),
                );
            }
            Err(RecvTimeoutError::Timeout) => return Err(timeout_error()),
            Err(RecvTimeoutError::Disconnected) => {
                return Err(bridge_unavailable_error("锁进程异常退出").into());
            }
        };

        // A reply that arrives after the shared deadline is never accepted, even
        // if it says LOCKED (the helper must be told to release via EOF cleanup).
        if Instant::now() > deadline {
            return Err(timeout_error());
        }

        match classify_lock_line(&line) {
            LockLine::Locked => {
                if let Ok(Err(write_error)) = write_rx.try_recv() {
                    return Err(bridge_unavailable_error(&format!(
                        "写入锁请求失败：{write_error}"
                    ))
                    .into());
                }
                Ok(Box::new(PowershellLockHandle {
                    guard,
                    release_tx: Some(release_tx),
                }))
            }
            LockLine::Timeout => Err(timeout_error()),
            LockLine::Error => Err(bridge_unavailable_error("锁进程报告获取锁失败").into()),
            LockLine::Eof => Err(bridge_unavailable_error("锁进程在获取锁前退出").into()),
            LockLine::Unknown => Err(bridge_unavailable_error("锁进程返回无法识别的状态").into()),
        }
    }
}

#[cfg(test)]
pub(crate) struct MockCredentialBridge {
    value: std::sync::Mutex<std::collections::HashMap<String, String>>,
    fail: std::sync::Mutex<Option<String>>,
}

#[cfg(test)]
impl MockCredentialBridge {
    pub(crate) fn new() -> Self {
        Self {
            value: std::sync::Mutex::new(std::collections::HashMap::new()),
            fail: std::sync::Mutex::new(None),
        }
    }

    pub(crate) fn failing(message: &str) -> Self {
        Self {
            value: std::sync::Mutex::new(std::collections::HashMap::new()),
            fail: std::sync::Mutex::new(Some(message.to_string())),
        }
    }

    fn check_fail(&self) -> Result<()> {
        if let Some(message) = self.fail.lock().unwrap().clone() {
            return Err(failure(message).into());
        }
        Ok(())
    }
}

#[cfg(test)]
impl CredentialBridge for MockCredentialBridge {
    fn get(&self, target: &str) -> Result<Option<String>> {
        self.check_fail()?;
        Ok(self.value.lock().unwrap().get(target).cloned())
    }

    fn set(&self, target: &str, _user: &str, secret: &str) -> Result<()> {
        self.check_fail()?;
        self.value
            .lock()
            .unwrap()
            .insert(target.to_string(), secret.to_string());
        Ok(())
    }

    fn delete(&self, target: &str) -> Result<()> {
        self.check_fail()?;
        self.value.lock().unwrap().remove(target);
        Ok(())
    }
}

#[cfg(test)]
pub(crate) struct MockLockHandle {
    pub released: Arc<std::sync::atomic::AtomicBool>,
}

#[cfg(test)]
impl WindowsLockHandle for MockLockHandle {}

#[cfg(test)]
impl Drop for MockLockHandle {
    fn drop(&mut self) {
        self.released
            .store(true, std::sync::atomic::Ordering::SeqCst);
    }
}

#[cfg(test)]
pub(crate) struct MockLockProvider {
    pub acquired: Arc<std::sync::atomic::AtomicUsize>,
    pub released: Arc<std::sync::atomic::AtomicBool>,
    fail: bool,
}

#[cfg(test)]
impl MockLockProvider {
    pub(crate) fn succeeding() -> Self {
        Self {
            acquired: Arc::new(std::sync::atomic::AtomicUsize::new(0)),
            released: Arc::new(std::sync::atomic::AtomicBool::new(false)),
            fail: false,
        }
    }

    pub(crate) fn timing_out() -> Self {
        Self {
            acquired: Arc::new(std::sync::atomic::AtomicUsize::new(0)),
            released: Arc::new(std::sync::atomic::AtomicBool::new(false)),
            fail: true,
        }
    }
}

#[cfg(test)]
impl WindowsLockProvider for MockLockProvider {
    fn acquire(
        &self,
        _dir: &str,
        _file: &str,
        _timeout: Duration,
    ) -> Result<Box<dyn WindowsLockHandle>> {
        if self.fail {
            return Err(
                failure("等待其他 CLI 进程刷新登录态超时，已保留本地凭据，请稍后重试").into(),
            );
        }
        self.acquired
            .fetch_add(1, std::sync::atomic::Ordering::SeqCst);
        Ok(Box::new(MockLockHandle {
            released: self.released.clone(),
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn target_name_matches_keyring_v1_format() {
        assert_eq!(
            windows_target_name("https://cairn.example.com/"),
            "https://cairn.example.com/.cairn-cli"
        );
    }

    #[test]
    fn detects_wsl2_from_environment_and_kernel_markers() {
        assert!(detect_wsl2_from(Some("Ubuntu"), None, None, None));
        assert!(detect_wsl2_from(
            None,
            Some("/run/WSL/1_interop"),
            None,
            None
        ));
        assert!(detect_wsl2_from(
            None,
            None,
            Some("Linux version 6.18.58.1-microsoft-standard-WSL2"),
            None
        ));
        assert!(detect_wsl2_from(
            None,
            None,
            None,
            Some("5.15.90.1-microsoft")
        ));
        assert!(!detect_wsl2_from(
            Some("  "),
            None,
            Some("Linux version 6.1.0-13-amd64"),
            Some("6.1.0-13-amd64")
        ));
    }

    #[test]
    fn interop_detection_prefers_env_or_binfmt() {
        let missing = Path::new("/definitely/not/here/WSLInterop");
        assert!(interop_available_from(Some("/run/WSL/1_interop"), missing));
        assert!(!interop_available_from(None, missing));
        assert!(!interop_available_from(Some("   "), missing));

        let dir = tempfile::tempdir().unwrap();
        let binfmt = dir.path().join("WSLInterop");
        std::fs::write(&binfmt, b"").unwrap();
        assert!(interop_available_from(None, &binfmt));
    }

    #[test]
    fn backend_routing_matrix() {
        // auto: plain Linux desktop → native keyring
        assert_eq!(
            select_backend(None, true, false, false).unwrap(),
            CredentialBackend::LinuxKeyring
        );
        // auto: WSL2 with interop → windows bridge
        assert_eq!(
            select_backend(Some("auto"), true, true, true).unwrap(),
            CredentialBackend::WslWindows
        );
        // auto: WSL2 without interop fails closed
        assert!(select_backend(None, true, true, false).is_err());
        // explicit linux-keyring always wins
        assert_eq!(
            select_backend(Some("linux-keyring"), true, true, true).unwrap(),
            CredentialBackend::LinuxKeyring
        );
        // explicit windows-wsl on non-Linux is rejected
        assert!(select_backend(Some("windows-wsl"), false, false, true).is_err());
        // explicit windows-wsl without WSL2 is rejected
        assert!(select_backend(Some("windows-wsl"), true, false, false).is_err());
        // explicit windows-wsl without interop fails closed
        assert!(select_backend(Some("windows-wsl"), true, true, false).is_err());
        // unknown values are rejected
        assert!(select_backend(Some("keychain"), true, false, false).is_err());
    }

    #[test]
    fn fail_closed_message_is_actionable() {
        let error = select_backend(None, true, true, false).unwrap_err();
        let text = error.to_string();
        assert!(text.contains("interop"), "missing interop hint: {text}");
        assert!(text.contains("明文"), "missing no-plaintext hint: {text}");
    }

    #[test]
    fn maps_windows_paths_with_explicit_mount() {
        let mount = Path::new("/mnt/c");
        assert_eq!(
            map_windows_path_with_mount(r"C:\Users\deron\AppData\Local", mount).unwrap(),
            PathBuf::from("/mnt/c/Users/deron/AppData/Local")
        );
        assert_eq!(
            map_windows_path_with_mount("D:/data/AppData", Path::new("/mnt/d")).unwrap(),
            PathBuf::from("/mnt/d/data/AppData")
        );
        assert!(map_windows_path_with_mount(r"C:\Users\..\Windows", mount).is_none());
        assert!(map_windows_path_with_mount(r"..\evil", mount).is_none());
        assert!(map_windows_path_with_mount("1:\\nope", mount).is_none());
        assert!(map_windows_path_with_mount("relative/path", mount).is_none());
        assert!(map_windows_path_with_mount(r"C:relative", mount).is_none());
    }

    #[test]
    fn windows_config_path_uses_mount_root() {
        let base =
            map_windows_path_with_mount(r"C:\Users\deron\AppData\Local", Path::new("/mnt/c"))
                .unwrap();
        assert_eq!(
            base.join("cairn").join("config.json"),
            PathBuf::from("/mnt/c/Users/deron/AppData/Local/cairn/config.json")
        );
        assert_eq!(
            windows_lock_dir_from(Some(r"C:\Users\deron\AppData\Local")).unwrap(),
            PathBuf::from(r"C:\Users\deron\AppData\Local\cairn\locks")
        );
        assert!(windows_lock_dir_from(None).is_none());
    }

    #[test]
    fn powershell_resolution_prefers_path_then_fallback() {
        let fallback =
            PathBuf::from("/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe");
        let path =
            std::env::join_paths([PathBuf::from("/usr/bin"), PathBuf::from("/opt/ms")]).unwrap();
        // Found on PATH.
        let from_path = resolve_powershell_from(Some(path.as_os_str()), &fallback, |candidate| {
            candidate == Path::new("/opt/ms/powershell.exe")
        });
        assert_eq!(from_path, Some(PathBuf::from("/opt/ms/powershell.exe")));
        // Not on PATH → fallback when it exists.
        let only_fallback =
            resolve_powershell_from(Some(path.as_os_str()), &fallback, |candidate| {
                candidate == fallback.as_path()
            });
        assert_eq!(only_fallback, Some(fallback.clone()));
        // Neither exists → None.
        assert!(resolve_powershell_from(None, &fallback, |_| false).is_none());
    }

    #[test]
    fn base64_encodes_expected_padding() {
        assert_eq!(base64_encode(b"f"), "Zg==");
        assert_eq!(base64_encode(b"fo"), "Zm8=");
        assert_eq!(base64_encode(b"foo"), "Zm9v");
        assert_eq!(base64_encode(b"hello"), "aGVsbG8=");
        // -EncodedCommand consumes UTF-16LE bytes.
        let encoded = encode_powershell("A");
        assert_eq!(encoded, base64_encode(&[0x41, 0x00]));
    }

    #[test]
    fn bridge_invocation_keeps_secret_out_of_argv() {
        let secret = "access_token=SUPER-SECRET-value&refresh_token=ALSO-SECRET";
        let server = "https://wsl2-cred-roundtrip-test.invalid/";
        let target = windows_target_name(server);
        let invocation = build_bridge_invocation(
            PathBuf::from("/mnt/c/Windows/powershell.exe"),
            &BridgeRequest::Set {
                target: &target,
                user: server,
                secret,
            },
        )
        .unwrap();

        let joined_args = invocation
            .args
            .iter()
            .map(|arg| arg.to_string_lossy().into_owned())
            .collect::<Vec<_>>()
            .join(" ");
        assert!(
            !joined_args.contains("SUPER-SECRET"),
            "secret leaked into argv: {joined_args}"
        );
        assert!(!joined_args.contains("ALSO-SECRET"));
        // The fixed bootstrap is the only script-bearing argument.
        assert_eq!(invocation.args[0], OsString::from("-NoProfile"));
        assert_eq!(invocation.args[1], OsString::from("-NonInteractive"));
        assert_eq!(invocation.args[2], OsString::from("-EncodedCommand"));

        let stdin = String::from_utf8(invocation.stdin).unwrap();
        assert!(stdin.contains("SUPER-SECRET"));
        assert!(stdin.contains(&target));
    }

    #[test]
    fn bridge_reply_maps_not_found_and_errors() {
        let not_found = BridgeReply::parse(r#"{"ok":true,"found":false}"#).unwrap();
        assert!(!not_found.found);
        assert!(not_found.blob_base64.is_none());

        let found = BridgeReply::parse(r#"{"ok":true,"found":true,"blobBase64":"eA=="}"#).unwrap();
        assert!(found.found);
        assert_eq!(found.blob_base64.as_deref(), Some("eA=="));

        let error = BridgeReply::parse(r#"{"ok":false,"message":"boom"}"#);
        assert!(error.is_err());
    }

    /// Opt-in live check against the real Windows Credential Manager. It only
    /// ever touches a disposable synthetic target and removes it afterwards, so
    /// the user's real `https://cairn.example.com/` entry is never modified.
    /// Set `CAIRN_WSL_LIVE_CRED_TEST=1` to run.
    #[test]
    fn live_windows_credential_roundtrip_for_disposable_target() {
        if std::env::var("CAIRN_WSL_LIVE_CRED_TEST").ok().as_deref() != Some("1") {
            return;
        }
        let bridge = PowershellBridge;
        let server = "https://wsl2-cred-roundtrip-test.invalid/";
        let target = windows_target_name(server);
        // Remove any stale synthetic entry before starting.
        bridge.delete(&target).unwrap();
        let secret = r#"{"accessToken":"synthetic-token","refreshToken":"synthetic-refresh"}"#;
        bridge.set(&target, server, secret).unwrap();
        assert_eq!(bridge.get(&target).unwrap().as_deref(), Some(secret));
        bridge.delete(&target).unwrap();
        assert!(bridge.get(&target).unwrap().is_none());
        // Deleting a now-missing entry stays idempotent.
        bridge.delete(&target).unwrap();
    }

    #[test]
    fn windows_absolute_rejects_drive_relative_forms() {
        assert!(is_windows_absolute(r"C:\Users\deron"));
        assert!(is_windows_absolute("D:/data"));
        assert!(!is_windows_absolute(r"C:relative"));
        assert!(!is_windows_absolute("relative/path"));
        assert!(!is_windows_absolute("1:\\nope"));
        assert!(!is_windows_absolute(""));
        assert!(map_windows_path_to_mnt(r"C:relative").is_none());
    }

    #[test]
    fn parses_automount_root_from_wsl_conf() {
        let conf = "[boot]\nsystemd=true\n\n[automount]\nroot = /windows\n";
        assert_eq!(parse_automount_root(conf).as_deref(), Some("/windows"));
        let quoted = "[automount]\nroot = \"/drives/\"\n";
        assert_eq!(parse_automount_root(quoted).as_deref(), Some("/drives"));
        // `root=/` and `root=///` must stay an absolute root, never become an empty path.
        assert_eq!(
            parse_automount_root("[automount]\nroot=/\n").as_deref(),
            Some("/")
        );
        assert_eq!(
            parse_automount_root("[automount]\nroot=///\n").as_deref(),
            Some("/")
        );
        assert!(parse_automount_root("[interop]\nenabled=true\n").is_none());
    }

    #[test]
    fn decodes_octal_mount_escapes_and_matches_drive_by_source() {
        assert_eq!(decode_mount_field(r"C:\134"), r"C:\");
        assert_eq!(decode_mount_field(r"/mnt/my\040drive"), "/mnt/my drive");
        assert_eq!(decode_mount_field("/plain/path"), "/plain/path");

        let mounts = "C:\\134 /mnt/my\\040drive 9p rw,aname=drvfs;path=C:\\;uid=1000 0 0\n";
        assert_eq!(
            find_drive_mount(mounts, 'c'),
            Some(PathBuf::from("/mnt/my drive"))
        );
        // The drive matches by source, not by mountpoint basename.
        let odd = "D:\\134 /mnt/weird 9p rw,aname=drvfs;path=D:\\ 0 0\n";
        assert_eq!(
            find_drive_mount(odd, 'd'),
            Some(PathBuf::from("/mnt/weird"))
        );
        assert!(find_drive_mount(odd, 'c').is_none());
        // Unrelated 9p mounts are ignored.
        assert!(find_drive_mount("drivers /usr/lib/wsl/drivers 9p ro 0 0\n", 'c').is_none());
    }

    #[test]
    fn resolves_automount_root_and_requires_existing_mount() {
        let conf = "[automount]\nroot = /windows\n";
        let mounts = "C:\\134 /mnt/c 9p rw,aname=drvfs;path=C:\\ 0 0\n";
        assert_eq!(
            resolve_drive_mount_from('c', Some(conf), Some(mounts), |path| {
                path == Path::new("/windows/c")
            }),
            Some(PathBuf::from("/windows/c"))
        );
        assert_eq!(
            resolve_drive_mount_from('c', None, Some(mounts), |path| {
                path == Path::new("/mnt/c")
            }),
            Some(PathBuf::from("/mnt/c"))
        );
        // Unmounted drive and a configured-but-missing mount are both rejected.
        assert!(resolve_drive_mount_from('z', None, Some(mounts), |_| true).is_none());
        assert!(resolve_drive_mount_from('c', Some(conf), Some(mounts), |_| false).is_none());
        // A relative automount root is ignored (falls back to /proc/mounts).
        assert_eq!(
            resolve_drive_mount_from(
                'c',
                Some("[automount]\nroot = windows\n"),
                Some(mounts),
                |path| path == Path::new("/mnt/c")
            ),
            Some(PathBuf::from("/mnt/c"))
        );
        // `root=/` must produce a rooted POSIX `/c`, never a relative `c`.
        let resolved = resolve_drive_mount_from('c', Some("[automount]\nroot=/\n"), None, |path| {
            path == Path::new("/c")
        })
        .expect("absolute root mapping");
        assert!(resolved.has_root());
        #[cfg(unix)]
        assert!(resolved.is_absolute());
        assert_eq!(resolved, PathBuf::from("/c"));
        // A verified mount-table match wins over a guessed automount path.
        assert_eq!(
            resolve_drive_mount_from('c', Some(conf), Some(mounts), |_| true),
            Some(PathBuf::from("/mnt/c"))
        );
    }

    #[test]
    fn maps_with_explicit_mount_root() {
        assert_eq!(
            map_windows_path_with_mount(r"C:\Users\deron\AppData\Local", Path::new("/windows/c")),
            Some(PathBuf::from("/windows/c/Users/deron/AppData/Local"))
        );
        assert_eq!(
            map_windows_path_with_mount(r"C:\", Path::new("/mnt/c")),
            Some(PathBuf::from("/mnt/c"))
        );
    }

    #[test]
    fn rejects_empty_or_relative_local_app_data() {
        assert!(validate_local_app_data("").is_err());
        assert!(validate_local_app_data("   ").is_err());
        assert!(validate_local_app_data(r"C:relative").is_err());
        assert!(validate_local_app_data("relative/path").is_err());
        assert_eq!(
            validate_local_app_data(r"  C:\Users\deron\AppData\Local  ").unwrap(),
            r"C:\Users\deron\AppData\Local"
        );
        // Lock dir builder rejects relative/empty input.
        assert!(windows_lock_dir_from(Some("")).is_none());
        assert!(windows_lock_dir_from(Some(r"C:relative")).is_none());
        assert!(windows_lock_dir_from(None).is_none());
    }

    #[test]
    fn classifies_lock_helper_lines() {
        assert_eq!(classify_lock_line("LOCKED\n"), LockLine::Locked);
        assert_eq!(classify_lock_line("TIMEOUT\n"), LockLine::Timeout);
        assert_eq!(classify_lock_line("ERROR\n"), LockLine::Error);
        assert_eq!(classify_lock_line(""), LockLine::Eof);
        assert_eq!(classify_lock_line("garbage"), LockLine::Unknown);
    }

    #[test]
    fn base64_and_strict_utf16le_roundtrip() {
        let bytes = [0x41, 0x00, 0x42, 0x00];
        assert_eq!(base64_decode(&base64_encode(&bytes)).unwrap(), bytes);
        assert_eq!(strict_utf16le(&bytes).unwrap(), "AB");
        // Unpaired high surrogate must be rejected, not replaced.
        assert!(strict_utf16le(&[0x00, 0xD8]).is_err());
        // Odd byte length must be rejected.
        assert!(strict_utf16le(&[0x41]).is_err());
    }

    #[cfg(unix)]
    fn sh(args: &str) -> (PathBuf, Vec<OsString>) {
        (
            PathBuf::from("/bin/sh"),
            vec![OsString::from("-c"), OsString::from(args)],
        )
    }

    #[cfg(windows)]
    fn cmd(args: &str) -> (PathBuf, Vec<OsString>) {
        (
            PathBuf::from("cmd.exe"),
            vec![OsString::from("/C"), OsString::from(args)],
        )
    }

    #[cfg(unix)]
    #[test]
    fn run_capture_reports_early_exit() {
        let (program, args) = sh("exit 3");
        let error = run_capture(&program, &args, b"", Duration::from_secs(5)).unwrap_err();
        assert!(
            error.to_string().contains("退出码"),
            "unexpected error: {error}"
        );
    }

    #[cfg(windows)]
    #[test]
    fn run_capture_reports_early_exit_windows() {
        let (program, args) = cmd("exit 3");
        let error = run_capture(&program, &args, b"", Duration::from_secs(5)).unwrap_err();
        assert!(
            error.to_string().contains("退出码"),
            "unexpected error: {error}"
        );
    }

    #[cfg(unix)]
    #[test]
    fn run_capture_enforces_timeout() {
        let (program, args) = sh("sleep 30");
        let started = Instant::now();
        let error = run_capture(&program, &args, b"", Duration::from_millis(300)).unwrap_err();
        assert!(
            error.to_string().contains("超时"),
            "unexpected error: {error}"
        );
        assert!(
            started.elapsed() < Duration::from_secs(10),
            "timeout did not return promptly"
        );
    }

    #[cfg(windows)]
    #[test]
    fn run_capture_enforces_timeout_windows() {
        let (program, args) = cmd("ping -n 30 127.0.0.1 >NUL");
        let started = Instant::now();
        let error = run_capture(&program, &args, b"", Duration::from_millis(300)).unwrap_err();
        assert!(
            error.to_string().contains("超时"),
            "unexpected error: {error}"
        );
        assert!(started.elapsed() < Duration::from_secs(10));
    }

    #[cfg(unix)]
    #[test]
    fn run_capture_drains_noisy_stderr() {
        let (program, args) = sh("head -c 300000 /dev/zero >&2; printf done");
        let output = run_capture(&program, &args, b"", Duration::from_secs(10)).unwrap();
        assert_eq!(output, b"done");
    }

    #[cfg(unix)]
    #[test]
    fn run_capture_propagates_writer_error() {
        // The child exits without reading; a >pipe-buffer request breaks the write.
        let (program, args) = sh("exit 0");
        let payload = vec![b'x'; 300_000];
        let error = run_capture(&program, &args, &payload, Duration::from_secs(5)).unwrap_err();
        assert!(
            error.to_string().contains("写入"),
            "unexpected error: {error}"
        );
    }

    #[cfg(unix)]
    #[test]
    fn run_capture_timeout_returns_no_partial_output() {
        let (program, args) = sh("printf partial; sleep 30");
        let error = run_capture(&program, &args, b"", Duration::from_millis(300)).unwrap_err();
        assert!(
            error.to_string().contains("超时"),
            "unexpected error: {error}"
        );
    }

    #[cfg(unix)]
    #[test]
    fn run_capture_rejects_late_success_after_deadline() {
        // Emit a complete reply, close stdout early, then exit 0 well after the
        // deadline. This must be reported as a timeout, never as success.
        let (program, args) = sh("printf done; exec 1>&-; sleep 1; exit 0");
        let started = Instant::now();
        let outcome = run_capture(&program, &args, b"", Duration::from_millis(100));
        assert!(
            outcome.is_err(),
            "late exit must not be accepted as success"
        );
        assert!(
            outcome.unwrap_err().to_string().contains("超时"),
            "expected timeout diagnostic"
        );
        assert!(started.elapsed() < Duration::from_secs(4));
    }

    #[test]
    fn run_capture_rejects_oversized_payload() {
        let payload = vec![b'x'; MAX_BRIDGE_PAYLOAD_BYTES + 1];
        let error = run_capture(
            Path::new("/nonexistent"),
            &[],
            &payload,
            Duration::from_secs(1),
        )
        .unwrap_err();
        assert!(
            error.to_string().contains("最大大小"),
            "unexpected error: {error}"
        );
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn child_guard_kills_and_reaps_on_drop() {
        let child = Command::new("/bin/sh")
            .arg("-c")
            .arg("sleep 30")
            .spawn()
            .unwrap();
        let guard = ChildGuard::new(child);
        let pid = guard.child.id();
        assert!(Path::new(&format!("/proc/{pid}")).exists());
        drop(guard);
        let deadline = Instant::now() + Duration::from_secs(5);
        while Instant::now() < deadline {
            if !Path::new(&format!("/proc/{pid}")).exists() {
                return;
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        panic!("child {pid} was not reaped after Drop");
    }

    #[cfg(windows)]
    #[test]
    fn child_guard_drop_is_bounded_windows() {
        let child = Command::new("cmd.exe")
            .args(["/C", "ping -n 30 127.0.0.1 >NUL"])
            .spawn()
            .unwrap();
        let guard = ChildGuard::new(child);
        let started = Instant::now();
        drop(guard);
        assert!(
            started.elapsed() < Duration::from_secs(6),
            "ChildGuard::drop must not block indefinitely"
        );
    }

    /// Opt-in live test on WSL2: real Windows `LockFileEx` contention plus token
    /// writeback while the lock is held. Uses a disposable directory under
    /// `%LOCALAPPDATA%` and a synthetic credential target, both cleaned up.
    /// Set `CAIRN_WSL_LIVE_LOCK_TEST=1` to run.
    #[cfg(target_os = "linux")]
    #[test]
    fn live_windows_lock_contention_and_credential_writeback() {
        if std::env::var("CAIRN_WSL_LIVE_LOCK_TEST").ok().as_deref() != Some("1") {
            return;
        }
        let local_app_data = windows_local_app_data().expect("LOCALAPPDATA");
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let win_dir = format!(
            "{}\\cairn\\locks-test-{}-{}",
            local_app_data.trim_end_matches(['\\', '/']),
            std::process::id(),
            nanos
        );
        let mapped_dir = map_windows_path_to_mnt(&win_dir).expect("mapped test dir");
        let provider = PowershellLockProvider;

        // A holds the lock; B must contend and time out.
        let guard_a = provider
            .acquire(&win_dir, "refresh-live-test.lock", Duration::from_secs(10))
            .expect("acquire A");
        let contended = provider.acquire(
            &win_dir,
            "refresh-live-test.lock",
            Duration::from_millis(500),
        );
        assert!(contended.is_err(), "second lock must contend");

        // While the lock is held, the real bridge round-trips a synthetic token.
        let bridge = PowershellBridge;
        let server = "https://wsl2-lock-live-test.invalid/";
        let target = windows_target_name(server);
        bridge.delete(&target).unwrap();
        bridge.set(&target, server, "lock-held-secret").unwrap();
        assert_eq!(
            bridge.get(&target).unwrap().as_deref(),
            Some("lock-held-secret")
        );
        bridge.delete(&target).unwrap();
        assert!(bridge.get(&target).unwrap().is_none());

        // Release A; B can then acquire.
        drop(guard_a);
        let guard_b = provider
            .acquire(&win_dir, "refresh-live-test.lock", Duration::from_secs(10))
            .expect("acquire B after release");
        drop(guard_b);

        let _ = std::fs::remove_dir_all(&mapped_dir);
        assert!(!mapped_dir.exists(), "disposable lock dir must be removed");
    }
}
