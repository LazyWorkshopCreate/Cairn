use std::{
    future::Future,
    io::{self, IsTerminal, Read},
    time::Duration,
};

use base64::{Engine, engine::general_purpose::URL_SAFE_NO_PAD};
use reqwest::{Client, Url};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::TcpListener,
};
use zeroize::Zeroizing;

use crate::{
    CLIENT_ID, REFRESH_HTTP_TIMEOUT, REFRESH_LOCK_TIMEOUT, Result, TokenReply, TokenStore,
    acquire_refresh_lock, build_token_store, default_config_path, endpoint, failure,
    save_default_server, store_token_with, verify_instance,
};

pub(crate) const DEVICE_AUTHORIZE_PATH: &str = "/v1/auth/oidc/device-authorize";
pub(crate) const CALLBACK_PATH: &str = "/callback";
pub(crate) const EXTERNAL_BROWSER_GRANT_TYPE: &str =
    "urn:cairn:params:oauth:grant-type:external_browser_login";
pub(crate) const MAX_LOOPBACK_REQUEST_BYTES: usize = 8 * 1024;
pub(crate) const READ_TIMEOUT: Duration = Duration::from_secs(5);
pub(crate) const TOTAL_TIMEOUT: Duration = Duration::from_secs(5 * 60);

const STATIC_CSP: &str = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct AuthConfigReply {
    instance_id: String,
    #[serde(default)]
    canonical_origin: String,
    #[serde(default)]
    device_browser_login_enabled: bool,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct StartDeviceLoginPayload<'a> {
    client_id: &'a str,
    device_name: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    provider_slug: Option<&'a str>,
    code_challenge: &'a str,
    client_state: &'a str,
    redirect_mode: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    loopback_port: Option<u16>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct StartDeviceLoginReply {
    authorize_url: String,
}

pub(crate) fn generate_pkce() -> Result<(Zeroizing<String>, String)> {
    let mut bytes = [0u8; 32];
    getrandom::fill(&mut bytes).map_err(|_| failure("无法生成安全随机数"))?;
    let verifier = Zeroizing::new(URL_SAFE_NO_PAD.encode(bytes));
    let challenge = URL_SAFE_NO_PAD.encode(Sha256::digest(verifier.as_bytes()));
    Ok((verifier, challenge))
}

pub(crate) fn generate_client_state() -> Result<String> {
    let mut bytes = [0u8; 32];
    getrandom::fill(&mut bytes).map_err(|_| failure("无法生成安全随机数"))?;
    Ok(URL_SAFE_NO_PAD.encode(bytes))
}

pub(crate) fn is_base64url_secret_43(value: &str) -> bool {
    value.len() == 43
        && value
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_'))
}

fn ct_eq(left: &[u8], right: &[u8]) -> bool {
    if left.len() != right.len() {
        return false;
    }
    let mut diff = 0u8;
    for (a, b) in left.iter().zip(right.iter()) {
        diff |= a ^ b;
    }
    diff == 0
}

fn normalized_origin(url: &Url) -> String {
    let host = url.host_str().unwrap_or_default().to_ascii_lowercase();
    let default_port = match url.scheme() {
        "https" => Some(443),
        "http" => Some(80),
        _ => None,
    };
    match url.port() {
        Some(port) if Some(port) != default_port => format!("{}://{host}:{port}", url.scheme()),
        _ => format!("{}://{host}", url.scheme()),
    }
}

pub(crate) fn validate_authorize_url(
    raw: &str,
    server: &Url,
    canonical_origin: Option<&str>,
) -> Result<Url> {
    let trimmed = raw.trim();
    if trimmed.is_empty()
        || trimmed
            .chars()
            .any(|c| c.is_control() || c.is_whitespace() || c == '\\')
    {
        return Err(failure("服务端返回的授权地址格式无效").into());
    }
    let url = Url::parse(trimmed).map_err(|_| failure("服务端返回的授权地址格式无效"))?;
    if !matches!(url.scheme(), "http" | "https")
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
        || url.path() != DEVICE_AUTHORIZE_PATH
    {
        return Err(failure("服务端返回的授权地址不符合安全要求").into());
    }
    if server.scheme() == "https" && url.scheme() != "https" {
        return Err(failure("拒绝从 HTTPS 降级到 HTTP 授权地址").into());
    }

    let url_origin = normalized_origin(&url);
    let server_origin = normalized_origin(server);
    let canonical_ok = canonical_origin
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .and_then(|value| Url::parse(value).ok())
        .is_some_and(|parsed| {
            parsed.username().is_empty()
                && parsed.password().is_none()
                && parsed.fragment().is_none()
                && parsed.query().is_none()
                && url_origin == normalized_origin(&parsed)
        });
    if url_origin != server_origin {
        if !canonical_ok {
            return Err(failure("服务端返回的授权地址与当前服务器域名不匹配").into());
        }
        // Cross-origin canonicalOrigin must strictly use HTTPS (blocks HTTPS->HTTP downgrade & unconsented HTTP).
        if url.scheme() != "https" {
            return Err(failure("跨源授权地址必须使用 HTTPS，已拒绝明文 HTTP").into());
        }
    }

    let pairs: Vec<_> = url.query_pairs().collect();
    if pairs.len() != 1 || pairs[0].0 != "h" || !is_base64url_secret_43(&pairs[0].1) {
        return Err(failure("授权地址缺少唯一有效的 h 参数").into());
    }
    Ok(url)
}

async fn verify_canonical_origin_if_needed(
    authorize_url: &Url,
    server: &Url,
    expected_instance_id: &str,
    client: &Client,
) -> Result<()> {
    let auth_origin = normalized_origin(authorize_url);
    if auth_origin == normalized_origin(server) {
        return Ok(());
    }
    if authorize_url.scheme() != "https" {
        return Err(failure("跨源授权地址必须使用 HTTPS，已拒绝明文 HTTP").into());
    }
    let config_url = Url::parse(&format!("{auth_origin}/v1/auth/config"))
        .map_err(|_| failure("规范管理域名格式无效"))?;
    let response = client
        .get(config_url)
        .timeout(REFRESH_HTTP_TIMEOUT)
        .send()
        .await?;
    if !response.status().is_success() {
        return Err(failure(format!(
            "无法复核规范管理域名实例标识（HTTP {}）",
            response.status()
        ))
        .into());
    }
    let reply: AuthConfigReply = response
        .json()
        .await
        .map_err(|_| failure("规范管理域名认证配置无效"))?;
    if !reply.instance_id.eq_ignore_ascii_case(expected_instance_id) {
        return Err(failure("规范管理域名实例标识与当前服务端不匹配").into());
    }
    Ok(())
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn detect_headless_from(
    no_browser: bool,
    display: Option<&str>,
    wayland_display: Option<&str>,
    ssh_connection: Option<&str>,
    ssh_tty: Option<&str>,
    wsl_distro: Option<&str>,
    wsl_interop: Option<&str>,
    proc_version: Option<&str>,
    dockerenv_exists: bool,
    container_env: Option<&str>,
) -> bool {
    if no_browser {
        return true;
    }
    let nonempty = |value: Option<&str>| value.is_some_and(|v| !v.trim().is_empty());
    if nonempty(display) || nonempty(wayland_display) {
        return false;
    }
    let wsl_proc = proc_version.is_some_and(|v| {
        let lower = v.to_ascii_lowercase();
        lower.contains("microsoft") || lower.contains("wsl")
    });
    nonempty(ssh_connection)
        || nonempty(ssh_tty)
        || nonempty(wsl_distro)
        || nonempty(wsl_interop)
        || wsl_proc
        || dockerenv_exists
        || nonempty(container_env)
}

pub(crate) fn detect_headless(no_browser: bool) -> bool {
    let env_opt = |name: &str| std::env::var(name).ok();
    let proc_version = std::fs::read_to_string("/proc/version").ok();
    let dockerenv_exists = std::path::Path::new("/.dockerenv").exists();
    detect_headless_from(
        no_browser,
        env_opt("DISPLAY").as_deref(),
        env_opt("WAYLAND_DISPLAY").as_deref(),
        env_opt("SSH_CONNECTION").as_deref(),
        env_opt("SSH_TTY").as_deref(),
        env_opt("WSL_DISTRO_NAME").as_deref(),
        env_opt("WSL_INTEROP").as_deref(),
        proc_version.as_deref(),
        dockerenv_exists,
        env_opt("container").as_deref(),
    )
}

pub(crate) fn open_system_browser(url: &Url) -> Result<()> {
    if !matches!(url.scheme(), "http" | "https") {
        return Err(failure("拒绝打开非 HTTP/HTTPS 授权链接").into());
    }
    #[cfg(target_os = "macos")]
    {
        std::process::Command::new("open")
            .arg(url.as_str())
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .map_err(|error| failure(format!("无法拉起系统浏览器：{error}")))?;
        Ok(())
    }
    #[cfg(target_os = "linux")]
    {
        std::process::Command::new("xdg-open")
            .arg(url.as_str())
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .map_err(|error| failure(format!("无法拉起系统浏览器：{error}")))?;
        Ok(())
    }
    #[cfg(windows)]
    {
        open_browser_windows(url.as_str())
    }
    #[cfg(not(any(target_os = "macos", target_os = "linux", windows)))]
    {
        Err(failure("当前平台不支持自动打开浏览器，请手动访问上述地址").into())
    }
}

#[cfg(windows)]
fn open_browser_windows(url: &str) -> Result<()> {
    use std::ffi::OsStr;
    use std::os::windows::ffi::OsStrExt;
    use std::ptr;

    #[link(name = "shell32")]
    unsafe extern "system" {
        fn ShellExecuteW(
            hwnd: *mut core::ffi::c_void,
            operation: *const u16,
            file: *const u16,
            parameters: *const u16,
            directory: *const u16,
            show_cmd: i32,
        ) -> isize;
    }

    const SW_SHOWNORMAL: i32 = 1;
    let operation: Vec<u16> = OsStr::new("open").encode_wide().chain(Some(0)).collect();
    let target: Vec<u16> = OsStr::new(url).encode_wide().chain(Some(0)).collect();
    // SAFETY: Both pointers reference valid null-terminated UTF-16 buffers that outlive the call;
    // unused optional parameters are null.
    let result = unsafe {
        ShellExecuteW(
            ptr::null_mut(),
            operation.as_ptr(),
            target.as_ptr(),
            ptr::null(),
            ptr::null(),
            SW_SHOWNORMAL,
        )
    };
    if result <= 32 {
        return Err(failure(format!("无法拉起系统浏览器（ShellExecuteW 返回 {result}）")).into());
    }
    Ok(())
}

#[derive(Clone)]
struct SharedEchoGuard {
    #[cfg(unix)]
    state: std::sync::Arc<std::sync::Mutex<Option<String>>>,
    #[cfg(windows)]
    state: std::sync::Arc<std::sync::Mutex<Option<(usize, u32)>>>,
}

impl SharedEchoGuard {
    fn try_disable_echo(is_tty: bool) -> Result<Self> {
        #[cfg(unix)]
        {
            Self::try_disable_echo_with(is_tty, capture_and_disable_stty_echo)
        }
        #[cfg(windows)]
        {
            Self::try_disable_echo_with(is_tty, capture_and_disable_console_echo)
        }
        #[cfg(not(any(unix, windows)))]
        {
            if is_tty {
                return Err(failure("当前平台不支持关闭终端回显，已中止手动授权码输入").into());
            }
            Ok(Self {})
        }
    }

    #[cfg(unix)]
    fn try_disable_echo_with<F: FnOnce() -> Option<String>>(
        is_tty: bool,
        disable: F,
    ) -> Result<Self> {
        if !is_tty {
            return Ok(Self {
                state: std::sync::Arc::new(std::sync::Mutex::new(None)),
            });
        }
        let saved = disable().ok_or_else(|| {
            failure("无法关闭终端回显，已中止手动授权码输入（请改用管道 stdin 或浏览器回环模式）")
        })?;
        Ok(Self {
            state: std::sync::Arc::new(std::sync::Mutex::new(Some(saved))),
        })
    }

    #[cfg(windows)]
    fn try_disable_echo_with<F: FnOnce() -> Option<(usize, u32)>>(
        is_tty: bool,
        disable: F,
    ) -> Result<Self> {
        if !is_tty {
            return Ok(Self {
                state: std::sync::Arc::new(std::sync::Mutex::new(None)),
            });
        }
        let saved = disable().ok_or_else(|| {
            failure("无法关闭终端回显，已中止手动授权码输入（请改用管道 stdin 或浏览器回环模式）")
        })?;
        Ok(Self {
            state: std::sync::Arc::new(std::sync::Mutex::new(Some(saved))),
        })
    }

    fn restore(&self) {
        #[cfg(unix)]
        if let Some(saved_mode) = self.state.lock().unwrap().take() {
            let _ = std::process::Command::new("stty")
                .arg(&saved_mode)
                .stdin(std::process::Stdio::inherit())
                .stdout(std::process::Stdio::null())
                .stderr(std::process::Stdio::null())
                .status();
        }
        #[cfg(windows)]
        if let Some((handle_bits, original_mode)) = self.state.lock().unwrap().take() {
            #[link(name = "kernel32")]
            unsafe extern "system" {
                fn SetConsoleMode(handle: *mut core::ffi::c_void, mode: u32) -> i32;
            }
            // SAFETY: Restoring original console mode captured from the same stdin handle.
            unsafe {
                let _ = SetConsoleMode(handle_bits as *mut core::ffi::c_void, original_mode);
            }
        }
    }
}

impl Drop for SharedEchoGuard {
    fn drop(&mut self) {
        self.restore();
    }
}

#[cfg(unix)]
fn capture_and_disable_stty_echo() -> Option<String> {
    let output = std::process::Command::new("stty")
        .arg("-g")
        .stdin(std::process::Stdio::inherit())
        .stderr(std::process::Stdio::null())
        .output()
        .ok()?;
    if !output.status.success() {
        return None;
    }
    let saved_mode = String::from_utf8(output.stdout).ok()?.trim().to_string();
    if saved_mode.is_empty() {
        return None;
    }
    let status = std::process::Command::new("stty")
        .arg("-echo")
        .stdin(std::process::Stdio::inherit())
        .stdout(std::process::Stdio::null())
        .stderr(std::process::Stdio::null())
        .status()
        .ok()?;
    if !status.success() {
        return None;
    }
    Some(saved_mode)
}

#[cfg(windows)]
fn capture_and_disable_console_echo() -> Option<(usize, u32)> {
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetStdHandle(std_handle: u32) -> *mut core::ffi::c_void;
        fn GetConsoleMode(handle: *mut core::ffi::c_void, mode: *mut u32) -> i32;
        fn SetConsoleMode(handle: *mut core::ffi::c_void, mode: u32) -> i32;
    }
    const STD_INPUT_HANDLE: u32 = (-10i32) as u32;
    const ENABLE_ECHO_INPUT: u32 = 0x0004;
    // SAFETY: Querying and masking ENABLE_ECHO_INPUT on the process stdin console handle.
    unsafe {
        let handle = GetStdHandle(STD_INPUT_HANDLE);
        if handle.is_null() || handle as isize == -1 {
            return None;
        }
        let mut mode = 0u32;
        if GetConsoleMode(handle, &mut mode) == 0 {
            return None;
        }
        if SetConsoleMode(handle, mode & !ENABLE_ECHO_INPUT) == 0 {
            return None;
        }
        Some((handle as usize, mode))
    }
}

fn read_bounded_secret_line(mut input: impl Read, max_bytes: usize) -> Result<Zeroizing<String>> {
    let mut bytes = Vec::new();
    let mut byte = [0u8; 1];
    while bytes.len() <= max_bytes {
        match input.read(&mut byte) {
            Ok(0) => break,
            Ok(_) => {
                if byte[0] == b'\n' {
                    break;
                }
                bytes.push(byte[0]);
            }
            Err(error) => return Err(failure(format!("读取一次性授权码失败：{error}")).into()),
        }
    }
    if bytes.len() > max_bytes {
        return Err(failure("一次性授权码过长").into());
    }
    if bytes.last() == Some(&b'\r') {
        bytes.pop();
    }
    let text = String::from_utf8(bytes).map_err(|_| failure("一次性授权码包含无效字符"))?;
    let trimmed = Zeroizing::new(text.trim().to_string());
    if !is_base64url_secret_43(&trimmed) {
        return Err(failure("一次性授权码格式无效").into());
    }
    Ok(trimmed)
}

async fn read_manual_code_with_shutdown<F, R, RFn>(
    timeout: Duration,
    shutdown: F,
    restore: R,
    read_fn: RFn,
) -> Result<Zeroizing<String>>
where
    F: Future<Output = ()>,
    R: Fn(),
    RFn: FnOnce() -> Result<Zeroizing<String>> + Send + 'static,
{
    let mut task = tokio::task::spawn_blocking(read_fn);
    let sleep = tokio::time::sleep(timeout);
    tokio::pin!(sleep);
    tokio::pin!(shutdown);
    let result = tokio::select! {
        joined = &mut task => match joined {
            Ok(res) => res,
            Err(_) => Err(failure("读取授权码任务异常中断").into()),
        },
        _ = &mut sleep => {
            Err(failure("等待一次性授权码超时，请重新执行 cairn auth login").into())
        }
        _ = &mut shutdown => {
            Err(failure("已取消一次性授权码输入").into())
        }
    };
    restore();
    result
}

async fn read_manual_code(timeout: Duration) -> Result<Zeroizing<String>> {
    let is_tty = io::stdin().is_terminal();
    // Fail closed if TTY echo suppression fails before printing any hidden-input prompt.
    let guard = SharedEchoGuard::try_disable_echo(is_tty)?;
    if is_tty {
        eprint!("请粘贴浏览器显示的一次性授权码（输入隐藏）：");
        let _ = io::Write::flush(&mut io::stderr());
    }
    let task_guard = guard.clone();
    read_manual_code_with_shutdown(
        timeout,
        async {
            let _ = tokio::signal::ctrl_c().await;
        },
        || guard.restore(),
        move || {
            let result = read_bounded_secret_line(io::stdin().lock(), 256);
            task_guard.restore();
            if is_tty {
                eprintln!();
            }
            result
        },
    )
    .await
}

pub(crate) async fn await_loopback_callback_with_shutdown<F>(
    listener: TcpListener,
    bound_port: u16,
    expected_state: String,
    shutdown: F,
    total_timeout: Duration,
) -> Result<Zeroizing<String>>
where
    F: Future<Output = ()>,
{
    let expected_host = format!("127.0.0.1:{bound_port}");
    tokio::pin!(shutdown);
    let deadline = tokio::time::sleep(total_timeout);
    tokio::pin!(deadline);

    loop {
        tokio::select! {
            _ = &mut shutdown => {
                return Err(failure("已取消浏览器登录").into());
            }
            _ = &mut deadline => {
                return Err(failure("等待浏览器回调超时，请重试").into());
            }
            accepted = listener.accept() => {
                let (mut stream, _) = accepted.map_err(|_| failure("本机回环监听失败"))?;
                let parsed = tokio::time::timeout(
                    READ_TIMEOUT,
                    read_loopback_request(&mut stream),
                ).await;
                let Ok(Ok(raw)) = parsed else {
                    write_static_html(&mut stream, "400 Bad Request", "授权请求无效。").await;
                    continue;
                };
                match parse_callback_request(&raw, &expected_host, &expected_state) {
                    CallbackParse::IgnoreFavicon => {
                        write_static_html(&mut stream, "404 Not Found", "Not Found").await;
                    }
                    CallbackParse::Reject(msg) => {
                        write_static_html(&mut stream, "400 Bad Request", msg).await;
                    }
                    CallbackParse::Denied => {
                        write_static_html(&mut stream, "200 OK", "已取消授权，可以关闭此窗口。").await;
                        return Err(failure("已在浏览器中取消授权").into());
                    }
                    CallbackParse::Error => {
                        write_static_html(&mut stream, "400 Bad Request", "授权失败，可以关闭此窗口。").await;
                        return Err(failure("浏览器授权失败").into());
                    }
                    CallbackParse::Code(code) => {
                        write_static_html(&mut stream, "200 OK", "授权成功，可以关闭此窗口并返回终端。").await;
                        return Ok(code);
                    }
                }
            }
        }
    }
}

async fn read_loopback_request(stream: &mut tokio::net::TcpStream) -> Result<Vec<u8>> {
    let mut buf = Vec::with_capacity(1024);
    let mut chunk = [0u8; 1024];
    loop {
        let n = stream.read(&mut chunk).await?;
        if n == 0 {
            break;
        }
        if buf.len() + n > MAX_LOOPBACK_REQUEST_BYTES {
            return Err(failure("request too large").into());
        }
        buf.extend_from_slice(&chunk[..n]);
        if buf.windows(4).any(|w| w == b"\r\n\r\n") {
            break;
        }
    }
    Ok(buf)
}

enum CallbackParse {
    IgnoreFavicon,
    Reject(&'static str),
    Denied,
    Error,
    Code(Zeroizing<String>),
}

fn parse_callback_request(raw: &[u8], expected_host: &str, expected_state: &str) -> CallbackParse {
    let Ok(text) = std::str::from_utf8(raw) else {
        return CallbackParse::Reject("请求格式无效。");
    };
    let Some(header_block) = text.split("\r\n\r\n").next() else {
        return CallbackParse::Reject("请求头不完整。");
    };
    let mut lines = header_block.split("\r\n");
    let Some(request_line) = lines.next() else {
        return CallbackParse::Reject("请求为空。");
    };
    let mut parts = request_line.split_whitespace();
    let (Some(method), Some(target), Some(_version), None) =
        (parts.next(), parts.next(), parts.next(), parts.next())
    else {
        return CallbackParse::Reject("请求行无效。");
    };
    if method != "GET" {
        return CallbackParse::Reject("仅支持 GET 回调请求。");
    }
    if target == "/favicon.ico" {
        return CallbackParse::IgnoreFavicon;
    }

    let mut host_values = Vec::new();
    for line in lines {
        if let Some((name, value)) = line.split_once(':')
            && name.trim().eq_ignore_ascii_case("host")
        {
            host_values.push(value.trim());
        }
    }
    if host_values.len() != 1 || host_values[0] != expected_host {
        return CallbackParse::Reject("Host 头不匹配。");
    }

    if !target.starts_with('/') || target.contains('#') || target.contains('\\') {
        return CallbackParse::Reject("回调路径无效。");
    }
    let (path, query) = target.split_once('?').unwrap_or((target, ""));
    if path != CALLBACK_PATH {
        return CallbackParse::Reject("未知回调路径。");
    }

    let mut state: Option<String> = None;
    let mut code: Option<Zeroizing<String>> = None;
    let mut error: Option<String> = None;
    for (k, v) in url::form_urlencoded::parse(query.as_bytes()) {
        match k.as_ref() {
            "state" => {
                if state.is_some() {
                    return CallbackParse::Reject("重复的 state 参数。");
                }
                state = Some(v.into_owned());
            }
            "code" => {
                if code.is_some() {
                    return CallbackParse::Reject("重复的 code 参数。");
                }
                code = Some(Zeroizing::new(v.into_owned()));
            }
            "error" => {
                if error.is_some() {
                    return CallbackParse::Reject("重复的 error 参数。");
                }
                error = Some(v.into_owned());
            }
            _ => {
                return CallbackParse::Reject("包含未预期的查询参数。");
            }
        }
    }

    let Some(got_state) = state else {
        return CallbackParse::Reject("缺少 state 参数。");
    };
    if !ct_eq(got_state.as_bytes(), expected_state.as_bytes()) {
        return CallbackParse::Reject("state 校验失败。");
    }

    match (code, error) {
        (Some(c), None) if is_base64url_secret_43(&c) => CallbackParse::Code(c),
        (None, Some(err)) if err == "access_denied" => CallbackParse::Denied,
        (None, Some(_)) => CallbackParse::Error,
        _ => CallbackParse::Reject("授权回调参数无效。"),
    }
}

async fn write_static_html(stream: &mut tokio::net::TcpStream, status: &str, message: &str) {
    let body = format!(
        "<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>Cairn</title><main><h1>{message}</h1></main></html>"
    );
    let response = format!(
        "HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Security-Policy: {STATIC_CSP}\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
        body.len()
    );
    let _ = stream.write_all(response.as_bytes()).await;
    let _ = stream.flush().await;
}

#[derive(Debug, PartialEq, Eq)]
enum FinalizeOutcome {
    Saved,
    PartialSavedConfigFailed(String),
    KeyringFailedRevoked,
}

async fn finalize_external_login_outcome<S, C, R, RFut>(
    reply: TokenReply,
    instance_id: String,
    write_keyring: S,
    write_config: C,
    revoke_new_device: R,
) -> Result<FinalizeOutcome>
where
    S: FnOnce(&str) -> Result<()>,
    C: FnOnce() -> Result<()>,
    R: FnOnce(String) -> RFut,
    RFut: Future<Output = ()>,
{
    let access_token = reply.access_token.clone();
    let store_res = store_token_with(reply, instance_id, write_keyring);
    if let Err(err) = store_res {
        revoke_new_device(access_token).await;
        eprintln!("错误：系统凭据库无法保存凭据：{err}；已尝试撤销新授权设备。");
        return Ok(FinalizeOutcome::KeyringFailedRevoked);
    }
    match write_config() {
        Ok(()) => Ok(FinalizeOutcome::Saved),
        Err(err) => Ok(FinalizeOutcome::PartialSavedConfigFailed(err.to_string())),
    }
}

pub(crate) async fn login(
    client: &Client,
    server: &Url,
    provider_slug: Option<&str>,
    device_name: Option<&str>,
    no_browser: bool,
) -> Result<()> {
    let config_resp = client
        .get(endpoint(server, &["v1", "auth", "config"])?)
        .timeout(REFRESH_HTTP_TIMEOUT)
        .send()
        .await?;
    if !config_resp.status().is_success() {
        return Err(failure(format!(
            "无法读取服务端认证配置（HTTP {}）",
            config_resp.status()
        ))
        .into());
    }
    let config: AuthConfigReply = config_resp
        .json()
        .await
        .map_err(|_| failure("服务端认证配置无效"))?;
    if !crate::looks_like_uuid(&config.instance_id) {
        return Err(failure("服务端实例标识无效").into());
    }
    if !config.device_browser_login_enabled {
        return Err(failure(
            "当前服务端未启用浏览器第三方登录，请先在工作台配置提供商或使用 cairn auth pair",
        )
        .into());
    }

    let headless = detect_headless(no_browser);
    let (redirect_mode, listener_port) = if headless {
        ("manual_code", None)
    } else {
        let listener = TcpListener::bind("127.0.0.1:0")
            .await
            .map_err(|error| failure(format!("无法绑定本机回环监听端口：{error}")))?;
        let port = listener
            .local_addr()
            .map_err(|error| failure(format!("无法读取回环端口：{error}")))?
            .port();
        ("loopback", Some((listener, port)))
    };

    let (code_verifier, code_challenge) = generate_pkce()?;
    let client_state = generate_client_state()?;
    let effective_device_name = device_name
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .unwrap_or("Cairn CLI");

    let start_payload = StartDeviceLoginPayload {
        client_id: CLIENT_ID,
        device_name: effective_device_name,
        provider_slug: provider_slug.map(str::trim).filter(|s| !s.is_empty()),
        code_challenge: &code_challenge,
        client_state: &client_state,
        redirect_mode,
        loopback_port: listener_port.as_ref().map(|(_, port)| *port),
    };

    let start_resp = client
        .post(endpoint(server, &["v1", "auth", "device-login", "start"])?)
        .timeout(REFRESH_HTTP_TIMEOUT)
        .json(&start_payload)
        .send()
        .await?;
    if !start_resp.status().is_success() {
        return Err(failure(format!(
            "无法发起浏览器登录（HTTP {}）",
            start_resp.status()
        ))
        .into());
    }
    let started: StartDeviceLoginReply = start_resp
        .json()
        .await
        .map_err(|_| failure("发起登录响应无效"))?;
    let canonical_opt =
        (!config.canonical_origin.trim().is_empty()).then_some(config.canonical_origin.as_str());
    let authorize_url = validate_authorize_url(&started.authorize_url, server, canonical_opt)?;
    verify_canonical_origin_if_needed(&authorize_url, server, &config.instance_id, client).await?;

    eprintln!("请在浏览器中完成授权：\n  {authorize_url}");
    if !headless && let Err(err) = open_system_browser(&authorize_url) {
        eprintln!("提示：未能自动打开浏览器（{err}），请手动复制上方链接访问。");
    }

    let exchange_code = match listener_port {
        Some((listener, port)) => {
            await_loopback_callback_with_shutdown(
                listener,
                port,
                client_state,
                async {
                    let _ = tokio::signal::ctrl_c().await;
                },
                TOTAL_TIMEOUT,
            )
            .await?
        }
        None => read_manual_code(TOTAL_TIMEOUT).await?,
    };

    // Re-verify instance identity before exchanging the authorization code.
    verify_instance(client, server, &config.instance_id).await?;

    let store = build_token_store(server)?;
    let _lock = acquire_refresh_lock(&store, server, REFRESH_LOCK_TIMEOUT).await?;
    let config_path = default_config_path()?;

    let form = [
        ("client_id", CLIENT_ID),
        ("grant_type", EXTERNAL_BROWSER_GRANT_TYPE),
        ("code", exchange_code.as_str()),
        ("code_verifier", code_verifier.as_str()),
        ("scope", "cairn.read cairn.write offline_access"),
    ];
    let token_resp = client
        .post(endpoint(server, &["connect", "token"])?)
        .timeout(REFRESH_HTTP_TIMEOUT)
        .form(&form)
        .send()
        .await?;
    if !token_resp.status().is_success() {
        return Err(failure(format!("授权码兑换失败（HTTP {}）", token_resp.status())).into());
    }
    let reply: TokenReply = token_resp
        .json()
        .await
        .map_err(|_| failure("令牌响应无效"))?;

    let outcome = finalize_external_login_outcome(
        reply,
        config.instance_id,
        |value| store.set(value),
        || {
            if let Some(path) = config_path.as_deref() {
                save_default_server(path, server)?;
            }
            Ok(())
        },
        |access_token| {
            let client = client.clone();
            let server = server.clone();
            async move {
                if let Ok(url) = endpoint(&server, &["v1", "auth", "devices", "current"]) {
                    let _ = client
                        .delete(url)
                        .bearer_auth(access_token)
                        .timeout(REFRESH_HTTP_TIMEOUT)
                        .send()
                        .await;
                }
            }
        },
    )
    .await?;

    match outcome {
        FinalizeOutcome::Saved => {
            println!("登录成功，凭据已保存到系统凭据库。");
            Ok(())
        }
        FinalizeOutcome::PartialSavedConfigFailed(err) => {
            eprintln!(
                "部分成功：设备凭据已保存到系统凭据库并保持有效，但默认服务端配置写入失败（{err}）。后续命令请显式传入 --server {server} 或设置 CAIRN_URL。"
            );
            Ok(())
        }
        FinalizeOutcome::KeyringFailedRevoked => Err(failure("系统凭据库无法保存登录凭据").into()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    };
    use tokio::sync::watch;

    #[test]
    fn pkce_and_state_are_valid_base64url() {
        let (verifier, challenge) = generate_pkce().unwrap();
        let state = generate_client_state().unwrap();
        assert!(is_base64url_secret_43(&verifier));
        assert!(is_base64url_secret_43(&challenge));
        assert!(is_base64url_secret_43(&state));
        assert_ne!(verifier.as_str(), challenge.as_str());
    }

    #[test]
    fn authorize_url_validation_blocks_unsafe_targets() {
        let server = Url::parse("https://cairn.example.com/").unwrap();
        let h = "a".repeat(43);
        let ok = format!("https://cairn.example.com{DEVICE_AUTHORIZE_PATH}?h={h}");
        assert!(validate_authorize_url(&ok, &server, None).is_ok());

        let canonical_ok = format!("https://auth.cairn.example.com{DEVICE_AUTHORIZE_PATH}?h={h}");
        assert!(
            validate_authorize_url(
                &canonical_ok,
                &server,
                Some("https://auth.cairn.example.com/")
            )
            .is_ok()
        );

        // Cross-origin plain HTTP (both HTTPS->HTTP downgrade and unconsented HTTP) MUST be rejected.
        let downgrade = format!("http://cairn.example.com{DEVICE_AUTHORIZE_PATH}?h={h}");
        assert!(
            validate_authorize_url(&downgrade, &server, Some("http://cairn.example.com")).is_err()
        );
        let http_server = Url::parse("http://127.0.0.1:18760/").unwrap();
        let cross_http = format!("http://192.168.1.20:18760{DEVICE_AUTHORIZE_PATH}?h={h}");
        assert!(
            validate_authorize_url(&cross_http, &http_server, Some("http://192.168.1.20:18760"))
                .is_err()
        );

        let bad_cases = [
            format!("https://evil.example.com{DEVICE_AUTHORIZE_PATH}?h={h}"),
            format!("http://cairn.example.com{DEVICE_AUTHORIZE_PATH}?h={h}"),
            format!("https://user:pass@cairn.example.com{DEVICE_AUTHORIZE_PATH}?h={h}"),
            format!("https://cairn.example.com{DEVICE_AUTHORIZE_PATH}?h={h}#frag"),
            format!("https://cairn.example.com/other?h={h}"),
            format!("https://cairn.example.com{DEVICE_AUTHORIZE_PATH}?h=short"),
            format!("https://cairn.example.com{DEVICE_AUTHORIZE_PATH}?h={h}&extra=1"),
            format!("https://cairn.example.com{DEVICE_AUTHORIZE_PATH}?h={h}&h={h}"),
            "javascript:alert(1)".to_string(),
        ];
        for bad in bad_cases {
            assert!(
                validate_authorize_url(&bad, &server, None).is_err(),
                "expected rejection for {bad}"
            );
        }
    }

    #[test]
    fn headless_detection_matches_expected_environments() {
        assert!(detect_headless_from(
            true,
            Some(":0"),
            None,
            None,
            None,
            None,
            None,
            None,
            false,
            None
        ));
        assert!(!detect_headless_from(
            false,
            Some(":0"),
            None,
            Some("1 2 3 4"),
            None,
            None,
            None,
            None,
            true,
            Some("docker")
        ));
        assert!(!detect_headless_from(
            false,
            None,
            Some("wayland-0"),
            None,
            None,
            None,
            None,
            None,
            false,
            None
        ));
        assert!(detect_headless_from(
            false,
            None,
            None,
            Some("1 2 3 4"),
            None,
            None,
            None,
            None,
            false,
            None
        ));
        assert!(detect_headless_from(
            false,
            None,
            None,
            None,
            Some("/dev/pts/1"),
            None,
            None,
            None,
            false,
            None
        ));
        assert!(detect_headless_from(
            false,
            None,
            None,
            None,
            None,
            Some("Ubuntu"),
            None,
            None,
            false,
            None
        ));
        assert!(detect_headless_from(
            false,
            None,
            None,
            None,
            None,
            None,
            None,
            Some("Linux microsoft-standard-WSL2"),
            false,
            None
        ));
        assert!(detect_headless_from(
            false, None, None, None, None, None, None, None, true, None
        ));
        assert!(detect_headless_from(
            false,
            None,
            None,
            None,
            None,
            None,
            None,
            None,
            false,
            Some("podman")
        ));
        assert!(!detect_headless_from(
            false,
            None,
            None,
            None,
            None,
            None,
            None,
            Some("Linux x86_64"),
            false,
            None
        ));
    }

    #[tokio::test]
    async fn loopback_listener_hardening_and_shutdown() {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let state = "s".repeat(43);
        let code = "c".repeat(43);
        let (_tx, mut rx) = watch::channel(false);

        let task = tokio::spawn(await_loopback_callback_with_shutdown(
            listener,
            port,
            state.clone(),
            async move {
                let _ = rx.changed().await;
            },
            Duration::from_secs(5),
        ));

        async fn send_raw(port: u16, req: &str) -> String {
            let mut s = tokio::net::TcpStream::connect(("127.0.0.1", port))
                .await
                .unwrap();
            s.write_all(req.as_bytes()).await.unwrap();
            let mut out = String::new();
            s.read_to_string(&mut out).await.unwrap();
            out
        }

        // Wrong Host
        let r1 = send_raw(
            port,
            &format!(
                "GET /callback?code={code}&state={state} HTTP/1.1\r\nHost: evil.example\r\n\r\n"
            ),
        )
        .await;
        assert!(r1.starts_with("HTTP/1.1 400"));

        // Wrong state
        let r2 = send_raw(
            port,
            &format!(
                "GET /callback?code={code}&state=wrong HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"
            ),
        )
        .await;
        assert!(r2.starts_with("HTTP/1.1 400"));

        // Favicon ignored (404)
        let r3 = send_raw(
            port,
            &format!("GET /favicon.ico HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"),
        )
        .await;
        assert!(r3.starts_with("HTTP/1.1 404"));

        // Oversized (>8 KiB) rejected
        let big = "a".repeat(9000);
        let r4 = send_raw(
            port,
            &format!("GET /callback?code={code}&state={state} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nX-Big: {big}\r\n\r\n"),
        )
        .await;
        assert!(r4.starts_with("HTTP/1.1 400"));

        // Valid callback succeeds with strict no-script CSP
        let r5 = send_raw(
            port,
            &format!(
                "GET /callback?code={code}&state={state} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"
            ),
        )
        .await;
        assert!(r5.starts_with("HTTP/1.1 200 OK"));
        assert!(r5.contains(STATIC_CSP));
        assert!(!r5.contains("<script"));

        let got = task.await.unwrap().unwrap();
        assert_eq!(got.as_str(), code);
    }

    #[tokio::test]
    async fn loopback_cancel_and_access_denied_abort() {
        let listener1 = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port1 = listener1.local_addr().unwrap().port();
        let (tx, mut rx) = watch::channel(false);
        let t1 = tokio::spawn(await_loopback_callback_with_shutdown(
            listener1,
            port1,
            "s".repeat(43),
            async move {
                let _ = rx.changed().await;
            },
            Duration::from_secs(5),
        ));
        tx.send(true).unwrap();
        assert!(t1.await.unwrap().is_err());

        let listener2 = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port2 = listener2.local_addr().unwrap().port();
        let state = "s".repeat(43);
        let (_tx2, mut rx2) = watch::channel(false);
        let t2 = tokio::spawn(await_loopback_callback_with_shutdown(
            listener2,
            port2,
            state.clone(),
            async move {
                let _ = rx2.changed().await;
            },
            Duration::from_secs(5),
        ));
        let mut s = tokio::net::TcpStream::connect(("127.0.0.1", port2))
            .await
            .unwrap();
        s.write_all(
            format!("GET /callback?error=access_denied&state={state} HTTP/1.1\r\nHost: 127.0.0.1:{port2}\r\n\r\n")
                .as_bytes(),
        )
        .await
        .unwrap();
        let err = t2.await.unwrap().unwrap_err();
        assert!(err.to_string().contains("取消"));
    }

    #[tokio::test]
    async fn finalize_distinguishes_keyring_failure_and_config_failure() {
        let revoked = Arc::new(AtomicBool::new(false));
        let rv = Arc::clone(&revoked);
        let out1 = finalize_external_login_outcome(
            TokenReply {
                access_token: "acc-1".into(),
                refresh_token: "ref-1".into(),
                expires_in: 3600,
            },
            "11111111-1111-4111-8111-111111111111".into(),
            |_| Err(failure("keyring unavailable").into()),
            || Ok(()),
            |tok| async move {
                assert_eq!(tok, "acc-1");
                rv.store(true, Ordering::SeqCst);
            },
        )
        .await
        .unwrap();
        assert_eq!(out1, FinalizeOutcome::KeyringFailedRevoked);
        assert!(revoked.load(Ordering::SeqCst));

        let revoked2 = Arc::new(AtomicBool::new(false));
        let rv2 = Arc::clone(&revoked2);
        let out2 = finalize_external_login_outcome(
            TokenReply {
                access_token: "acc-2".into(),
                refresh_token: "ref-2".into(),
                expires_in: 3600,
            },
            "11111111-1111-4111-8111-111111111111".into(),
            |_| Ok(()),
            || Err(failure("read-only config dir").into()),
            |_| async move {
                rv2.store(true, Ordering::SeqCst);
            },
        )
        .await
        .unwrap();
        assert!(matches!(out2, FinalizeOutcome::PartialSavedConfigFailed(_)));
        assert!(!revoked2.load(Ordering::SeqCst));
    }

    #[test]
    fn manual_code_reader_bounds_and_validates() {
        let good = format!("{}\r\n", "a".repeat(43));
        let parsed = read_bounded_secret_line(good.as_bytes(), 256).unwrap();
        assert_eq!(parsed.as_str(), "a".repeat(43));
        assert!(read_bounded_secret_line(b"too-short\n".as_slice(), 256).is_err());
        assert!(read_bounded_secret_line("x".repeat(300).as_bytes(), 256).is_err());
    }

    #[tokio::test]
    async fn manual_code_restores_echo_on_timeout_and_cancel() {
        let restored_timeout = Arc::new(AtomicBool::new(false));
        let rt = Arc::clone(&restored_timeout);
        let (_tx, mut rx_wait) = watch::channel(false);
        let res_timeout = read_manual_code_with_shutdown(
            Duration::from_millis(40),
            async move {
                let _ = rx_wait.changed().await;
            },
            || rt.store(true, Ordering::SeqCst),
            || {
                std::thread::sleep(Duration::from_millis(200));
                Ok(Zeroizing::new("a".repeat(43)))
            },
        )
        .await;
        assert!(res_timeout.is_err());
        assert!(restored_timeout.load(Ordering::SeqCst));

        let restored_cancel = Arc::new(AtomicBool::new(false));
        let rc = Arc::clone(&restored_cancel);
        let (tx2, mut rx2) = watch::channel(false);
        tx2.send(true).unwrap();
        let res_cancel = read_manual_code_with_shutdown(
            Duration::from_secs(5),
            async move {
                if !*rx2.borrow() {
                    let _ = rx2.changed().await;
                }
            },
            || rc.store(true, Ordering::SeqCst),
            || {
                std::thread::sleep(Duration::from_millis(200));
                Ok(Zeroizing::new("a".repeat(43)))
            },
        )
        .await;
        assert!(res_cancel.is_err());
        assert!(restored_cancel.load(Ordering::SeqCst));
    }

    #[test]
    fn manual_code_fails_closed_when_tty_echo_suppression_unavailable() {
        #[cfg(unix)]
        {
            assert!(SharedEchoGuard::try_disable_echo_with(false, || None).is_ok());
            let guard =
                SharedEchoGuard::try_disable_echo_with(true, || Some("saved".into())).unwrap();
            assert_eq!(guard.state.lock().unwrap().take().as_deref(), Some("saved"));
            assert!(SharedEchoGuard::try_disable_echo_with(true, || None).is_err());
        }
        #[cfg(windows)]
        {
            assert!(SharedEchoGuard::try_disable_echo_with(false, || None).is_ok());
            let guard = SharedEchoGuard::try_disable_echo_with(true, || Some((1, 2))).unwrap();
            assert_eq!(guard.state.lock().unwrap().take(), Some((1, 2)));
            assert!(SharedEchoGuard::try_disable_echo_with(true, || None).is_err());
        }
    }

    #[tokio::test]
    async fn cross_origin_canonical_verification_checks_instance_id() {
        let expected = "11111111-1111-4111-8111-111111111111";
        let wrong = "22222222-2222-4222-8222-222222222222";
        let mismatch = Arc::new(AtomicBool::new(false));
        let mm = Arc::clone(&mismatch);
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let task = tokio::spawn(async move {
            loop {
                let Ok((mut s, _)) = listener.accept().await else {
                    break;
                };
                let mut buf = [0u8; 1024];
                let _ = s.read(&mut buf).await;
                let id = if mm.load(Ordering::SeqCst) {
                    wrong
                } else {
                    expected
                };
                let body = format!(r#"{{"instanceId":"{id}"}}"#);
                let resp = format!(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                    body.len()
                );
                let _ = s.write_all(resp.as_bytes()).await;
            }
        });
        let client = Client::new();
        let h = "a".repeat(43);
        let entry = Url::parse("https://entry.example.com/").unwrap();
        let same_auth = Url::parse(&format!(
            "https://entry.example.com{DEVICE_AUTHORIZE_PATH}?h={h}"
        ))
        .unwrap();
        assert!(
            verify_canonical_origin_if_needed(&same_auth, &entry, expected, &client)
                .await
                .is_ok()
        );

        let http_cross = Url::parse(&format!(
            "http://127.0.0.1:{port}{DEVICE_AUTHORIZE_PATH}?h={h}"
        ))
        .unwrap();
        assert!(
            verify_canonical_origin_if_needed(&http_cross, &entry, expected, &client)
                .await
                .is_err()
        );

        let mock_origin = Url::parse(&format!("http://127.0.0.1:{port}")).unwrap();
        let reply_ok: AuthConfigReply = client
            .get(mock_origin.join("/v1/auth/config").unwrap())
            .send()
            .await
            .unwrap()
            .json()
            .await
            .unwrap();
        assert!(
            reply_ok
                .instance_id
                .eq_ignore_ascii_case(&expected.to_uppercase())
        );
        mismatch.store(true, Ordering::SeqCst);
        let reply_bad: AuthConfigReply = client
            .get(mock_origin.join("/v1/auth/config").unwrap())
            .send()
            .await
            .unwrap()
            .json()
            .await
            .unwrap();
        assert!(!reply_bad.instance_id.eq_ignore_ascii_case(expected));
        task.abort();
    }
}
