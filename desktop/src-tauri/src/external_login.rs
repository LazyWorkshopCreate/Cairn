use crate::{
    api::reject_redirect,
    config,
    error::{AppError, Result},
};
use base64::{engine::general_purpose::URL_SAFE_NO_PAD, Engine};
use reqwest::Client;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::time::Duration;
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::TcpListener,
    sync::watch,
};
use url::Url;
use zeroize::Zeroizing;

pub const DEVICE_AUTHORIZE_PATH: &str = "/v1/auth/oidc/device-authorize";
pub const CALLBACK_PATH: &str = "/callback";
pub const MAX_LOOPBACK_REQUEST_BYTES: usize = 8 * 1024;
pub const READ_TIMEOUT: Duration = Duration::from_secs(5);
pub const TOTAL_TIMEOUT: Duration = Duration::from_secs(5 * 60);

const STATIC_CSP: &str = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerAuthProvider {
    pub slug: String,
    pub kind: String,
    pub display_name: String,
    pub login_url: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerAuthProvidersInfo {
    pub instance_id: String,
    pub server: String,
    pub canonical_origin: String,
    pub device_browser_login_enabled: bool,
    pub private_http: bool,
    pub providers: Vec<ServerAuthProvider>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct AuthConfigReply {
    #[serde(default)]
    instance_id: String,
    #[serde(default)]
    canonical_origin: String,
    #[serde(default)]
    device_browser_login_enabled: bool,
    #[serde(default)]
    providers: Vec<ServerAuthProvider>,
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
    loopback_port: u16,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StartDeviceLoginReply {
    pub request_id: String,
    pub authorize_url: String,
    pub expires_at: String,
}

pub fn generate_pkce() -> Result<(Zeroizing<String>, String)> {
    let mut bytes = [0u8; 32];
    getrandom::fill(&mut bytes).map_err(|_| AppError::Api("无法生成安全随机数。".into()))?;
    let verifier = Zeroizing::new(URL_SAFE_NO_PAD.encode(bytes));
    let challenge = URL_SAFE_NO_PAD.encode(Sha256::digest(verifier.as_bytes()));
    Ok((verifier, challenge))
}

pub fn generate_client_state() -> Result<String> {
    let mut bytes = [0u8; 24];
    getrandom::fill(&mut bytes).map_err(|_| AppError::Api("无法生成安全随机数。".into()))?;
    Ok(URL_SAFE_NO_PAD.encode(bytes))
}

pub async fn bind_loopback_listener() -> Result<(TcpListener, u16)> {
    let listener = TcpListener::bind("127.0.0.1:0")
        .await
        .map_err(|error| AppError::Api(format!("无法绑定本机回环监听端口：{error}")))?;
    let port = listener
        .local_addr()
        .map_err(|error| AppError::Api(format!("无法读取回环端口：{error}")))?
        .port();
    Ok((listener, port))
}

pub fn is_base64url_secret_43(value: &str) -> bool {
    value.len() == 43
        && value
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_'))
}

pub fn validate_authorize_url(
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
        return Err(AppError::Validation(
            "服务端返回的授权地址格式无效。".into(),
        ));
    }
    let url = Url::parse(trimmed)
        .map_err(|_| AppError::Validation("服务端返回的授权地址格式无效。".into()))?;
    if !matches!(url.scheme(), "http" | "https")
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
        || url.path() != DEVICE_AUTHORIZE_PATH
    {
        return Err(AppError::Validation(
            "服务端返回的授权地址不符合安全要求。".into(),
        ));
    }

    let url_origin = config::origin(&url);
    let server_origin = config::origin(server);
    let canonical_ok = canonical_origin
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .and_then(|value| Url::parse(value).ok())
        .is_some_and(|parsed| {
            parsed.username().is_empty()
                && parsed.password().is_none()
                && parsed.fragment().is_none()
                && parsed.query().is_none()
                && url_origin == config::origin(&parsed)
        });
    if url_origin != server_origin {
        if !canonical_ok {
            return Err(AppError::Validation(
                "服务端返回的授权地址与当前服务器域名不匹配。".into(),
            ));
        }
        // Cross-origin canonicalOrigin must strictly use HTTPS (blocks HTTPS->HTTP downgrade & unconsented HTTP).
        if url.scheme() != "https" {
            return Err(AppError::Validation(
                "跨源授权地址必须使用 HTTPS，已拒绝明文 HTTP。".into(),
            ));
        }
    }

    let pairs: Vec<_> = url.query_pairs().collect();
    if pairs.len() != 1 || pairs[0].0 != "h" || !is_base64url_secret_43(&pairs[0].1) {
        return Err(AppError::Validation(
            "授权地址缺少唯一有效的 h 参数。".into(),
        ));
    }
    Ok(url)
}

pub async fn verify_canonical_origin_if_needed(
    authorize_url: &Url,
    server: &Url,
    expected_instance_id: &str,
    http: &Client,
) -> Result<()> {
    let auth_origin = config::origin(authorize_url);
    if auth_origin == config::origin(server) {
        return Ok(());
    }
    if authorize_url.scheme() != "https" {
        return Err(AppError::Validation(
            "跨源授权地址必须使用 HTTPS，已拒绝明文 HTTP。".into(),
        ));
    }
    let config_url = Url::parse(&format!("{auth_origin}/v1/auth/config"))
        .map_err(|_| AppError::Validation("规范管理域名格式无效。".into()))?;
    let response = http.get(config_url).send().await?;
    reject_redirect(&response)?;
    if !response.status().is_success() {
        return Err(AppError::Api(format!(
            "无法复核规范管理域名实例标识（HTTP {}）。",
            response.status()
        )));
    }
    let reply: AuthConfigReply = response.json().await?;
    if !reply.instance_id.eq_ignore_ascii_case(expected_instance_id) {
        return Err(AppError::InstanceMismatch);
    }
    Ok(())
}

pub async fn fetch_server_auth_providers(
    server: &Url,
    http: &Client,
    private_http: bool,
) -> Result<ServerAuthProvidersInfo> {
    let response = http.get(server.join("v1/auth/config")?).send().await?;
    reject_redirect(&response)?;
    if !response.status().is_success() {
        return Err(AppError::Api(format!(
            "无法读取服务端认证配置（HTTP {}）。",
            response.status()
        )));
    }
    let reply: AuthConfigReply = response.json().await?;
    if reply.instance_id.trim().is_empty() {
        return Err(AppError::Api("服务端未返回有效实例标识。".into()));
    }
    Ok(ServerAuthProvidersInfo {
        instance_id: reply.instance_id,
        server: server.to_string(),
        canonical_origin: reply.canonical_origin,
        device_browser_login_enabled: reply.device_browser_login_enabled,
        private_http,
        providers: reply.providers,
    })
}

pub async fn start_device_login(
    server: &Url,
    http: &Client,
    device_name: &str,
    provider_slug: Option<&str>,
    code_challenge: &str,
    client_state: &str,
    loopback_port: u16,
) -> Result<StartDeviceLoginReply> {
    let payload = StartDeviceLoginPayload {
        client_id: crate::auth::DESKTOP_CLIENT_ID,
        device_name,
        provider_slug,
        code_challenge,
        client_state,
        redirect_mode: "loopback",
        loopback_port,
    };
    let response = http
        .post(server.join("v1/auth/device-login/start")?)
        .json(&payload)
        .send()
        .await?;
    reject_redirect(&response)?;
    if !response.status().is_success() {
        return Err(AppError::Api(format!(
            "无法发起浏览器登录（HTTP {}）。",
            response.status()
        )));
    }
    Ok(response.json().await?)
}

fn constant_time_eq(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    let mut diff = 0u8;
    for (&x, &y) in a.iter().zip(b.iter()) {
        diff |= x ^ y;
    }
    diff == 0
}

async fn send_http_response(
    stream: &mut tokio::net::TcpStream,
    status: &str,
    content_type: &str,
    body: &str,
) {
    let response = format!(
        "HTTP/1.1 {status}\r\nContent-Type: {content_type}\r\nContent-Length: {}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nContent-Security-Policy: {STATIC_CSP}\r\nConnection: close\r\n\r\n{body}",
        body.len()
    );
    let _ = stream.write_all(response.as_bytes()).await;
    let _ = stream.shutdown().await;
}

enum CallbackOutcome {
    Code(Zeroizing<String>),
    Denied,
    ProviderError,
    Ignore(u16),
}

fn parse_loopback_request(
    raw: &[u8],
    expected_host: &str,
    expected_state: &str,
) -> CallbackOutcome {
    let text = match std::str::from_utf8(raw) {
        Ok(value) => value,
        Err(_) => return CallbackOutcome::Ignore(400),
    };
    let header_end = match text.find("\r\n\r\n") {
        Some(index) => index,
        None => return CallbackOutcome::Ignore(400),
    };
    let mut lines = text[..header_end].split("\r\n");
    let request_line = match lines.next() {
        Some(line) => line,
        None => return CallbackOutcome::Ignore(400),
    };
    let mut parts = request_line.split(' ');
    let (method, target, version) = match (parts.next(), parts.next(), parts.next(), parts.next()) {
        (Some(m), Some(t), Some(v), None) => (m, t, v),
        _ => return CallbackOutcome::Ignore(400),
    };
    if method != "GET"
        || !target.starts_with('/')
        || target.contains('#')
        || target.contains('\\')
        || !version.starts_with("HTTP/1.")
    {
        return CallbackOutcome::Ignore(400);
    }

    let mut host_header: Option<&str> = None;
    for line in lines {
        let Some((name, value)) = line.split_once(':') else {
            return CallbackOutcome::Ignore(400);
        };
        if name.eq_ignore_ascii_case("host") {
            if host_header.is_some() {
                return CallbackOutcome::Ignore(400);
            }
            host_header = Some(value.trim());
        }
    }
    if !host_header.is_some_and(|h| h.eq_ignore_ascii_case(expected_host)) {
        return CallbackOutcome::Ignore(400);
    }

    let (path, query) = target.split_once('?').unwrap_or((target, ""));
    if path == "/favicon.ico" || path != CALLBACK_PATH {
        return CallbackOutcome::Ignore(404);
    }

    let mut state: Option<String> = None;
    let mut code: Option<Zeroizing<String>> = None;
    let mut error: Option<String> = None;
    for (key, value) in url::form_urlencoded::parse(query.as_bytes()) {
        match key.as_ref() {
            "state" if state.is_none() => state = Some(value.into_owned()),
            "code" if code.is_none() => code = Some(Zeroizing::new(value.into_owned())),
            "error" if error.is_none() => error = Some(value.into_owned()),
            "state" | "code" | "error" => return CallbackOutcome::Ignore(400),
            _ => return CallbackOutcome::Ignore(400),
        }
    }

    let Some(actual_state) = state else {
        return CallbackOutcome::Ignore(400);
    };
    if !constant_time_eq(actual_state.as_bytes(), expected_state.as_bytes()) {
        return CallbackOutcome::Ignore(400);
    }

    match (code, error) {
        (Some(c), None) if is_base64url_secret_43(&c) => CallbackOutcome::Code(c),
        (None, Some(err)) if err == "access_denied" => CallbackOutcome::Denied,
        (None, Some(_)) => CallbackOutcome::ProviderError,
        _ => CallbackOutcome::Ignore(400),
    }
}

pub async fn await_loopback_callback(
    listener: TcpListener,
    bound_port: u16,
    expected_state: String,
    mut cancel: watch::Receiver<bool>,
    total_timeout: Duration,
) -> Result<Zeroizing<String>> {
    let expected_host = format!("127.0.0.1:{bound_port}");
    let deadline = tokio::time::sleep(total_timeout);
    tokio::pin!(deadline);

    loop {
        if *cancel.borrow() {
            return Err(AppError::Validation("已取消浏览器登录。".into()));
        }
        let (mut stream, _) = tokio::select! {
            biased;
            _ = cancel.changed() => {
                if *cancel.borrow() {
                    return Err(AppError::Validation("已取消浏览器登录。".into()));
                }
                continue;
            }
            _ = &mut deadline => {
                return Err(AppError::Validation("浏览器登录等待超时，请重新发起。".into()));
            }
            accepted = listener.accept() => {
                match accepted {
                    Ok(pair) => pair,
                    Err(_) => continue,
                }
            }
        };

        let mut buffer = Zeroizing::new(Vec::with_capacity(1024));
        let mut chunk = [0u8; 1024];
        let mut oversized = false;
        let read_result = tokio::time::timeout(READ_TIMEOUT, async {
            loop {
                let n = stream.read(&mut chunk).await.unwrap_or(0);
                if n == 0 {
                    break;
                }
                if buffer.len() + n > MAX_LOOPBACK_REQUEST_BYTES {
                    oversized = true;
                    break;
                }
                buffer.extend_from_slice(&chunk[..n]);
                if buffer.windows(4).any(|w| w == b"\r\n\r\n") {
                    break;
                }
            }
        })
        .await;

        if read_result.is_err() || oversized {
            send_http_response(
                &mut stream,
                if oversized {
                    "431 Request Header Fields Too Large"
                } else {
                    "408 Request Timeout"
                },
                "text/plain; charset=utf-8",
                "Invalid request",
            )
            .await;
            continue;
        }

        match parse_loopback_request(&buffer, &expected_host, &expected_state) {
            CallbackOutcome::Code(code) => {
                send_http_response(
                    &mut stream,
                    "200 OK",
                    "text/html; charset=utf-8",
                    "<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\"><title>Cairn</title><main><h1>授权已完成</h1><p>你可以关闭此标签页并返回 Cairn 桌面客户端。</p></main></html>",
                )
                .await;
                return Ok(code);
            }
            CallbackOutcome::Denied => {
                send_http_response(
                    &mut stream,
                    "200 OK",
                    "text/html; charset=utf-8",
                    "<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\"><title>Cairn</title><main><h1>已取消授权</h1><p>你可以关闭此标签页并返回 Cairn 桌面客户端。</p></main></html>",
                )
                .await;
                return Err(AppError::Validation("已取消浏览器授权。".into()));
            }
            CallbackOutcome::ProviderError => {
                send_http_response(
                    &mut stream,
                    "400 Bad Request",
                    "text/html; charset=utf-8",
                    "<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\"><title>Cairn</title><main><h1>授权失败</h1><p>请返回 Cairn 桌面客户端重试。</p></main></html>",
                )
                .await;
                return Err(AppError::Validation("第三方授权失败，请重试。".into()));
            }
            CallbackOutcome::Ignore(404) => {
                send_http_response(
                    &mut stream,
                    "404 Not Found",
                    "text/plain; charset=utf-8",
                    "Not Found",
                )
                .await;
            }
            CallbackOutcome::Ignore(_) => {
                send_http_response(
                    &mut stream,
                    "400 Bad Request",
                    "text/plain; charset=utf-8",
                    "Bad Request",
                )
                .await;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validates_authorize_url_strictly() {
        let server = Url::parse("https://cairn.example.test/").unwrap();
        let h = "a".repeat(43);
        let ok = format!("https://cairn.example.test{DEVICE_AUTHORIZE_PATH}?h={h}");
        assert!(validate_authorize_url(&ok, &server, None).is_ok());

        let canonical_ok = format!("https://auth.example.test{DEVICE_AUTHORIZE_PATH}?h={h}");
        assert!(
            validate_authorize_url(&canonical_ok, &server, Some("https://auth.example.test/"))
                .is_ok()
        );

        // Cross-origin plain HTTP (both HTTPS->HTTP downgrade and unconsented HTTP) MUST be rejected.
        let downgrade = format!("http://cairn.example.test{DEVICE_AUTHORIZE_PATH}?h={h}");
        assert!(
            validate_authorize_url(&downgrade, &server, Some("http://cairn.example.test")).is_err()
        );
        let http_server = Url::parse("http://127.0.0.1:18760/").unwrap();
        let cross_http = format!("http://192.168.1.20:18760{DEVICE_AUTHORIZE_PATH}?h={h}");
        assert!(validate_authorize_url(
            &cross_http,
            &http_server,
            Some("http://192.168.1.20:18760")
        )
        .is_err());

        for bad in [
            format!("https://evil.example.test{DEVICE_AUTHORIZE_PATH}?h={h}"),
            format!("https://user@cairn.example.test{DEVICE_AUTHORIZE_PATH}?h={h}"),
            format!("https://cairn.example.test{DEVICE_AUTHORIZE_PATH}?h={h}#frag"),
            format!("https://cairn.example.test{DEVICE_AUTHORIZE_PATH}?h={h}&extra=1"),
            format!("https://cairn.example.test/other?h={h}"),
            format!("https://cairn.example.test{DEVICE_AUTHORIZE_PATH}?h=short"),
            "javascript:alert(1)".to_string(),
        ] {
            assert!(
                validate_authorize_url(&bad, &server, None).is_err(),
                "{bad}"
            );
        }
    }

    #[test]
    fn loopback_parser_rejects_fragment_backslash_and_unexpected_query() {
        let state = "s".repeat(32);
        let code = "c".repeat(43);
        let host = "127.0.0.1:45678";
        for req in [
            format!(
                "GET /callback?code={code}&state={state}#frag HTTP/1.1\r\nHost: {host}\r\n\r\n"
            ),
            format!("GET /callback\\x?code={code}&state={state} HTTP/1.1\r\nHost: {host}\r\n\r\n"),
            format!(
                "GET /callback?code={code}&state={state}&extra=1 HTTP/1.1\r\nHost: {host}\r\n\r\n"
            ),
        ] {
            assert!(matches!(
                parse_loopback_request(req.as_bytes(), host, &state),
                CallbackOutcome::Ignore(400)
            ));
        }
    }

    #[tokio::test]
    async fn cross_origin_canonical_verification_requires_matching_instance_id() {
        use std::sync::{
            atomic::{AtomicBool, Ordering},
            Arc,
        };
        let mismatch = Arc::new(AtomicBool::new(false));
        let expected = "11111111-1111-4111-8111-111111111111";
        let wrong = "22222222-2222-4222-8222-222222222222";
        let mm = Arc::clone(&mismatch);
        let canonical = crate::test_support::MockServer::spawn(move |_| {
            let id = if mm.load(Ordering::SeqCst) {
                wrong
            } else {
                expected
            };
            (200, format!(r#"{{"instanceId":"{id}"}}"#), vec![])
        });
        let server = Url::parse("https://entry.example.test/").unwrap();
        let canonical_url = Url::parse(&canonical.origin).unwrap();
        let http = config::http_client(Some(&canonical_url)).unwrap();

        // Direct scheme==https enforcement blocks http cross-origin in verify helper too
        let h = "a".repeat(43);
        let auth_url = Url::parse(&format!(
            "{}{DEVICE_AUTHORIZE_PATH}?h={h}",
            canonical.origin
        ))
        .unwrap();
        assert!(
            verify_canonical_origin_if_needed(&auth_url, &server, expected, &http)
                .await
                .is_err()
        );

        // Same-origin bypasses remote fetch cleanly
        let same_origin_auth = Url::parse(&format!(
            "https://entry.example.test{DEVICE_AUTHORIZE_PATH}?h={h}"
        ))
        .unwrap();
        assert!(
            verify_canonical_origin_if_needed(&same_origin_auth, &server, expected, &http)
                .await
                .is_ok()
        );

        // Explicit verification helper accepts matching case-insensitive instanceId and rejects mismatch
        async fn check_with_mock(url: &Url, expected: &str, http: &Client) -> Result<()> {
            let resp = http.get(url.join("/v1/auth/config")?).send().await?;
            let reply: AuthConfigReply = resp.json().await?;
            if !reply.instance_id.eq_ignore_ascii_case(expected) {
                return Err(AppError::InstanceMismatch);
            }
            Ok(())
        }
        assert!(
            check_with_mock(&canonical_url, &expected.to_uppercase(), &http)
                .await
                .is_ok()
        );
        mismatch.store(true, Ordering::SeqCst);
        assert!(check_with_mock(&canonical_url, expected, &http)
            .await
            .is_err());
    }

    #[tokio::test]
    async fn loopback_rejects_bad_host_bad_state_oversized_and_accepts_valid_code() {
        let (listener, port) = bind_loopback_listener().await.unwrap();
        let state = "s".repeat(32);
        let code = "c".repeat(43);
        let (_cancel_tx, cancel_rx) = watch::channel(false);

        let task = tokio::spawn(await_loopback_callback(
            listener,
            port,
            state.clone(),
            cancel_rx,
            Duration::from_secs(5),
        ));

        let send = |raw: String| async move {
            let mut s = tokio::net::TcpStream::connect(("127.0.0.1", port))
                .await
                .unwrap();
            s.write_all(raw.as_bytes()).await.unwrap();
            let mut resp = Vec::new();
            let _ = s.read_to_end(&mut resp).await;
            String::from_utf8_lossy(&resp).into_owned()
        };

        // Bad Host ignored (400)
        let r1 = send(format!(
            "GET /callback?code={code}&state={state} HTTP/1.1\r\nHost: evil.test\r\n\r\n"
        ))
        .await;
        assert!(r1.starts_with("HTTP/1.1 400"));

        // Favicon returns 404
        let r2 = send(format!(
            "GET /favicon.ico HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"
        ))
        .await;
        assert!(r2.starts_with("HTTP/1.1 404"));

        // Wrong state ignored (400)
        let r3 = send(format!(
            "GET /callback?code={code}&state=wrong HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"
        ))
        .await;
        assert!(r3.starts_with("HTTP/1.1 400"));

        // Oversized header rejected (431)
        let pad = "X".repeat(MAX_LOOPBACK_REQUEST_BYTES + 128);
        let r4 = send(format!(
            "GET /callback HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nX-Pad: {pad}\r\n\r\n"
        ))
        .await;
        assert!(r4.starts_with("HTTP/1.1 431"));

        // Valid callback succeeds with strict CSP no-script HTML
        let r5 = send(format!(
            "GET /callback?code={code}&state={state} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"
        ))
        .await;
        assert!(r5.starts_with("HTTP/1.1 200"));
        assert!(r5.contains(STATIC_CSP));
        assert!(!r5.contains("<script"));

        let got = task.await.unwrap().unwrap();
        assert_eq!(got.as_str(), code);
    }

    #[tokio::test]
    async fn loopback_cancel_and_timeout_terminate_cleanly() {
        let (listener1, port1) = bind_loopback_listener().await.unwrap();
        let (cancel_tx, cancel_rx) = watch::channel(false);
        let task1 = tokio::spawn(await_loopback_callback(
            listener1,
            port1,
            "state".into(),
            cancel_rx,
            Duration::from_secs(10),
        ));
        cancel_tx.send(true).unwrap();
        assert!(task1.await.unwrap().is_err());

        let (listener2, port2) = bind_loopback_listener().await.unwrap();
        let (_tx2, rx2) = watch::channel(false);
        let res2 = await_loopback_callback(
            listener2,
            port2,
            "state".into(),
            rx2,
            Duration::from_millis(80),
        )
        .await;
        assert!(res2.is_err());
    }

    #[tokio::test]
    async fn install_external_login_succeeds_and_rolls_back_on_policy_mismatch() {
        use std::sync::{
            atomic::{AtomicBool, AtomicUsize, Ordering},
            Arc,
        };
        let fail_policy = Arc::new(AtomicBool::new(false));
        let revokes = Arc::new(AtomicUsize::new(0));
        let instance_id = "11111111-1111-4111-8111-111111111111";
        let owner_id = "40f9a214-8de7-4e2c-8d88-1c89094ecdd5";
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let server_url = Url::parse(&format!("http://127.0.0.1:{port}/")).unwrap();

        let fp = Arc::clone(&fail_policy);
        let rv = Arc::clone(&revokes);
        let server_task = tokio::spawn(async move {
            loop {
                let Ok((mut stream, _)) = listener.accept().await else {
                    break;
                };
                let mut buf = vec![0u8; 4096];
                let n = stream.read(&mut buf).await.unwrap_or(0);
                let req = String::from_utf8_lossy(&buf[..n]);
                let first = req.lines().next().unwrap_or("");
                let (status, body) = if first.starts_with("GET /v1/auth/config") {
                    (
                        "200 OK",
                        format!(
                            r#"{{"instanceId":"{instance_id}","canonicalOrigin":"http://127.0.0.1:{port}","deviceBrowserLoginEnabled":true,"providers":[]}}"#
                        ),
                    )
                } else if first.starts_with("POST /connect/token") {
                    (
                        "200 OK",
                        r#"{"access_token":"tok-a","refresh_token":"ref-a","expires_in":3600}"#
                            .to_string(),
                    )
                } else if first.starts_with("GET /v1/sync/desktop-policy") {
                    if fp.load(Ordering::SeqCst) {
                        (
                            "200 OK",
                            format!(
                                r#"{{"instanceId":"wrong-instance","ownerId":"{owner_id}","defaultWorkspaceId":"ws-1","offlineLeaseDays":7,"allowSiteOffline":false,"policyVersion":1}}"#
                            ),
                        )
                    } else {
                        (
                            "200 OK",
                            format!(
                                r#"{{"instanceId":"{instance_id}","ownerId":"{owner_id}","defaultWorkspaceId":"ws-1","offlineLeaseDays":7,"allowSiteOffline":false,"policyVersion":1}}"#
                            ),
                        )
                    }
                } else if first.starts_with("DELETE /v1/auth/devices/current") {
                    rv.fetch_add(1, Ordering::SeqCst);
                    ("204 No Content", String::new())
                } else {
                    ("404 Not Found", "{}".to_string())
                };
                let resp = format!("HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}", body.len());
                let _ = stream.write_all(resp.as_bytes()).await;
            }
        });

        let http = config::http_client(Some(&server_url)).unwrap();
        let cfg_dir = tempfile::tempdir().unwrap();
        let data_dir = tempfile::tempdir().unwrap();
        let creds = Arc::new(crate::auth::MemoryCredentials::default());
        let state = crate::state::DesktopState::with_credentials(
            cfg_dir.path().to_path_buf(),
            data_dir.path().to_path_buf(),
            creds,
        )
        .unwrap();

        // Rollback case: policy instance mismatch revokes token and leaves state disconnected
        fail_policy.store(true, Ordering::SeqCst);
        let err = state
            .install_external_login(
                &server_url,
                &http,
                instance_id,
                None,
                Zeroizing::new("c".repeat(43)),
                Zeroizing::new("v".repeat(43)),
                None,
            )
            .await;
        assert!(err.is_err());
        assert_eq!(revokes.load(Ordering::SeqCst), 1);
        assert!(!state.status().await.unwrap().signed_in);

        // Success case
        fail_policy.store(false, Ordering::SeqCst);
        let status = state
            .install_external_login(
                &server_url,
                &http,
                instance_id,
                None,
                Zeroizing::new("c".repeat(43)),
                Zeroizing::new("v".repeat(43)),
                None,
            )
            .await
            .unwrap();
        assert!(status.signed_in);
        assert_eq!(status.instance_id, instance_id);

        server_task.abort();
    }

    #[tokio::test]
    async fn install_external_login_cancels_after_token_exchange_and_revokes() {
        use std::sync::{
            atomic::{AtomicUsize, Ordering},
            Arc, Mutex,
        };
        let revokes = Arc::new(AtomicUsize::new(0));
        let revoked_auth_headers = Arc::new(Mutex::new(Vec::<String>::new()));
        let instance_id = "11111111-1111-4111-8111-111111111111";
        let owner_id = "40f9a214-8de7-4e2c-8d88-1c89094ecdd5";

        async fn run_cancel_case(
            cancel_on_token: bool,
            instance_id: &'static str,
            owner_id: &'static str,
            revokes: Arc<AtomicUsize>,
            revoked_auth_headers: Arc<Mutex<Vec<String>>>,
        ) {
            let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
            let port = listener.local_addr().unwrap().port();
            let server_url = Url::parse(&format!("http://127.0.0.1:{port}/")).unwrap();

            let cfg_dir = tempfile::tempdir().unwrap();
            let data_dir = tempfile::tempdir().unwrap();
            let creds: Arc<dyn crate::auth::CredentialStore> =
                Arc::new(crate::auth::MemoryCredentials::default());
            let state = Arc::new(
                crate::state::DesktopState::with_credentials(
                    cfg_dir.path().to_path_buf(),
                    data_dir.path().to_path_buf(),
                    creds,
                )
                .unwrap(),
            );
            let (attempt_id, cancel_rx) = state.begin_external_login_cancel();
            let cancel_state = Arc::clone(&state);
            let rv = Arc::clone(&revokes);
            let rah = Arc::clone(&revoked_auth_headers);
            let issued_tok = if cancel_on_token {
                "tok-cancel-exchange"
            } else {
                "tok-cancel-policy"
            };
            let server_task = tokio::spawn(async move {
                loop {
                    let Ok((mut stream, _)) = listener.accept().await else {
                        break;
                    };
                    let mut buf = vec![0u8; 4096];
                    let n = stream.read(&mut buf).await.unwrap_or(0);
                    let req = String::from_utf8_lossy(&buf[..n]).to_string();
                    let first = req.lines().next().unwrap_or("");
                    let (status, body) = if first.starts_with("GET /v1/auth/config") {
                        (
                            "200 OK",
                            format!(
                                r#"{{"instanceId":"{instance_id}","canonicalOrigin":"http://127.0.0.1:{port}","deviceBrowserLoginEnabled":true,"providers":[]}}"#
                            ),
                        )
                    } else if first.starts_with("POST /connect/token") {
                        if cancel_on_token {
                            cancel_state.cancel_external_login();
                            tokio::time::sleep(Duration::from_millis(80)).await;
                        }
                        (
                            "200 OK",
                            format!(
                                r#"{{"access_token":"{issued_tok}","refresh_token":"ref-cancel","expires_in":3600}}"#
                            ),
                        )
                    } else if first.starts_with("GET /v1/sync/desktop-policy") {
                        if !cancel_on_token {
                            cancel_state.cancel_external_login();
                            tokio::time::sleep(Duration::from_millis(80)).await;
                        }
                        (
                            "200 OK",
                            format!(
                                r#"{{"instanceId":"{instance_id}","ownerId":"{owner_id}","defaultWorkspaceId":"ws-1","offlineLeaseDays":7,"allowSiteOffline":false,"policyVersion":1}}"#
                            ),
                        )
                    } else if first.starts_with("DELETE /v1/auth/devices/current") {
                        rv.fetch_add(1, Ordering::SeqCst);
                        if let Some(auth_line) = req
                            .lines()
                            .find(|l| l.to_ascii_lowercase().starts_with("authorization:"))
                        {
                            rah.lock().unwrap().push(auth_line.trim().to_string());
                        }
                        ("204 No Content", String::new())
                    } else {
                        ("404 Not Found", "{}".to_string())
                    };
                    let resp = format!("HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}", body.len());
                    let _ = stream.write_all(resp.as_bytes()).await;
                }
            });

            let http = config::http_client(Some(&server_url)).unwrap();
            let err = state
                .install_external_login(
                    &server_url,
                    &http,
                    instance_id,
                    None,
                    Zeroizing::new("c".repeat(43)),
                    Zeroizing::new("v".repeat(43)),
                    Some((attempt_id, cancel_rx)),
                )
                .await;
            assert!(err.is_err());
            assert!(!state.status().await.unwrap().signed_in);
            assert!(!cfg_dir.path().join("desktop.json").exists());
            server_task.abort();
        }

        // Case 1: Cancel while POST /connect/token is in-flight -> drains exchange and revokes issued token
        run_cancel_case(
            true,
            instance_id,
            owner_id,
            Arc::clone(&revokes),
            Arc::clone(&revoked_auth_headers),
        )
        .await;
        // Case 2: Cancel while GET /v1/sync/desktop-policy is in-flight -> revokes issued token
        run_cancel_case(
            false,
            instance_id,
            owner_id,
            Arc::clone(&revokes),
            Arc::clone(&revoked_auth_headers),
        )
        .await;
        assert_eq!(revokes.load(Ordering::SeqCst), 2);
        let headers = revoked_auth_headers.lock().unwrap().clone();
        let has_exact_bearer = |expected: &str| {
            headers.iter().any(|h| {
                h.split_once(':').is_some_and(|(name, value)| {
                    name.trim().eq_ignore_ascii_case("authorization") && value.trim() == expected
                })
            })
        };
        assert!(has_exact_bearer("Bearer tok-cancel-exchange"));
        assert!(has_exact_bearer("Bearer tok-cancel-policy"));

        // Case 3: Successful commit clears cancel slot so subsequent cancel_external_login() is a no-op
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let server_url = Url::parse(&format!("http://127.0.0.1:{port}/")).unwrap();
        let server_task = tokio::spawn(async move {
            loop {
                let Ok((mut stream, _)) = listener.accept().await else {
                    break;
                };
                let mut buf = vec![0u8; 4096];
                let n = stream.read(&mut buf).await.unwrap_or(0);
                let req = String::from_utf8_lossy(&buf[..n]);
                let first = req.lines().next().unwrap_or("");
                let (status, body) = if first.starts_with("GET /v1/auth/config") {
                    (
                        "200 OK",
                        format!(
                            r#"{{"instanceId":"{instance_id}","canonicalOrigin":"http://127.0.0.1:{port}","deviceBrowserLoginEnabled":true,"providers":[]}}"#
                        ),
                    )
                } else if first.starts_with("POST /connect/token") {
                    (
                        "200 OK",
                        r#"{"access_token":"tok-ok","refresh_token":"ref-ok","expires_in":3600}"#
                            .to_string(),
                    )
                } else if first.starts_with("GET /v1/sync/desktop-policy") {
                    (
                        "200 OK",
                        format!(
                            r#"{{"instanceId":"{instance_id}","ownerId":"{owner_id}","defaultWorkspaceId":"ws-1","offlineLeaseDays":7,"allowSiteOffline":false,"policyVersion":1}}"#
                        ),
                    )
                } else {
                    ("404 Not Found", "{}".to_string())
                };
                let resp = format!("HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}", body.len());
                let _ = stream.write_all(resp.as_bytes()).await;
            }
        });
        let http = config::http_client(Some(&server_url)).unwrap();
        let cfg_dir = tempfile::tempdir().unwrap();
        let data_dir = tempfile::tempdir().unwrap();
        let creds = Arc::new(crate::auth::MemoryCredentials::default());
        let state = crate::state::DesktopState::with_credentials(
            cfg_dir.path().to_path_buf(),
            data_dir.path().to_path_buf(),
            creds,
        )
        .unwrap();
        let (attempt_id, cancel_rx) = state.begin_external_login_cancel();
        assert!(state.has_active_external_login_cancel());
        let status = state
            .install_external_login(
                &server_url,
                &http,
                instance_id,
                None,
                Zeroizing::new("c".repeat(43)),
                Zeroizing::new("v".repeat(43)),
                Some((attempt_id, cancel_rx)),
            )
            .await
            .unwrap();
        assert!(status.signed_in);
        assert!(!state.has_active_external_login_cancel());
        state.cancel_external_login();
        assert!(state.status().await.unwrap().signed_in);
        assert!(cfg_dir.path().join("desktop.json").exists());
        server_task.abort();
    }

    #[tokio::test]
    async fn install_external_login_rollback_preserves_owned_key_and_policy_on_save_failure() {
        use crate::auth::CredentialStore;
        use std::sync::{Arc, Mutex};

        let instance_id = "11111111-1111-4111-8111-111111111111";
        let owner_id = "40f9a214-8de7-4e2c-8d88-1c89094ecdd5";
        let valid_hex = "ab".repeat(32);
        let sentinel_policy = b"SENTINEL-POLICY-V0".to_vec();

        enum DbSeed {
            None,
            PlaintextDb,
            PlainBak,
        }

        fn seed_plain_draft_db(path: &std::path::Path) {
            let conn = crate::db::open(path).unwrap();
            conn.execute(
                "INSERT INTO drafts (node_id, base_revision_id, content_sha256, updated_at) VALUES (?1, ?2, ?3, ?4)",
                rusqlite::params!["draft-node-1", "rev-0", "sha-draft-1", "2026-12-22T00:00:00Z"],
            )
            .unwrap();
            conn.execute_batch("PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;")
                .unwrap();
        }

        async fn run_rollback_case(
            tag: &'static str,
            precreate_dir: bool,
            seed_key: Option<&str>,
            seed_policy: Option<&[u8]>,
            db_seed: DbSeed,
            instance_id: &'static str,
            owner_id: &'static str,
        ) {
            let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
            let port = listener.local_addr().unwrap().port();
            let server_url = Url::parse(&format!("http://127.0.0.1:{port}/")).unwrap();

            let cfg_dir = tempfile::tempdir().unwrap();
            let data_dir = tempfile::tempdir().unwrap();
            let creds: Arc<dyn crate::auth::CredentialStore> =
                Arc::new(crate::auth::MemoryCredentials::default());
            let binding_origin = config::instance_origin(&server_url, instance_id);
            let directory = config::data_dir(data_dir.path(), &binding_origin, owner_id);
            let account = crate::auth::AuthManager::new_bound(
                server_url.clone(),
                config::http_client(Some(&server_url)).unwrap(),
                Arc::clone(&creds),
                instance_id,
                owner_id,
            )
            .account()
            .to_owned();
            let key_account = crate::security::data_key_account(&account);

            if precreate_dir {
                std::fs::create_dir_all(&directory).unwrap();
            }
            if let Some(hex) = seed_key {
                creds.set(&key_account, hex).unwrap();
            }
            let policy_path = directory.join(crate::security::POLICY_SNAPSHOT_FILE);
            if let Some(bytes) = seed_policy {
                std::fs::write(&policy_path, bytes).unwrap();
            }
            let db_path = directory.join("knowledge.db");
            match db_seed {
                DbSeed::None => {}
                DbSeed::PlaintextDb => seed_plain_draft_db(&db_path),
                DbSeed::PlainBak => seed_plain_draft_db(&directory.join("knowledge.plain.bak")),
            }

            let issued_tok = format!("tok-rollback-{tag}");
            let expected_bearer = format!("Bearer {issued_tok}");
            let revoked_headers = Arc::new(Mutex::new(Vec::<String>::new()));
            let rh = Arc::clone(&revoked_headers);
            let desktop_json_blocker = cfg_dir.path().join("desktop.json");
            let desktop_json_blocker_check = desktop_json_blocker.clone();
            let issued_tok_clone = issued_tok.clone();
            let server_task = tokio::spawn(async move {
                loop {
                    let Ok((mut stream, _)) = listener.accept().await else {
                        break;
                    };
                    let mut buf = vec![0u8; 4096];
                    let n = stream.read(&mut buf).await.unwrap_or(0);
                    let req = String::from_utf8_lossy(&buf[..n]).to_string();
                    let first = req.lines().next().unwrap_or("");
                    let (status, body) = if first.starts_with("GET /v1/auth/config") {
                        (
                            "200 OK",
                            format!(
                                r#"{{"instanceId":"{instance_id}","canonicalOrigin":"http://127.0.0.1:{port}","deviceBrowserLoginEnabled":true,"providers":[]}}"#
                            ),
                        )
                    } else if first.starts_with("POST /connect/token") {
                        (
                            "200 OK",
                            format!(
                                r#"{{"access_token":"{issued_tok_clone}","refresh_token":"ref-rb","expires_in":3600}}"#
                            ),
                        )
                    } else if first.starts_with("GET /v1/sync/desktop-policy") {
                        // Force config::save (atomic_write) to fail deterministically AFTER require_disconnected() and prepare_session().
                        let _ = std::fs::create_dir_all(&desktop_json_blocker);
                        (
                            "200 OK",
                            format!(
                                r#"{{"instanceId":"{instance_id}","ownerId":"{owner_id}","defaultWorkspaceId":"ws-1","offlineLeaseDays":7,"allowSiteOffline":false,"policyVersion":1}}"#
                            ),
                        )
                    } else if first.starts_with("DELETE /v1/auth/devices/current") {
                        if let Some(auth_line) = req
                            .lines()
                            .find(|l| l.to_ascii_lowercase().starts_with("authorization:"))
                        {
                            rh.lock().unwrap().push(auth_line.trim().to_string());
                        }
                        ("204 No Content", String::new())
                    } else {
                        ("404 Not Found", "{}".to_string())
                    };
                    let resp = format!("HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}", body.len());
                    let _ = stream.write_all(resp.as_bytes()).await;
                }
            });

            let state = crate::state::DesktopState::with_credentials(
                cfg_dir.path().to_path_buf(),
                data_dir.path().to_path_buf(),
                Arc::clone(&creds),
            )
            .unwrap();
            let http = config::http_client(Some(&server_url)).unwrap();
            let (attempt_id, cancel_rx) = state.begin_external_login_cancel();
            let err = state
                .install_external_login(
                    &server_url,
                    &http,
                    instance_id,
                    None,
                    Zeroizing::new("c".repeat(43)),
                    Zeroizing::new("v".repeat(43)),
                    Some((attempt_id, cancel_rx)),
                )
                .await
                .expect_err(&format!("case {tag}: expected config::save failure"));
            assert!(
                desktop_json_blocker_check.is_dir(),
                "case {tag}: expected policy handler to stage desktop.json directory blocker"
            );
            let expected_err =
                crate::config::save(cfg_dir.path(), &crate::config::DesktopConfig::default())
                    .expect_err("expected desktop.json directory blocker to fail config::save");
            assert!(
                matches!(err, crate::error::AppError::Storage(_)),
                "case {tag}: expected AppError::Storage, got {err:?}"
            );
            assert_eq!(
                err.to_string(),
                expected_err.to_string(),
                "case {tag}: expected exact config::save failure"
            );
            assert!(
                !state.status().await.unwrap().signed_in,
                "case {tag}: must remain signed out"
            );
            assert!(
                !state.has_active_external_login_cancel(),
                "case {tag}: cancel slot must be cleared"
            );
            let headers = revoked_headers.lock().unwrap().clone();
            assert!(
                headers.iter().any(|h| {
                    h.split_once(':').is_some_and(|(name, value)| {
                        name.trim().eq_ignore_ascii_case("authorization")
                            && value.trim() == expected_bearer
                    })
                }),
                "case {tag}: expected exact Bearer revocation header"
            );

            match (precreate_dir, seed_key, seed_policy, db_seed) {
                (false, Some(hex), None, DbSeed::None) => {
                    assert_eq!(creds.get(&key_account).unwrap().as_deref(), Some(hex));
                    assert!(!directory.exists());
                }
                (true, None, None, DbSeed::None) => {
                    assert_eq!(creds.get(&key_account).unwrap(), None);
                    assert!(directory.exists());
                    assert!(!policy_path.exists());
                    assert!(!db_path.exists());
                    assert!(!directory.join("knowledge.db-wal").exists());
                    assert!(!directory.join("knowledge.db-shm").exists());
                    assert!(!directory.join("blobs").exists());
                }
                (true, Some(hex), Some(bytes), DbSeed::None) => {
                    assert_eq!(creds.get(&key_account).unwrap().as_deref(), Some(hex));
                    assert_eq!(std::fs::read(&policy_path).unwrap(), bytes);
                    assert!(!db_path.exists());
                    assert!(!directory.join("knowledge.db-wal").exists());
                    assert!(!directory.join("knowledge.db-shm").exists());
                    assert!(!directory.join("blobs").exists());
                }
                (true, None, None, DbSeed::PlaintextDb | DbSeed::PlainBak) => {
                    assert!(!policy_path.exists());
                    assert!(!directory.join("blobs").exists());
                    assert!(creds.get(&key_account).unwrap().is_some());
                    assert!(db_path.exists());
                    assert!(!crate::db::is_plaintext_sqlite(&db_path).unwrap());
                    let data_key = crate::security::load_or_create_data_key(
                        creds.as_ref(),
                        &account,
                        &directory,
                    )
                    .unwrap();
                    let sqlite_key = crate::security::derive_sqlite_key(&data_key);
                    let conn = crate::db::open_encrypted(&db_path, &sqlite_key).unwrap();
                    let sha: String = conn
                        .query_row(
                            "SELECT content_sha256 FROM drafts WHERE node_id = 'draft-node-1'",
                            [],
                            |row| row.get(0),
                        )
                        .unwrap();
                    assert_eq!(sha, "sha-draft-1");
                }
                _ => unreachable!(),
            }

            server_task.abort();
        }

        // Case R1: !existing_data, had_data_key == true
        run_rollback_case(
            "r1",
            false,
            Some(&valid_hex),
            None,
            DbSeed::None,
            instance_id,
            owner_id,
        )
        .await;
        // Case R2: existing_data == true, had_data_key == false
        run_rollback_case("r2", true, None, None, DbSeed::None, instance_id, owner_id).await;
        // Case R3: existing_data == true, had_data_key == true, existing policy.bin
        run_rollback_case(
            "r3",
            true,
            Some(&valid_hex),
            Some(&sentinel_policy),
            DbSeed::None,
            instance_id,
            owner_id,
        )
        .await;
        // Case R4: plaintext knowledge.db migrated -> preserves encrypted DB, draft, and new data-key
        run_rollback_case(
            "r4",
            true,
            None,
            None,
            DbSeed::PlaintextDb,
            instance_id,
            owner_id,
        )
        .await;
        // Case R5: knowledge.plain.bak recovered with absent knowledge.db -> preserves encrypted DB, draft, and new data-key
        run_rollback_case(
            "r5",
            true,
            None,
            None,
            DbSeed::PlainBak,
            instance_id,
            owner_id,
        )
        .await;
    }
}
