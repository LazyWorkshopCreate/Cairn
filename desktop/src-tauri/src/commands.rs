use crate::{
    api::{ApiClient, ApiResponse},
    auth::{AuthManager, CredentialStore},
    cache::{self, CacheUser},
    engine,
    error::AppError,
    events::{self, ConflictEvent, SyncStateEvent},
    outbox::{self, ConflictRecord, OutboxEngine},
    search::{self, SearchHit},
    state::{
        require_session, DesktopAccessStatus, DesktopState, Session, SessionStatus, UnsyncedSummary,
    },
    sync::{self, SyncStatus},
};
use reqwest::Method;
use rusqlite::OptionalExtension;
use serde::Serialize;
use std::collections::HashMap;
use std::io::Write;
use tauri::{AppHandle, Emitter, Manager, State, WebviewWindow};
use tauri_plugin_dialog::DialogExt;
use tauri_plugin_opener::OpenerExt;
use url::Url;

/// 单次 IPC 请求/响应体上限：图片上限 10 MB，留出表单编码余量（§6.2）。
const DESKTOP_VERSION: &str = env!("CARGO_PKG_VERSION");
const MAX_BODY_BYTES: usize = 12 * 1024 * 1024;
/// 离线历史快照与三方冲突差异比对的文本上限：2 MiB（与服务端 Diff 服务对齐）。
const MAX_CONFLICT_DIFF_BYTES: usize = 2 * 1024 * 1024;

/// 只有本地打包窗口可以调用 IPC；远端页面永远拿不到这些命令（§10.2）。
pub fn label_allowed(label: &str) -> bool {
    matches!(label, "workbench" | "setup")
}

fn require_local(window: &WebviewWindow) -> Result<(), String> {
    if label_allowed(window.label()) {
        Ok(())
    } else {
        Err("此操作仅可在本地窗口执行。".into())
    }
}

/// 允许前端透传的请求头。令牌、Cookie、Host、Origin 一律由 Rust 决定（§10.1）。
const ALLOWED_HEADERS: &[&str] = &[
    "accept",
    "content-type",
    "if-match",
    "if-none-match",
    "if-modified-since",
    "range",
    "x-cairn-node-id",
    "x-client-node-id",
    "x-client-request-id",
    "x-expected-revision",
    "x-expected-subtree-before",
    "x-expected-subtree-fingerprint",
    "x-requested-with",
    // C4：讨论域在线写入的幂等键与 Owner 治理二次确认标记。
    // 令牌仍只由 Rust 注入；离线不缓存、不排队评论（D7）。
    "x-client-comment-id",
    "x-moderation-confirmed",
];

pub fn filter_headers(input: HashMap<String, String>) -> Vec<(String, String)> {
    input
        .into_iter()
        .filter_map(|(name, value)| {
            let lower = name.to_ascii_lowercase();
            if !ALLOWED_HEADERS.contains(&lower.as_str()) {
                return None;
            }
            if value.chars().any(|c| c == '\r' || c == '\n') {
                return None;
            }
            Some((lower, value))
        })
        .collect()
}

pub fn parse_method(value: &str) -> Result<Method, String> {
    match value.to_ascii_uppercase().as_str() {
        "GET" => Ok(Method::GET),
        "HEAD" => Ok(Method::HEAD),
        "POST" => Ok(Method::POST),
        "PUT" => Ok(Method::PUT),
        "PATCH" => Ok(Method::PATCH),
        "DELETE" => Ok(Method::DELETE),
        _ => Err("不支持的请求方法。".into()),
    }
}

/// 外部链接只允许 http(s)，其余协议交给系统打开是危险面（§9.6）。
pub fn validate_external_url(value: &str) -> Result<Url, AppError> {
    let url = Url::parse(value).map_err(|_| AppError::Validation("链接格式不正确。".into()))?;
    if !matches!(url.scheme(), "http" | "https") || url.host_str().is_none() {
        return Err(AppError::Validation("只允许打开 http(s) 链接。".into()));
    }
    if url.username() != "" || url.password().is_some() {
        return Err(AppError::Validation("链接不能包含账号信息。".into()));
    }
    Ok(url)
}

/// 导出文件名只取最后一段：真实保存位置由系统对话框决定，WebView 不能指定路径。
pub fn export_file_name(value: &str) -> String {
    let candidate = value
        .rsplit(['/', '\\'])
        .next()
        .unwrap_or_default()
        .trim()
        .trim_matches('.');
    if candidate.is_empty() || candidate.chars().any(|c| c.is_control()) {
        return "导出.txt".into();
    }
    candidate.chars().take(120).collect()
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum ResponseSource {
    Network,
    LocalPending,
    OfflineFallback,
    QueuedLocalWrite,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ApiPayload {
    pub status: u16,
    pub headers: HashMap<String, String>,
    pub body: Vec<u8>,
    pub response_source: ResponseSource,
}

impl From<ApiResponse> for ApiPayload {
    fn from(response: ApiResponse) -> Self {
        Self {
            status: response.status,
            headers: response.headers,
            body: response.body,
            response_source: ResponseSource::Network,
        }
    }
}

fn ipc_response_payload(response: ApiResponse) -> Result<ApiPayload, String> {
    if response.body.len() > MAX_BODY_BYTES {
        return Err(
            "服务端返回内容超过 12 MB 本地交互上限，请在网页端直接查看或下载较大文件。".into(),
        );
    }
    Ok(response.into())
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DesktopAppInfo {
    pub version: String,
    pub platform: String,
}

pub fn current_desktop_platform() -> &'static str {
    desktop_platform_for(std::env::consts::OS, std::env::consts::ARCH)
}

fn desktop_platform_for(os: &str, arch: &str) -> &'static str {
    match (os, arch) {
        ("windows", "x86_64") => "windows-x64",
        ("macos", "aarch64") => "macos-arm64",
        ("macos", "x86_64") => "macos-x64",
        ("linux", "x86_64") => "linux-x64",
        ("linux", "aarch64") => "linux-arm64",
        _ => "unknown",
    }
}

#[tauri::command]
pub async fn app_info(window: WebviewWindow) -> Result<DesktopAppInfo, String> {
    require_local(&window)?;
    Ok(DesktopAppInfo {
        version: DESKTOP_VERSION.to_string(),
        platform: current_desktop_platform().to_string(),
    })
}

#[tauri::command]
pub async fn configure_server(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    server: String,
    confirmed_version: Option<u64>,
) -> Result<SessionStatus, String> {
    require_local(&window)?;
    state
        .set_server_confirmed(&server, confirmed_version)
        .await
        .map_err(|e| e.to_string())?;
    state.status().await.map_err(|e| e.to_string())
}

#[tauri::command]
pub async fn unsynced_summary(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
) -> Result<UnsyncedSummary, String> {
    require_local(&window)?;
    state.unsynced_summary().await.map_err(|e| e.to_string())
}

#[tauri::command]
pub async fn session_status(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
) -> Result<SessionStatus, String> {
    require_local(&window)?;
    state.status().await.map_err(|e| e.to_string())
}

#[tauri::command]
pub async fn session_access_status(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
) -> Result<DesktopAccessStatus, String> {
    require_local(&window)?;
    Ok(state.desktop_access_status().await)
}

#[tauri::command]
pub fn pending_pairing(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
) -> Result<Option<crate::pairing::PairingPreview>, String> {
    require_local(&window)?;
    Ok(state.pending_pairing())
}

#[tauri::command]
pub async fn bootstrap_local_server(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
) -> Result<bool, String> {
    require_local(&window)?;
    let Some(directory) = crate::bootstrap::LocalServer::data_dir() else {
        return Ok(false);
    };
    state
        .bootstrap_local(&directory)
        .await
        .map_err(|error| error.to_string())
}

#[tauri::command]
pub fn prepare_pairing(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    link: Option<String>,
    server: Option<String>,
    code: Option<String>,
) -> Result<crate::pairing::PairingPreview, String> {
    let link = link.map(zeroize::Zeroizing::new);
    let code = code.map(zeroize::Zeroizing::new);
    require_local(&window)?;
    let request = match link {
        Some(link) => crate::pairing::PairingRequest::parse(&link),
        None => crate::pairing::PairingRequest::manual(
            &server.unwrap_or_default(),
            code.unwrap_or_default(),
        ),
    }
    .map_err(|error| error.to_string())?;
    Ok(state.set_pending_pairing(request))
}

#[tauri::command]
pub fn cancel_pairing(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    id: uuid::Uuid,
) -> Result<(), String> {
    require_local(&window)?;
    state.cancel_pairing(id);
    Ok(())
}

#[tauri::command]
pub async fn confirm_pairing(
    window: WebviewWindow,
    app: AppHandle,
    state: State<'_, DesktopState>,
    id: uuid::Uuid,
    private_http: bool,
    device_name: Option<String>,
) -> Result<SessionStatus, String> {
    require_local(&window)?;
    let status = state
        .confirm_pairing(id, private_http, device_name)
        .await
        .map_err(|error| error.to_string())?;
    spawn_initial_sync(app);
    Ok(status)
}

#[tauri::command]
pub async fn fetch_server_auth_providers(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    server: String,
    allow_private_http: bool,
) -> Result<crate::external_login::ServerAuthProvidersInfo, String> {
    require_local(&window)?;
    state
        .fetch_auth_providers(&server, allow_private_http)
        .await
        .map_err(|error| error.to_string())
}

#[tauri::command]
pub async fn start_external_login(
    window: WebviewWindow,
    app: AppHandle,
    state: State<'_, DesktopState>,
    server: String,
    provider_slug: Option<String>,
    device_name: String,
    allow_private_http: bool,
) -> Result<SessionStatus, String> {
    require_local(&window)?;

    struct CancelSlotGuard<'a> {
        state: &'a DesktopState,
        attempt_id: u64,
        cleared: bool,
    }
    impl<'a> CancelSlotGuard<'a> {
        fn clear(&mut self) {
            if !self.cleared {
                self.state.clear_external_login_cancel(self.attempt_id);
                self.cleared = true;
            }
        }
    }
    impl Drop for CancelSlotGuard<'_> {
        fn drop(&mut self) {
            self.clear();
        }
    }

    let (attempt_id, mut cancel_rx) = state.begin_external_login_cancel();
    let mut cancel_guard = CancelSlotGuard {
        state: &state,
        attempt_id,
        cleared: false,
    };

    async fn wait_cancelled(rx: &mut tokio::sync::watch::Receiver<bool>) {
        while !*rx.borrow() {
            if rx.changed().await.is_err() {
                std::future::pending::<()>().await;
            }
        }
    }
    async fn race_cancel<T, F: std::future::Future<Output = Result<T, crate::error::AppError>>>(
        cancel_rx: &mut tokio::sync::watch::Receiver<bool>,
        fut: F,
    ) -> Result<T, String> {
        if *cancel_rx.borrow() {
            return Err("已取消浏览器登录。".into());
        }
        tokio::select! {
            biased;
            _ = wait_cancelled(cancel_rx) => Err("已取消浏览器登录。".into()),
            res = fut => res.map_err(|error| error.to_string()),
        }
    }

    race_cancel(&mut cancel_rx, state.require_disconnected()).await?;
    let trimmed_name = crate::auth::validate_device_name(Some(&device_name))
        .map_err(|error| error.to_string())?
        .to_owned();
    let (normalized, transport) =
        crate::config::normalize_server(&server).map_err(|error| error.to_string())?;
    let private_http = transport == crate::config::Transport::Consent;
    let consent = (private_http && allow_private_http).then(|| crate::config::origin(&normalized));
    let server_url = crate::config::consented_server(normalized.as_str(), consent.as_deref())
        .map_err(|error| error.to_string())?;
    let http = crate::config::http_client(Some(&server_url)).map_err(|error| error.to_string())?;

    let info = race_cancel(
        &mut cancel_rx,
        crate::external_login::fetch_server_auth_providers(&server_url, &http, private_http),
    )
    .await?;
    if !info.device_browser_login_enabled {
        return Err("服务端当前未启用第三方浏览器登录。".into());
    }

    let (verifier, challenge) =
        crate::external_login::generate_pkce().map_err(|error| error.to_string())?;
    let client_state =
        crate::external_login::generate_client_state().map_err(|error| error.to_string())?;
    let (listener, port) = crate::external_login::bind_loopback_listener()
        .await
        .map_err(|error| error.to_string())?;
    let slug = provider_slug
        .as_deref()
        .map(str::trim)
        .filter(|value| !value.is_empty());
    let started = race_cancel(
        &mut cancel_rx,
        crate::external_login::start_device_login(
            &server_url,
            &http,
            &trimmed_name,
            slug,
            &challenge,
            &client_state,
            port,
        ),
    )
    .await?;

    let authorize_url = crate::external_login::validate_authorize_url(
        &started.authorize_url,
        &server_url,
        Some(&info.canonical_origin),
    )
    .map_err(|error| error.to_string())?;
    race_cancel(
        &mut cancel_rx,
        crate::external_login::verify_canonical_origin_if_needed(
            &authorize_url,
            &server_url,
            &info.instance_id,
            &http,
        ),
    )
    .await?;

    if *cancel_rx.borrow() {
        return Err("已取消浏览器登录。".into());
    }
    if let Err(error) = app.opener().open_url(authorize_url.as_str(), None::<&str>) {
        return Err(format!("无法打开系统默认浏览器：{error}"));
    }

    let code = crate::external_login::await_loopback_callback(
        listener,
        port,
        client_state,
        cancel_rx.clone(),
        crate::external_login::TOTAL_TIMEOUT,
    )
    .await
    .map_err(|error| error.to_string())?;

    if *cancel_rx.borrow() {
        return Err("已取消浏览器登录。".into());
    }

    let status = state
        .install_external_login(
            &server_url,
            &http,
            &info.instance_id,
            consent,
            code,
            verifier,
            Some((attempt_id, cancel_rx)),
        )
        .await
        .map_err(|error| error.to_string())?;
    cancel_guard.clear();
    spawn_initial_sync(app);
    Ok(status)
}

#[tauri::command]
pub fn cancel_external_login(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
) -> Result<(), String> {
    require_local(&window)?;
    state.cancel_external_login();
    Ok(())
}

#[tauri::command]
pub async fn reconnect_desktop(
    window: WebviewWindow,
    app: AppHandle,
    state: State<'_, DesktopState>,
) -> Result<DesktopAccessStatus, String> {
    require_local(&window)?;
    let _ = state.verify_online_access().await;
    let status = state.desktop_access_status().await;
    if status == DesktopAccessStatus::Online {
        spawn_initial_sync(app);
    }
    Ok(status)
}

#[tauri::command]
pub async fn session_logout(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    confirmed_version: Option<u64>,
) -> Result<(), String> {
    require_local(&window)?;
    state
        .logout_confirmed(confirmed_version)
        .await
        .map_err(|e| e.to_string())
}

async fn execute_api_with_auth<S: CredentialStore>(
    client: &ApiClient,
    auth: &AuthManager<S>,
    method: Method,
    path: &str,
    headers: &[(String, String)],
    body: Vec<u8>,
) -> crate::error::Result<(ApiResponse, bool)> {
    let token = auth.access_token().await?;
    let response = client
        .request(method.clone(), path, Some(&token), headers, body.clone())
        .await?;
    if response.status != 401 {
        return Ok((response, false));
    }
    match auth.force_refresh(&token).await {
        Ok(fresh_token) => {
            let retried = client
                .request(method, path, Some(&fresh_token), headers, body)
                .await?;
            let auth_required = retried.status == 401;
            Ok((retried, auth_required))
        }
        Err(AppError::AuthRequired) => Ok((response, true)),
        Err(error) => Err(error),
    }
}

#[tauri::command]
pub async fn api_request(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    method: String,
    path: String,
    headers: HashMap<String, String>,
    body: Vec<u8>,
    network_only: Option<bool>,
) -> Result<ApiPayload, String> {
    require_local(&window)?;
    if body.len() > MAX_BODY_BYTES {
        return Err("请求正文超过 12 MB 上限。".into());
    }
    let method = parse_method(&method)?;
    let result = dispatch_api(
        &state,
        method,
        &path,
        headers,
        &body,
        network_only.unwrap_or(false),
    )
    .await;
    let _ = window.emit("desktop:access", state.desktop_access_status().await);
    result.map_err(|e| e.to_string())
}

async fn dispatch_api(
    state: &DesktopState,
    method: Method,
    path: &str,
    headers: HashMap<String, String>,
    body: &[u8],
    network_only: bool,
) -> crate::error::Result<ApiPayload> {
    let head = method == Method::HEAD;
    let allow_cache =
        matches!(method, Method::GET | Method::HEAD) && allows_cached_response(path, network_only);
    if method == Method::PUT && !network_only {
        if let Some((workspace, segments)) = parse_file_path(path) {
            return dispatch_file_put(state, path, &workspace, &segments, headers, body).await;
        }
    }
    let filtered_headers = filter_headers(headers);
    let epoch = state.current_sync_epoch();
    let response = api_with_recovery(
        state,
        epoch,
        method,
        path,
        &filtered_headers,
        body,
        allow_cache,
    )
    .await;
    let mut payload = match response {
        Err(AppError::NetworkOffline) if allow_cache => cached_payload_for_method(
            state,
            path,
            ResponseSource::OfflineFallback,
            head,
            &filtered_headers,
        )
        .await?
        .ok_or(AppError::NetworkOffline)?,
        other => other?,
    };
    if head {
        payload.body.clear();
    }
    Ok(payload)
}

async fn dispatch_file_put(
    state: &DesktopState,
    path: &str,
    workspace: &str,
    segments: &[String],
    headers: HashMap<String, String>,
    body: &[u8],
) -> crate::Result<ApiPayload> {
    let mut headers: HashMap<_, _> = filter_headers(headers).into_iter().collect();
    if headers
        .get("if-none-match")
        .is_some_and(|value| value == "*")
    {
        headers
            .entry("x-client-node-id".into())
            .or_insert_with(|| uuid::Uuid::now_v7().to_string());
    }
    let epoch = state.current_sync_epoch();
    let auth = state.auth().await?;
    let client = state.authenticated_api_client(&auth, epoch);
    client.url_for(path)?;
    // Policy refresh and revocation take the session lock themselves.
    let result = match verify_api_access(state, epoch, &auth).await {
        Ok(()) => {
            let (mut guard, _) = state.authorized_session_lock().await?;
            state.require_access_epoch(epoch)?;
            let result = write_online_file(
                state,
                &auth,
                &client,
                guard.as_mut(),
                path,
                workspace,
                segments,
                &mut headers,
                body,
            )
            .await;
            state.require_access_epoch(epoch)?;
            if matches!(result, Err(AppError::NetworkOffline)) {
                state.mark_offline(epoch);
                return queue_file_in_session(
                    state,
                    require_session(&mut guard)?,
                    path,
                    headers,
                    body,
                );
            }
            result
        }
        Err(error) => Err(error),
    };
    match result {
        Err(AppError::AuthRequired) => {
            state.mark_revoked(epoch).await;
            Err(AppError::AuthRequired)
        }
        Err(AppError::NetworkOffline) => {
            state.mark_offline(epoch);
            queue_local_write(state, epoch, path, headers, body).await
        }
        other => other,
    }
}

#[allow(clippy::too_many_arguments)]
async fn write_online_file(
    state: &DesktopState,
    auth: &AuthManager<std::sync::Arc<dyn CredentialStore>>,
    client: &ApiClient,
    mut session: Option<&mut Session>,
    path: &str,
    workspace: &str,
    segments: &[String],
    headers: &mut HashMap<String, String>,
    body: &[u8],
) -> crate::Result<ApiPayload> {
    // The session lock also guards background replay, manifest application and local writes.
    if let Some(session) = session.as_deref_mut() {
        if let Some(target_node) =
            cache::resolve_path_node(&session.connection, workspace, segments)?
        {
            if outbox::has_sending_op(&session.connection, workspace, &target_node)? {
                // 后台同步已认领该节点在途请求：不发重复 PUT，直接排为后继操作。
                return queue_file_in_session(state, session, path, headers.clone(), body);
            }
        }
    }
    if let (Some(session), Some(tag)) = (session.as_deref_mut(), headers.get_mut("if-match")) {
        if let Some(node) = cache::resolve_path_node(&session.connection, workspace, segments)? {
            if let Some(revision) = local_revision_id(&session.connection, workspace, &node, tag)? {
                let mut mapped =
                    acknowledged_write_tag(&session.connection, workspace, &node, &revision)?;
                if mapped.is_none() {
                    let current: Option<String> = session.connection.query_row(
                        "SELECT current_revision_id FROM nodes WHERE id=?1",
                        [&node],
                        |row| row.get(0),
                    )?;
                    if current.as_deref() != Some(revision.as_str()) {
                        return revision_conflict(current, ResponseSource::LocalPending);
                    }
                    let token = auth.access_token().await?;
                    let mut outbox = OutboxEngine::new(&mut session.connection, &session.store);
                    let replay = outbox.drain_node(client, workspace, &node, &token).await;
                    state.bump_cache_generation();
                    state.bump_summary_version();
                    let replay = replay?;
                    if replay.deferred > 0
                        && outbox::has_sending_op(outbox.connection(), workspace, &node)?
                    {
                        return queue_file_in_session(state, session, path, headers.clone(), body);
                    }
                    if replay.auth_required {
                        let fresh = auth.force_refresh(&token).await?;
                        outbox.connection().execute(
                            "UPDATE outbox SET state='pending'
                             WHERE workspace_id=?1 AND node_id=?2 AND state='auth_required'",
                            rusqlite::params![workspace, node],
                        )?;
                        let retry = outbox.drain_node(client, workspace, &node, &fresh).await;
                        state.bump_cache_generation();
                        state.bump_summary_version();
                        let retry = retry?;
                        if retry.deferred > 0
                            && outbox::has_sending_op(outbox.connection(), workspace, &node)?
                        {
                            return queue_file_in_session(
                                state,
                                session,
                                path,
                                headers.clone(),
                                body,
                            );
                        }
                        if retry.auth_required {
                            return Err(AppError::AuthRequired);
                        }
                    }
                    mapped =
                        acknowledged_write_tag(&session.connection, workspace, &node, &revision)?;
                    if mapped.is_none() {
                        if let Some(conflict) =
                            outbox::save_conflict(&session.connection, workspace, &node)?
                        {
                            let mut response = revision_conflict(
                                conflict.server_revision_id,
                                ResponseSource::Network,
                            )?;
                            response
                                .headers
                                .insert("x-cairn-conflict-id".into(), conflict.id);
                            return Ok(response);
                        }
                        // A deferred or retryable operation retains its original server baseline.
                        return queue_file_in_session(state, session, path, headers.clone(), body);
                    }
                }
                *tag = mapped.expect("unacknowledged revision handled above");
            }
        }
    }
    let filtered = headers
        .iter()
        .map(|(name, value)| (name.clone(), value.clone()))
        .collect::<Vec<_>>();
    let (response, auth_required) =
        execute_api_with_auth(client, auth, Method::PUT, path, &filtered, body.to_vec()).await?;
    if auth_required {
        return Err(AppError::AuthRequired);
    }
    if matches!(response.status, 200 | 201) {
        if let Some(session) = session {
            cache::record_document_write(
                &mut session.connection,
                &session.store,
                workspace,
                segments,
                &response,
                body,
                state.policy().offline_lease_days,
            )?;
            state.bump_cache_generation();
        }
    }
    ipc_response_payload(response).map_err(AppError::Api)
}

fn local_revision_id(
    connection: &rusqlite::Connection,
    workspace: &str,
    node: &str,
    tag: &str,
) -> crate::Result<Option<String>> {
    let Ok(revision) = uuid::Uuid::parse_str(tag.trim_matches('"')) else {
        return Ok(None);
    };
    connection.query_row(
        "SELECT id FROM revisions WHERE workspace_id=?1 AND node_id=?2 AND id=?3 AND source='local'",
        rusqlite::params![workspace, node, revision.to_string()],
        |row| row.get(0),
    ).optional().map_err(Into::into)
}

fn acknowledged_write_tag(
    connection: &rusqlite::Connection,
    workspace: &str,
    node: &str,
    revision: &str,
) -> crate::Result<Option<String>> {
    connection
        .query_row(
            "SELECT server_etag FROM revision_acknowledgements
             WHERE workspace_id=?1 AND node_id=?2 AND local_revision_id=?3",
            rusqlite::params![workspace, node, revision],
            |row| row.get(0),
        )
        .optional()
        .map_err(Into::into)
}

#[allow(clippy::too_many_arguments)]
async fn api_with_recovery(
    state: &DesktopState,
    epoch: u64,
    method: Method,
    path: &str,
    headers: &[(String, String)],
    body: &[u8],
    allow_cache: bool,
) -> crate::error::Result<ApiPayload> {
    let auth = state.auth().await?;
    let client = state.authenticated_api_client(&auth, epoch);
    client.url_for(path)?;
    if allow_cache {
        if state.desktop_access_status().await == DesktopAccessStatus::NetworkOffline {
            if let Some(payload) = cached_payload_for_method(
                state,
                path,
                ResponseSource::OfflineFallback,
                method == Method::HEAD,
                headers,
            )
            .await?
            {
                return Ok(payload);
            }
        }
        if let Some(payload) =
            pending_payload_for_method(state, path, method == Method::HEAD, headers).await?
        {
            return Ok(payload);
        }
    }
    authenticated_response(state, epoch, &auth, &client, method, path, headers, body)
        .await
        .and_then(|response| ipc_response_payload(response).map_err(AppError::Api))
}

pub(crate) async fn fetch_authenticated_asset(
    state: &DesktopState,
    method: Method,
    path: &str,
    headers: &[(String, String)],
) -> crate::Result<ApiResponse> {
    let epoch = state.current_sync_epoch();
    let auth = state.auth().await?;
    let client = state.authenticated_api_client(&auth, epoch);
    authenticated_response(state, epoch, &auth, &client, method, path, headers, &[]).await
}

#[allow(clippy::too_many_arguments)]
async fn authenticated_response(
    state: &DesktopState,
    epoch: u64,
    auth: &AuthManager<std::sync::Arc<dyn CredentialStore>>,
    client: &ApiClient,
    method: Method,
    path: &str,
    headers: &[(String, String)],
    body: &[u8],
) -> crate::Result<ApiResponse> {
    verify_api_access(state, epoch, auth).await?;
    match execute_api_with_auth(client, auth, method, path, headers, body.to_vec()).await {
        Ok((response, false)) => Ok(response),
        Ok((_, true)) | Err(AppError::AuthRequired) => {
            state.mark_revoked(epoch).await;
            Err(AppError::AuthRequired)
        }
        Err(error) => {
            if matches!(error, AppError::NetworkOffline) {
                state.mark_offline(epoch);
            }
            Err(error)
        }
    }
}

async fn verify_api_access(
    state: &DesktopState,
    epoch: u64,
    auth: &AuthManager<std::sync::Arc<dyn CredentialStore>>,
) -> crate::Result<()> {
    state.verify_instance(auth, epoch).await?;
    if state.desktop_access_status().await != DesktopAccessStatus::Online {
        state.verify_online_access().await?;
    }
    state.require_access_epoch(epoch)
}

fn allows_cached_response(path: &str, network_only: bool) -> bool {
    !network_only && (path == "/v1/workspaces" || workspace_from_path(path).is_some())
}

async fn cached_payload_for_method(
    state: &DesktopState,
    path: &str,
    source: ResponseSource,
    head: bool,
    headers: &[(String, String)],
) -> crate::error::Result<Option<ApiPayload>> {
    let (guard, _) = state.authorized_session_lock().await?;
    let Some(session) = guard.as_ref() else {
        return Ok(None);
    };
    let policy = state.policy();
    let user = CacheUser {
        id: &session.user_id,
        display_name: &session.display_name,
    };
    let response = if path == "/v1/workspaces" {
        cache::workspaces_response(
            &session.connection,
            &user,
            &policy.default_workspace_id,
            policy.offline_lease_days,
        )?
    } else {
        cache::read(
            &session.connection,
            &session.store,
            path,
            &user,
            policy.offline_lease_days,
        )?
    };
    response
        .map(|mut response| {
            if head {
                response.body.clear();
            } else if response.headers.contains_key("x-cairn-node-id") {
                crate::protocol::apply_cached_range(&mut response, headers);
            }
            let mut payload = ipc_response_payload(response).map_err(AppError::Api)?;
            payload.response_source = source;
            Ok(payload)
        })
        .transpose()
}

/// 路径是否落在某个工作空间下（`/v1/workspaces/{id}/...`）。
pub fn workspace_from_path(path: &str) -> Option<String> {
    let route = path.split('?').next().unwrap_or(path);
    let segments: Vec<&str> = route.split('/').filter(|value| !value.is_empty()).collect();
    match segments.as_slice() {
        ["v1", "workspaces", workspace, ..] if !workspace.is_empty() => {
            Some((*workspace).to_string())
        }
        _ => None,
    }
}

/// 只读请求覆盖的节点与范围：正文/详情取自身，树列表取该目录（含子树）。
/// 返回 `None` 表示这个请求与本地待写回修改无关（例如工作空间列表）。
fn request_target(
    connection: &rusqlite::Connection,
    workspace_id: &str,
    path: &str,
) -> Option<(String, bool)> {
    let (route, query) = path.split_once('?').unwrap_or((path, ""));
    let segments: Vec<&str> = route.split('/').filter(|value| !value.is_empty()).collect();
    match segments.as_slice() {
        ["v1", "workspaces", _, "files", "tree"] => {
            let node = match query_value(query, "parentId").filter(|value| !value.is_empty()) {
                Some(parent) => crate::protocol::percent_decode(parent)?,
                None => connection
                    .query_row(
                        "SELECT id FROM nodes WHERE workspace_id=?1 AND parent_id IS NULL
                             AND name='' AND deleted_at IS NULL",
                        rusqlite::params![workspace_id],
                        |row| row.get::<_, String>(0),
                    )
                    .ok()?,
            };
            Some((node, true))
        }
        ["v1", "workspaces", _, "files", "nodes", node_id]
        | ["v1", "workspaces", _, "files", "nodes", node_id, "content"] => {
            Some(((*node_id).to_string(), false))
        }
        ["v1", "workspaces", workspace, "files", rest @ ..] if !rest.is_empty() => {
            let mut decoded = Vec::with_capacity(rest.len());
            for value in rest {
                decoded.push(crate::protocol::percent_decode(value)?);
            }
            let node = cache::resolve_path_node(connection, workspace, &decoded)
                .ok()
                .flatten()?;
            Some((node, false))
        }
        _ => None,
    }
}

fn query_value<'a>(query: &'a str, name: &str) -> Option<&'a str> {
    query.split('&').find_map(|pair| {
        let (key, value) = pair.split_once('=')?;
        (key == name).then_some(value)
    })
}

/// 读己之所写：只有当请求覆盖的节点确实有未写回的修改时才改用本地内容，
/// 否则在线读取仍以服务端为准，避免整个空间看到过期内容（§7.2）。
async fn pending_payload_for_method(
    state: &DesktopState,
    path: &str,
    head: bool,
    headers: &[(String, String)],
) -> crate::error::Result<Option<ApiPayload>> {
    let Some(workspace_id) = workspace_from_path(path) else {
        return Ok(None);
    };
    let (guard, _) = match state.authorized_session_lock().await {
        Ok(value) => value,
        Err(AppError::LeaseExpired | AppError::InstanceMismatch) => return Ok(None),
        Err(error) => return Err(error),
    };
    let Some(session) = guard.as_ref() else {
        return Ok(None);
    };
    let connection = &session.connection;
    let Some((node_id, descendants)) = request_target(connection, &workspace_id, path) else {
        return Ok(None);
    };
    if !sync::pending_affects_node(connection, &workspace_id, &node_id, descendants)? {
        return Ok(None);
    }
    let user = CacheUser {
        id: &session.user_id,
        display_name: &session.display_name,
    };
    let response = cache::read(
        connection,
        &session.store,
        path,
        &user,
        state.policy().offline_lease_days,
    )?;
    response
        .map(|mut response| {
            if head {
                response.body.clear();
            } else if response.headers.contains_key("x-cairn-node-id") {
                crate::protocol::apply_cached_range(&mut response, headers);
            }
            let mut payload = ipc_response_payload(response).map_err(AppError::Api)?;
            payload.response_source = ResponseSource::LocalPending;
            Ok(payload)
        })
        .transpose()
}

#[tauri::command]
pub async fn sync_status(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
) -> Result<Vec<SyncStatus>, String> {
    require_local(&window)?;
    let lease_days = state.policy().offline_lease_days;
    let (mut guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    sync::statuses(&session.connection, lease_days).map_err(|e| e.to_string())
}

#[tauri::command]
pub async fn sync_now(
    window: WebviewWindow,
    app: AppHandle,
    state: State<'_, DesktopState>,
    workspace_id: String,
) -> Result<engine::SyncReport, String> {
    require_local(&window)?;
    publish_sync_access(
        &state,
        sync_workspace_now(&app, &state, workspace_id),
        |status| {
            let _ = app.emit("desktop:access", status);
        },
    )
    .await
}

async fn publish_sync_access<T>(
    state: &DesktopState,
    sync: impl std::future::Future<Output = T>,
    publish: impl FnOnce(DesktopAccessStatus),
) -> T {
    let result = sync.await;
    publish(state.desktop_access_status().await);
    result
}

fn note_sync_mutations(state: &DesktopState, result: &crate::Result<engine::SyncReport>) {
    if result.as_ref().map_or(true, |report| {
        report.succeeded > 0
            || report.conflicts > 0
            || report.failed > 0
            || !report.access_lost.is_empty()
    }) {
        state.bump_summary_version();
    }
}

fn prepare_sync_outbox(state: &DesktopState, session: &Session) {
    let reset = crate::outbox::reset_sending(&session.connection).unwrap_or(0);
    // 上一轮刷新遇 5xx/网络暂态失败时 auth_required 项会留在队列里；
    // 每个同步周期都先重新入队，网络恢复后即可自动重试，而不是必须重新登录。
    let requeued = crate::outbox::requeue_auth_required(&session.connection).unwrap_or(0);
    if reset > 0 || requeued > 0 {
        state.bump_summary_version();
    }
}

async fn sync_workspace_now(
    app: &AppHandle,
    state: &DesktopState,
    workspace_id: String,
) -> Result<engine::SyncReport, String> {
    let epoch = state
        .verify_online_access()
        .await
        .map_err(|e| e.to_string())?;
    let auth = state.auth().await.map_err(|e| e.to_string())?;
    let client = state.authenticated_api_client(&auth, epoch);
    state
        .require_access_epoch(epoch)
        .map_err(|e| e.to_string())?;
    let token = match auth.access_token().await {
        Ok(token) => token,
        Err(AppError::AuthRequired) => {
            state.mark_revoked(epoch).await;
            events::emit_auth_required(app);
            return Err(AppError::AuthRequired.to_string());
        }
        Err(error) => {
            if matches!(error, AppError::NetworkOffline) {
                state.mark_offline(epoch);
            }
            return Err(error.to_string());
        }
    };
    let _sync_guard = state.sync_run_lock().await;
    state
        .require_access_epoch(epoch)
        .map_err(|e| e.to_string())?;
    let policy = state.policy();
    let mut report = {
        {
            let (mut guard, _) = state
                .authorized_session_lock()
                .await
                .map_err(|e| e.to_string())?;
            state
                .require_access_epoch(epoch)
                .map_err(|e| e.to_string())?;
            let session = require_session(&mut guard).map_err(|e| e.to_string())?;
            prepare_sync_outbox(state, session);
        }
        let result = engine::sync_workspace_with_state(
            state,
            epoch,
            &client,
            &token,
            &workspace_id,
            &policy,
            &|items| events::emit_revisions(app, items),
        )
        .await;
        note_sync_mutations(state, &result);
        match result {
            Ok(value) => value,
            Err(AppError::AuthRequired) => engine::SyncReport {
                auth_required: true,
                ..Default::default()
            },
            Err(error) => {
                if matches!(error, AppError::NetworkOffline) {
                    state.mark_offline(epoch);
                }
                return Err(error.to_string());
            }
        }
    };
    if report.auth_required {
        match auth.force_refresh(&token).await {
            Ok(fresh_token) => {
                let _ = state.refresh_policy(&client, &fresh_token).await;
                let policy = state.policy();
                {
                    let (mut guard, _) = state
                        .authorized_session_lock()
                        .await
                        .map_err(|e| e.to_string())?;
                    state
                        .require_access_epoch(epoch)
                        .map_err(|e| e.to_string())?;
                    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
                    prepare_sync_outbox(state, session);
                }
                let result = engine::sync_workspace_with_state(
                    state,
                    epoch,
                    &client,
                    &fresh_token,
                    &workspace_id,
                    &policy,
                    &|items| events::emit_revisions(app, items),
                )
                .await;
                note_sync_mutations(state, &result);
                let next = match result {
                    Ok(value) => value,
                    Err(AppError::AuthRequired) => engine::SyncReport {
                        auth_required: true,
                        ..Default::default()
                    },
                    Err(error) => {
                        if matches!(error, AppError::NetworkOffline) {
                            state.mark_offline(epoch);
                        }
                        return Err(error.to_string());
                    }
                };
                report.auth_required = false;
                report.merge(next);
            }
            Err(AppError::AuthRequired) => {}
            Err(error) => {
                if matches!(error, AppError::NetworkOffline) {
                    state.mark_offline(epoch);
                    return Err(error.to_string());
                }
                tracing::warn!("workspace sync refresh temporarily unavailable: {error}");
                report.auth_required = false;
            }
        }
    }
    if report.auth_required {
        state.mark_revoked(epoch).await;
        events::emit_auth_required(app);
    }
    if report.conflicts > 0 {
        events::emit_conflict(
            app,
            ConflictEvent {
                workspace_id: workspace_id.clone(),
                node_id: String::new(),
                kind: "content".into(),
                count: report.conflicts as i64,
            },
        );
    }
    events::emit_sync_state(
        app,
        SyncStateEvent {
            workspace_id: Some(workspace_id),
            phase: "done".into(),
            pending_ops: 0,
            conflicts: report.conflicts as i64,
            online_only: report.online_only as i64,
            message: report
                .quota_exceeded
                .then(|| "本地离线缓存已超出策略配额上限，超出部分仅保持在线访问。".into()),
        },
    );
    Ok(report)
}

async fn set_sync_mode_in_state(
    state: &DesktopState,
    workspace_id: &str,
    mode: &str,
) -> Result<(), String> {
    let (mut guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    sync::set_sync_mode(&session.connection, workspace_id, mode).map_err(|e| e.to_string())?;
    state.bump_sync_mode_generation();
    if mode == "none" {
        sync::clear_unselected_cache(&session.connection, &session.store)
            .map_err(|e| e.to_string())?;
    }
    Ok(())
}

#[tauri::command]
pub async fn sync_set_mode(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    workspace_id: String,
    mode: String,
) -> Result<(), String> {
    require_local(&window)?;
    set_sync_mode_in_state(&state, &workspace_id, &mode).await
}

/// 离线范围是一次性选择：未列出的工作空间回到仅在线（§7.1）。
#[tauri::command]
pub async fn sync_set_offline_workspaces(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    ids: Vec<String>,
) -> Result<(), String> {
    require_local(&window)?;
    let (mut guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    let connection = &session.connection;
    connection
        .execute("UPDATE workspaces SET sync_mode='none'", [])
        .map_err(|e| e.to_string())?;
    for id in ids {
        sync::set_sync_mode(connection, &id, "full").map_err(|e| e.to_string())?;
    }
    state.bump_sync_mode_generation();
    sync::clear_unselected_cache(connection, &session.store).map_err(|e| e.to_string())
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CachedRevisionItem {
    pub id: String,
    pub node_id: String,
    pub workspace_id: String,
    pub sha256: String,
    pub length: i64,
    pub content_type: String,
    pub created_at: String,
    pub source: String,
    pub is_current: bool,
    pub blob_cached: bool,
}

/// 可写入的副本目标目录；工作空间根目录也使用真实的根节点 ID。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ConflictDestination {
    pub node_id: String,
    pub name: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ConflictContents {
    pub conflict_id: String,
    pub node_id: String,
    pub file_name: String,
    pub kind: i64,
    pub conflict_kind: String,
    pub base_revision_id: Option<String>,
    pub local_sha256: Option<String>,
    pub server_revision_id: Option<String>,
    pub base_text: Option<String>,
    pub local_text: Option<String>,
    pub server_text: Option<String>,
    /// 原父目录是否仍可写（存在、未墓碑化、可写且不是受限节点）。
    pub parent_available: bool,
    /// 原父目录 ID；`None` 表示该文件原本位于工作空间根目录。
    pub parent_id: Option<String>,
    /// 另存副本时可供选择的活动可写目录（含根目录）。
    pub destinations: Vec<ConflictDestination>,
}

struct LocalConflictSnapshot {
    contents: ConflictContents,
    server_revision_id: Option<String>,
}

fn ensure_offline_readable(
    connection: &rusqlite::Connection,
    workspace_id: &str,
    lease_days: u64,
) -> std::result::Result<(), AppError> {
    if !sync::offline_readable_workspace(connection, workspace_id, lease_days)? {
        return Err(AppError::Validation(
            "该工作空间的离线副本已失效或权限已撤销，无法读取本地历史或冲突内容。".into(),
        ));
    }
    Ok(())
}

fn decode_diff_text(bytes: &[u8], label: &str) -> std::result::Result<String, AppError> {
    if bytes.len() > MAX_CONFLICT_DIFF_BYTES {
        return Err(AppError::Validation(format!(
            "{label}超过 2 MB 上限，暂不支持交互式差异比对。"
        )));
    }
    if bytes.contains(&0) {
        return Err(AppError::Validation(format!(
            "{label}包含二进制字符，无法进行文本比对。"
        )));
    }
    let text = std::str::from_utf8(bytes)
        .map_err(|_| AppError::Validation(format!("{label}不是有效的 UTF-8 文本。")))?;
    Ok(text.to_string())
}

fn validate_id_segment(value: &str, label: &str) -> std::result::Result<(), AppError> {
    if value.is_empty()
        || value.contains('/')
        || value.contains('\\')
        || value.contains("..")
        || value.contains('?')
        || value.contains('#')
        || value.contains('%')
    {
        return Err(AppError::Validation(format!("{label}格式无效。")));
    }
    Ok(())
}

fn read_cached_revisions_for_node(
    session: &Session,
    workspace_id: &str,
    node_id: &str,
    lease_days: u64,
) -> std::result::Result<Vec<CachedRevisionItem>, AppError> {
    ensure_offline_readable(&session.connection, workspace_id, lease_days)?;
    let current_revision_id: Option<String> = session
        .connection
        .query_row(
            "SELECT current_revision_id FROM nodes WHERE id=?1 AND workspace_id=?2 AND deleted_at IS NULL",
            rusqlite::params![node_id, workspace_id],
            |row| row.get(0),
        )
        .optional()?
        .ok_or_else(|| AppError::Validation("节点不存在或已删除。".into()))?;

    let mut statement = session.connection.prepare(
        "SELECT id, node_id, workspace_id, sha256, length, content_type, created_at, source
         FROM revisions
         WHERE workspace_id=?1 AND node_id=?2
         ORDER BY rowid DESC
         LIMIT 100",
    )?;
    let rows = statement.query_map(rusqlite::params![workspace_id, node_id], |row| {
        let id: String = row.get(0)?;
        let sha256: String = row.get(3)?;
        let blob_cached = session.store.exists(&sha256);
        Ok(CachedRevisionItem {
            is_current: current_revision_id.as_deref() == Some(id.as_str()),
            id,
            node_id: row.get(1)?,
            workspace_id: row.get(2)?,
            sha256,
            length: row.get(4)?,
            content_type: row.get(5)?,
            created_at: row.get(6)?,
            source: row.get(7)?,
            blob_cached,
        })
    })?;
    rows.collect::<std::result::Result<Vec<_>, _>>()
        .map_err(Into::into)
}

fn read_cached_revision_utf8(
    session: &Session,
    workspace_id: &str,
    revision_id: &str,
    lease_days: u64,
) -> std::result::Result<String, AppError> {
    ensure_offline_readable(&session.connection, workspace_id, lease_days)?;
    let row: Option<(String, i64, String, i64)> = session
        .connection
        .query_row(
            "SELECT r.sha256, r.length, r.content_type, n.kind
             FROM revisions r
             JOIN nodes n ON n.id = r.node_id AND n.workspace_id = r.workspace_id
             WHERE r.id=?1 AND r.workspace_id=?2 AND n.deleted_at IS NULL",
            rusqlite::params![revision_id, workspace_id],
            |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
        )
        .optional()?;
    let Some((sha256, length, content_type, kind)) = row else {
        return Err(AppError::Validation("本地未找到该历史快照元数据。".into()));
    };
    if !matches!(kind, 1 | 2) && !content_type.to_ascii_lowercase().starts_with("text/") {
        return Err(AppError::Validation(
            "仅支持离线阅读 Markdown / HTML / 纯文本快照。".into(),
        ));
    }
    if length > MAX_CONFLICT_DIFF_BYTES as i64 {
        return Err(AppError::Validation(
            "该快照超过 2 MB 上限，无法在离线差异视图中加载。".into(),
        ));
    }
    if !session.store.exists(&sha256) {
        return Err(AppError::Validation("该历史版本正文未缓存在本机。".into()));
    }
    let bytes = session.store.get(&sha256)?;
    decode_diff_text(&bytes, "历史快照")
}

fn load_local_conflict_snapshot(
    session: &Session,
    workspace_id: &str,
    conflict_id: &str,
    lease_days: u64,
) -> std::result::Result<LocalConflictSnapshot, AppError> {
    ensure_offline_readable(&session.connection, workspace_id, lease_days)?;
    #[allow(clippy::type_complexity)]
    let row: Option<(
        String,
        String,
        Option<String>,
        Option<String>,
        Option<String>,
        Option<String>,
    )> = session
        .connection
        .query_row(
            "SELECT node_id, kind, base_revision_id, local_sha256, server_revision_id, server_sha256
             FROM conflicts
             WHERE id=?1 AND workspace_id=?2 AND resolved_at IS NULL",
            rusqlite::params![conflict_id, workspace_id],
            |row| {
                Ok((
                    row.get(0)?,
                    row.get(1)?,
                    row.get(2)?,
                    row.get(3)?,
                    row.get(4)?,
                    row.get(5)?,
                ))
            },
        )
        .optional()?;
    let Some((
        node_id,
        conflict_kind,
        base_revision_id,
        local_sha256,
        server_revision_id,
        server_sha256,
    )) = row
    else {
        return Err(AppError::Validation("冲突记录不存在或已解决。".into()));
    };

    let node_row: Option<(String, i64, Option<String>)> = session
        .connection
        .query_row(
            "SELECT name, kind, parent_id FROM nodes WHERE id=?1 AND workspace_id=?2 AND local_state<>'restricted'",
            rusqlite::params![node_id, workspace_id],
            |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
        )
        .optional()?;
    let Some((file_name, kind, original_parent)) = node_row else {
        return Err(AppError::Validation("冲突对应的文档节点不存在。".into()));
    };
    if !matches!(kind, 1 | 2) {
        return Err(AppError::Validation(
            "当前仅支持 Markdown 与 HTML 文档的内容级三方比对。".into(),
        ));
    }

    let read_revision_sha = |rev_id: &str| -> std::result::Result<Option<String>, AppError> {
        session
            .connection
            .query_row(
                "SELECT sha256 FROM revisions WHERE id=?1 AND workspace_id=?2",
                rusqlite::params![rev_id, workspace_id],
                |row| row.get(0),
            )
            .optional()
            .map_err(Into::into)
    };

    let base_text = match base_revision_id.as_deref() {
        Some(base_id) => match read_revision_sha(base_id)? {
            Some(sha) if session.store.exists(&sha) => {
                let bytes = session.store.get(&sha)?;
                Some(decode_diff_text(&bytes, "基线版本")?)
            }
            _ => None,
        },
        None => None,
    };

    let local_text = match local_sha256.as_deref() {
        Some(sha) if session.store.exists(sha) => {
            let bytes = session.store.get(sha)?;
            Some(decode_diff_text(&bytes, "本地版本")?)
        }
        Some(_) => {
            return Err(AppError::Validation(
                "本地冲突版本的正文已丢失或损坏，无法读取对比。".into(),
            ));
        }
        None => None,
    };

    let mut server_text = match server_sha256.as_deref() {
        Some(sha) if session.store.exists(sha) => {
            let bytes = session.store.get(sha)?;
            Some(decode_diff_text(&bytes, "服务器版本")?)
        }
        _ => None,
    };
    if server_text.is_none() {
        if let Some(ref srv_rev) = server_revision_id {
            if let Some(sha) = read_revision_sha(srv_rev)? {
                if session.store.exists(&sha) {
                    let bytes = session.store.get(&sha)?;
                    server_text = Some(decode_diff_text(&bytes, "服务器版本")?);
                }
            }
        }
    }

    Ok(LocalConflictSnapshot {
        contents: ConflictContents {
            conflict_id: conflict_id.to_string(),
            node_id,
            file_name,
            kind,
            conflict_kind,
            base_revision_id,
            local_sha256,
            server_revision_id: server_revision_id.clone(),
            base_text,
            local_text,
            server_text,
            parent_available: original_parent.as_deref().is_some_and(|parent| {
                nodes_parent_chain_available(&session.connection, workspace_id, parent)
            }),
            parent_id: original_parent,
            destinations: conflict_destinations(&session.connection, workspace_id),
        },
        server_revision_id,
    })
}

/// 目标目录及其全部祖先都必须存在、未墓碑化、可写且为文件夹（SOL-R2-09）。
fn nodes_parent_chain_available(
    connection: &rusqlite::Connection,
    workspace_id: &str,
    node_id: &str,
) -> bool {
    let mut current = Some(node_id.to_string());
    let mut visited = std::collections::HashSet::new();
    while let Some(id) = current {
        if !visited.insert(id.clone()) {
            return false;
        }
        let row: Option<(Option<String>, i64, String)> = connection
            .query_row(
                "SELECT parent_id, kind, local_state FROM nodes
                 WHERE id=?1 AND workspace_id=?2 AND deleted_at IS NULL",
                rusqlite::params![id, workspace_id],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .optional()
            .unwrap_or(None);
        let Some((parent, kind, local_state)) = row else {
            return false;
        };
        if kind != 0 || local_state == "restricted" {
            return false;
        }
        current = parent;
    }
    true
}

/// 活动可写目录列表：真实根目录文件夹 + 祖先链完整且可写的子文件夹。
/// 根选项必须携带真实的根节点 ID，否则 IPC 会把 null 变成 `None`，outbox 误以为
/// 可以沿用已被删除的原父目录，另存副本仍然失败（SOL-R3-12）。
fn conflict_destinations(
    connection: &rusqlite::Connection,
    workspace_id: &str,
) -> Vec<ConflictDestination> {
    let mut destinations = Vec::new();
    let root: Option<String> = connection
        .query_row(
            "SELECT id FROM nodes WHERE workspace_id=?1 AND parent_id IS NULL AND kind=0
               AND deleted_at IS NULL LIMIT 1",
            rusqlite::params![workspace_id],
            |row| row.get(0),
        )
        .optional()
        .unwrap_or(None);
    if let Some(root_id) = root {
        destinations.push(ConflictDestination {
            node_id: root_id,
            name: "工作空间根目录".to_string(),
        });
    }
    let folders: Vec<(String, String)> = connection
        .prepare(
            "SELECT id, name FROM nodes WHERE workspace_id=?1 AND parent_id IS NOT NULL
               AND kind=0 AND deleted_at IS NULL AND local_state<>'restricted'
             ORDER BY name, id",
        )
        .and_then(|mut statement| {
            statement
                .query_map(rusqlite::params![workspace_id], |row| {
                    Ok((row.get(0)?, row.get(1)?))
                })
                .and_then(|mapped| mapped.collect::<std::result::Result<Vec<_>, _>>())
        })
        .unwrap_or_default();
    for (id, name) in folders {
        if nodes_parent_chain_available(connection, workspace_id, &id) {
            destinations.push(ConflictDestination { node_id: id, name });
        }
    }
    destinations
}

async fn complete_conflict_contents<S: CredentialStore>(
    mut snapshot: LocalConflictSnapshot,
    client: &ApiClient,
    auth: &AuthManager<S>,
    workspace_id: &str,
) -> std::result::Result<(ConflictContents, bool), AppError> {
    if snapshot.contents.server_text.is_some() {
        return Ok((snapshot.contents, false));
    }
    let Some(ref server_rev_id) = snapshot.server_revision_id else {
        return Ok((snapshot.contents, false));
    };
    validate_id_segment(workspace_id, "工作空间标识")?;
    validate_id_segment(server_rev_id, "服务端版本标识")?;
    let path = format!("/v1/workspaces/{workspace_id}/revisions/{server_rev_id}/content");
    match execute_api_with_auth(client, auth, Method::GET, &path, &[], Vec::new()).await {
        Ok((response, auth_required)) => {
            if auth_required {
                return Ok((snapshot.contents, true));
            }
            if response.status == 200 {
                snapshot.contents.server_text =
                    Some(decode_diff_text(&response.body, "服务器版本")?);
            }
            Ok((snapshot.contents, false))
        }
        Err(AppError::Api(_)) => Ok((snapshot.contents, false)),
        Err(error) => Err(error),
    }
}

#[tauri::command]
pub async fn list_conflicts(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    workspace_id: String,
) -> Result<Vec<ConflictRecord>, String> {
    require_local(&window)?;
    let (mut guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    OutboxEngine::new(&mut session.connection, &session.store)
        .conflicts(&workspace_id)
        .map_err(|e| e.to_string())
}

#[tauri::command]
pub async fn list_cached_revisions(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    workspace_id: String,
    node_id: String,
) -> Result<Vec<CachedRevisionItem>, String> {
    require_local(&window)?;
    let lease_days = state.policy().offline_lease_days;
    let (mut guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    read_cached_revisions_for_node(session, &workspace_id, &node_id, lease_days)
        .map_err(|e| e.to_string())
}

#[tauri::command]
pub async fn read_cached_revision_text(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    workspace_id: String,
    revision_id: String,
) -> Result<String, String> {
    require_local(&window)?;
    let lease_days = state.policy().offline_lease_days;
    let (mut guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    read_cached_revision_utf8(session, &workspace_id, &revision_id, lease_days)
        .map_err(|e| e.to_string())
}

#[tauri::command]
pub async fn read_conflict_contents(
    window: WebviewWindow,
    app: AppHandle,
    state: State<'_, DesktopState>,
    workspace_id: String,
    conflict_id: String,
) -> Result<ConflictContents, String> {
    require_local(&window)?;
    let lease_days = state.policy().offline_lease_days;
    let (snapshot, epoch) = {
        let (mut guard, epoch) = state
            .authorized_session_lock()
            .await
            .map_err(|e| e.to_string())?;
        let session = require_session(&mut guard).map_err(|e| e.to_string())?;
        (
            load_local_conflict_snapshot(session, &workspace_id, &conflict_id, lease_days)
                .map_err(|e| e.to_string())?,
            epoch,
        )
    };
    if snapshot.contents.server_text.is_some() || snapshot.server_revision_id.is_none() {
        return Ok(snapshot.contents);
    }
    let auth = state.auth().await.map_err(|e| e.to_string())?;
    state
        .require_access_epoch(epoch)
        .map_err(|e| e.to_string())?;
    match state.verify_instance(&auth, epoch).await {
        Ok(()) => {}
        Err(AppError::NetworkOffline) => return Ok(snapshot.contents),
        Err(error) => return Err(error.to_string()),
    }
    let client = state.authenticated_api_client(&auth, epoch);
    let (contents, auth_required) =
        complete_conflict_contents(snapshot, &client, &auth, &workspace_id)
            .await
            .map_err(|e| e.to_string())?;
    if auth_required {
        state.mark_revoked(epoch).await;
        let _ = app.emit("desktop:access", state.desktop_access_status().await);
        events::emit_auth_required(&app);
        return Err(AppError::AuthRequired.to_string());
    }
    let (mut guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    state
        .require_access_epoch(epoch)
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    let available: bool = session.connection.query_row(
        "SELECT EXISTS (SELECT 1 FROM conflicts c JOIN nodes n ON n.id=c.node_id
          WHERE c.id=?1 AND c.workspace_id=?2 AND c.resolved_at IS NULL AND n.local_state<>'restricted')",
        rusqlite::params![conflict_id, workspace_id], |row| row.get(0),
    ).map_err(|e| e.to_string())?;
    if !available {
        return Err("当前范围无法读取此冲突。".into());
    }
    Ok(contents)
}

#[tauri::command]
pub async fn resolve_conflict(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    id: String,
    action: String,
    workspace_id: String,
    copy_name: Option<String>,
    parent_id: Option<String>,
) -> Result<(), String> {
    require_local(&window)?;
    let (mut guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    OutboxEngine::new(&mut session.connection, &session.store)
        .resolve(
            &id,
            &action,
            &workspace_id,
            parent_id.as_deref(),
            copy_name.as_deref(),
        )
        .map_err(|e| e.to_string())?;
    state.bump_cache_generation();
    state.bump_summary_version();
    Ok(())
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveConflictTarget {
    workspace_id: uuid::Uuid,
    node_id: uuid::Uuid,
    conflict_id: Option<String>,
    path: String,
    etag: String,
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct ConflictNode {
    id: uuid::Uuid,
    parent_id: uuid::Uuid,
    name: String,
    kind: i64,
    tree_version: i64,
    path: String,
}

#[tauri::command]
pub async fn resolve_save_conflict(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    target: SaveConflictTarget,
    draft: String,
    overwrite: bool,
) -> Result<ApiPayload, String> {
    require_local(&window)?;
    let result = resolve_save_conflict_online(&state, &target, &draft, overwrite).await;
    let _ = window.emit("desktop:access", state.desktop_access_status().await);
    result.map_err(|e| e.to_string())
}

async fn resolve_save_conflict_online(
    state: &DesktopState,
    target: &SaveConflictTarget,
    draft: &str,
    overwrite: bool,
) -> crate::Result<ApiPayload> {
    if draft.len() > MAX_BODY_BYTES {
        return Err(AppError::Validation("请求正文超过 12 MB 上限。".into()));
    }
    let epoch = state.current_sync_epoch();
    let auth = state.auth().await?;
    let client = state.authenticated_api_client(&auth, epoch);
    let result = async {
        verify_api_access(state, epoch, &auth).await?;
        let (mut guard, _) = state.authorized_session_lock().await?;
        state.require_access_epoch(epoch)?;
        let session = require_session(&mut guard)?;
        let result = reconcile_save_conflict(
            session,
            &client,
            &auth,
            target,
            draft,
            overwrite,
            state.policy().offline_lease_days,
        )
        .await?;
        state.require_access_epoch(epoch)?;
        if result.status == 200 {
            state.bump_cache_generation();
            state.bump_summary_version();
        }
        Ok(result)
    }
    .await;
    match result {
        Err(AppError::AuthRequired) => state.mark_revoked(epoch).await,
        Err(AppError::NetworkOffline) => state.mark_offline(epoch),
        _ => {}
    }
    result
}

fn conflict_identity_changed() -> AppError {
    AppError::Conflict("无法确认服务器文件仍是同一文档。请重新打开冲突对比。".into())
}

async fn conflict_request<S: CredentialStore>(
    client: &ApiClient,
    auth: &AuthManager<S>,
    method: Method,
    path: &str,
    headers: &[(String, String)],
    body: Vec<u8>,
) -> crate::Result<ApiResponse> {
    let (response, auth_required) =
        execute_api_with_auth(client, auth, method, path, headers, body).await?;
    if auth_required {
        return Err(AppError::AuthRequired);
    }
    Ok(response)
}

async fn conflict_node<S: CredentialStore>(
    client: &ApiClient,
    auth: &AuthManager<S>,
    prefix: &str,
    id: uuid::Uuid,
) -> crate::Result<ConflictNode> {
    let response = conflict_request(
        client,
        auth,
        Method::GET,
        &format!("{prefix}/nodes/{id}"),
        &[],
        Vec::new(),
    )
    .await?;
    if response.status != 200 {
        return Err(conflict_identity_changed());
    }
    let node: ConflictNode = serde_json::from_slice(&response.body)?;
    if node.id != id {
        return Err(conflict_identity_changed());
    }
    Ok(node)
}

fn verify_conflict_content(response: &ApiResponse, node: uuid::Uuid) -> crate::Result<&str> {
    let id = response
        .header("x-cairn-node-id")
        .and_then(|id| uuid::Uuid::parse_str(id.trim()).ok());
    if id != Some(node) {
        return Err(conflict_identity_changed());
    }
    response
        .header("etag")
        .filter(|tag| conflict_revision(tag).is_some())
        .ok_or_else(conflict_identity_changed)
}

fn conflict_revision(tag: &str) -> Option<uuid::Uuid> {
    uuid::Uuid::parse_str(tag.strip_prefix('"')?.strip_suffix('"')?).ok()
}

#[allow(clippy::too_many_arguments)]
async fn reconcile_save_conflict<S: CredentialStore>(
    session: &mut Session,
    client: &ApiClient,
    auth: &AuthManager<S>,
    target: &SaveConflictTarget,
    draft: &str,
    overwrite: bool,
    lease_days: u64,
) -> crate::Result<ApiPayload> {
    let workspace = target.workspace_id.to_string();
    let node_id = target.node_id.to_string();
    let conflict = outbox::save_conflict(&session.connection, &workspace, &node_id)?;
    if target.conflict_id.as_deref() != conflict.as_ref().map(|item| item.id.as_str())
        || (conflict.is_none() && sync::has_pending_ops(&session.connection, &node_id)?)
    {
        return Err(AppError::Conflict(
            "本地待同步版本已变化，请重新保存以确认冲突。".into(),
        ));
    }
    let prefix = format!("/v1/workspaces/{workspace}/files");
    let node = conflict_node(client, auth, &prefix, target.node_id).await?;
    if node.path != target.path {
        return revision_conflict(None, ResponseSource::Network);
    }
    let mime = match node.kind {
        1 => "text/markdown",
        2 => "text/html",
        _ => return Err(conflict_identity_changed()),
    };
    let segments = crate::path_rules::parse_path(&node.path)?;
    if segments.last() != Some(&node.name) {
        return revision_conflict(None, ResponseSource::Network);
    }
    let encoded = segments
        .iter()
        .map(|part| outbox::urlencoding(part))
        .collect::<Vec<_>>()
        .join("/");
    let path = format!("{prefix}/{encoded}");
    let remote = conflict_request(client, auth, Method::GET, &path, &[], Vec::new()).await?;
    if remote.status != 200 {
        return Err(conflict_identity_changed());
    }
    let remote_tag = verify_conflict_content(&remote, node.id)?;
    if remote_tag != target.etag {
        return revision_conflict(None, ResponseSource::Network);
    }

    let cache_content = conflict.is_some()
        || sync::offline_readable_workspace(&session.connection, &workspace, lease_days)?;
    let mut ancestors = Vec::new();
    if cache_content {
        let mut parent_id = node.parent_id;
        let mut parts = &segments[..segments.len() - 1];
        while cache::resolve_path_node(&session.connection, &workspace, parts)?.as_deref()
            != Some(parent_id.to_string().as_str())
        {
            if parts.is_empty() {
                return Err(conflict_identity_changed());
            }
            let parent = conflict_node(client, auth, &prefix, parent_id).await?;
            if parent.path != parts.join("/") {
                return revision_conflict(None, ResponseSource::Network);
            }
            parent_id = parent.parent_id;
            parts = &parts[..parts.len() - 1];
            ancestors.push(parent);
        }
    }

    let (etag, bytes) = if overwrite {
        let response = conflict_request(
            client,
            auth,
            Method::PUT,
            &path,
            &[
                ("If-Match".into(), remote_tag.into()),
                ("X-Cairn-Node-Id".into(), node_id.clone()),
                ("Content-Type".into(), mime.into()),
            ],
            draft.as_bytes().to_vec(),
        )
        .await?;
        if !matches!(response.status, 200 | 201) {
            return ipc_response_payload(response).map_err(AppError::Api);
        }
        let tag = verify_conflict_content(&response, node.id)?;
        let result: serde_json::Value = serde_json::from_slice(&response.body)?;
        if result["id"].as_str() != Some(node_id.as_str())
            || result["revisionId"]
                .as_str()
                .and_then(|id| uuid::Uuid::parse_str(id).ok())
                != conflict_revision(tag)
            || result["treeVersion"].as_i64() != Some(node.tree_version)
            || result["parentId"]
                .as_str()
                .and_then(|id| uuid::Uuid::parse_str(id).ok())
                != Some(node.parent_id)
        {
            // The server still wrote to the verified identity. Re-read its location before
            // accepting any bytes if the node moved again while the request was in flight.
            return revision_conflict(None, ResponseSource::Network);
        }
        (tag.to_string(), draft.as_bytes().to_vec())
    } else {
        (remote_tag.to_string(), remote.body)
    };
    let revision = conflict_revision(&etag)
        .ok_or_else(conflict_identity_changed)?
        .to_string();

    let tx = session.connection.transaction()?;
    if cache_content {
        for parent in ancestors.iter().rev() {
            if !sync::has_pending_ops(&tx, &parent.id.to_string())? {
                cache_conflict_node(&tx, &workspace, parent)?;
            }
        }
        if let Some(conflict) = conflict {
            conflict.settle(&tx, &workspace, &node_id, &revision, &etag, overwrite)?;
        }
        let pending = sync::has_pending_ops(&tx, &node_id)?;
        if !pending || !tx.query_row(
            "SELECT EXISTS(SELECT 1 FROM outbox WHERE node_id=?1 AND workspace_id=?2
              AND op_type IN ('move','rename','delete_node') AND state NOT IN ('done','discarded','failed'))",
            rusqlite::params![node_id, workspace], |row| row.get::<_, bool>(0),
        )? {
            cache_conflict_node(&tx, &workspace, &node)?;
        }
        cache::store_document_revision(
            &tx,
            &session.store,
            &workspace,
            &node_id,
            &revision,
            mime,
            &bytes,
        )?;
        tx.execute(
            "UPDATE nodes SET server_revision_id=?3,
                 current_revision_id=CASE WHEN ?4 AND EXISTS(SELECT 1 FROM outbox
                    WHERE node_id=?1 AND workspace_id=?2 AND op_type IN ('update_file','create_file')
                    AND state NOT IN ('done','discarded','failed')) THEN current_revision_id ELSE ?3 END,
                 local_state=CASE WHEN NOT ?4 THEN 'synced' WHEN EXISTS(SELECT 1 FROM conflicts
                    WHERE node_id=?1 AND workspace_id=?2 AND resolved_at IS NULL)
                    THEN 'conflict' ELSE 'queued' END
              WHERE id=?1 AND workspace_id=?2",
            rusqlite::params![node_id, workspace, revision, pending],
        )?;
        sync::reindex_node(&tx, &session.store, &node_id)?;
    }
    tx.execute(
        "DELETE FROM editor_buffers WHERE workspace_id=?1 AND node_id=?2 AND content=?3",
        rusqlite::params![workspace, node_id, draft],
    )?;
    tx.commit()?;
    ipc_response_payload(ApiResponse {
        status: 200,
        headers: HashMap::from([("etag".into(), etag), ("x-cairn-node-id".into(), node_id)]),
        body: bytes,
    })
    .map_err(AppError::Api)
}

fn cache_conflict_node(
    tx: &rusqlite::Transaction<'_>,
    workspace: &str,
    node: &ConflictNode,
) -> crate::Result<()> {
    tx.execute(
        "INSERT INTO nodes(id,server_id,workspace_id,parent_id,name,normalized_name,kind,tree_version,local_state)
         VALUES (?1,?1,?2,?3,?4,?5,?6,?7,'online_only')
         ON CONFLICT(id) DO UPDATE SET parent_id=excluded.parent_id,name=excluded.name,
            normalized_name=excluded.normalized_name,tree_version=excluded.tree_version,
            server_id=excluded.server_id,deleted_at=NULL
         WHERE nodes.workspace_id=excluded.workspace_id",
        rusqlite::params![node.id.to_string(), workspace, node.parent_id.to_string(), node.name,
            crate::path_rules::normalize_name(&node.name), node.kind, node.tree_version],
    )?;
    Ok(())
}

async fn local_search_in_state(
    state: &DesktopState,
    query: &str,
    limit: i64,
) -> Result<Vec<SearchHit>, String> {
    let lease_days = state.policy().offline_lease_days;
    let (mut guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    search::search(&session.connection, query, limit, lease_days).map_err(|e| e.to_string())
}

#[tauri::command]
pub async fn local_search(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    query: String,
    limit: i64,
) -> Result<Vec<SearchHit>, String> {
    require_local(&window)?;
    local_search_in_state(&state, &query, limit).await
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateSession {
    server: String,
    instance_id: String,
    access_epoch: u64,
}

impl UpdateSession {
    fn validate(&self, server: &Url, instance_id: &str, epoch: u64) -> Result<(), String> {
        if self.server != server.as_str()
            || self.instance_id != instance_id
            || self.access_epoch != epoch
        {
            return Err("设备连接已变更，请重新检查更新。".into());
        }
        Ok(())
    }
}

#[tauri::command]
pub async fn download_desktop_update(
    window: WebviewWindow,
    app: AppHandle,
    state: State<'_, DesktopState>,
    expected_session: UpdateSession,
    download_path: String,
    file_name: String,
    expected_sha256: Option<String>,
) -> Result<String, String> {
    use sha2::{Digest, Sha256};

    require_local(&window)?;
    let trimmed = download_path.trim();
    if !trimmed.starts_with("/downloads/desktop-")
        || trimmed.contains("..")
        || trimmed.contains('?')
        || trimmed.contains('#')
        || trimmed.contains("//")
        || trimmed.contains('\\')
    {
        return Err("更新包下载地址无效。".into());
    }
    let safe_name = std::path::Path::new(&file_name)
        .file_name()
        .and_then(|value| value.to_str())
        .filter(|value| {
            !value.is_empty() && !value.contains(['/', '\\']) && *value != "." && *value != ".."
        })
        .ok_or_else(|| "更新包文件名无效。".to_string())?
        .to_string();
    let expected = expected_sha256
        .map(|value| value.trim().to_ascii_lowercase())
        .filter(|value| !value.is_empty());
    if let Some(ref digest) = expected {
        if digest.len() != 64 || !digest.bytes().all(|byte| byte.is_ascii_hexdigit()) {
            return Err("更新包校验值无效。".into());
        }
    }

    let auth = state.auth().await.map_err(|e| e.to_string())?;
    let validate = || {
        expected_session.validate(
            auth.server(),
            &state.instance_id(),
            state.current_sync_epoch(),
        )
    };
    validate()?;
    let destination = app
        .dialog()
        .file()
        .set_file_name(&safe_name)
        .blocking_save_file()
        .ok_or_else(|| "已取消下载。".to_string())?
        .into_path()
        .map_err(|error| error.to_string())?;
    let parent = destination
        .parent()
        .ok_or_else(|| "无法确定保存目录。".to_string())?;

    validate()?;
    verify_api_access(&state, expected_session.access_epoch, &auth)
        .await
        .map_err(|e| e.to_string())?;
    let url = auth
        .server()
        .join(trimmed)
        .map_err(|_| "更新包下载地址无效。".to_string())?;
    if url.origin() != auth.server().origin() {
        return Err("拒绝跨源下载更新包。".into());
    }

    let http =
        crate::config::download_http_client(Some(auth.server())).map_err(|e| e.to_string())?;
    let mut token = auth.access_token().await.map_err(|e| e.to_string())?;
    let mut response = http
        .get(url.clone())
        .bearer_auth(&token)
        .send()
        .await
        .map_err(|e| format!("下载失败：{e}"))?;
    crate::api::reject_redirect(&response).map_err(|e| e.to_string())?;
    if response.status() == reqwest::StatusCode::UNAUTHORIZED {
        validate()?;
        token = auth
            .force_refresh(&token)
            .await
            .map_err(|e| e.to_string())?;
        response = http
            .get(url)
            .bearer_auth(&token)
            .send()
            .await
            .map_err(|e| format!("下载失败：{e}"))?;
        crate::api::reject_redirect(&response).map_err(|e| e.to_string())?;
    }
    if !response.status().is_success() {
        return Err(format!("下载失败（HTTP {}）。", response.status().as_u16()));
    }

    let mut temp = tempfile::NamedTempFile::new_in(parent).map_err(|e| e.to_string())?;
    let mut hasher = Sha256::new();
    while let Some(chunk) = response
        .chunk()
        .await
        .map_err(|e| format!("下载中断：{e}"))?
    {
        state
            .require_access_epoch(expected_session.access_epoch)
            .map_err(|e| e.to_string())?;
        hasher.update(&chunk);
        temp.write_all(&chunk).map_err(|e| e.to_string())?;
    }
    temp.flush().map_err(|e| e.to_string())?;
    let actual = hasher
        .finalize()
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect::<String>();
    if let Some(ref digest) = expected {
        if &actual != digest {
            return Err("更新包 SHA-256 校验失败，已放弃保存。".into());
        }
    }
    temp.as_file().sync_all().map_err(|e| e.to_string())?;
    let (_session, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    validate()?;
    temp.persist(&destination)
        .map_err(|error| error.error.to_string())?;
    Ok(destination.to_string_lossy().to_string())
}

#[tauri::command]
pub async fn open_external(
    window: WebviewWindow,
    app: AppHandle,
    url: String,
) -> Result<(), String> {
    require_local(&window)?;
    let url = validate_external_url(&url).map_err(|e| e.to_string())?;
    app.opener()
        .open_url(url.as_str(), None::<&str>)
        .map_err(|e| e.to_string())
}

#[tauri::command]
pub async fn save_export(
    window: WebviewWindow,
    app: AppHandle,
    state: State<'_, DesktopState>,
    request: tauri::ipc::Request<'_>,
) -> Result<(), String> {
    require_local(&window)?;
    let tauri::ipc::InvokeBody::Raw(body) = request.body() else {
        return Err("导出内容格式无效。".into());
    };
    if body.len() > 100 * 1024 * 1024 {
        return Err("导出内容超过 100 MB 上限。".into());
    }
    let path = request
        .headers()
        .get("x-cairn-export-name")
        .and_then(|value| value.to_str().ok())
        .and_then(crate::protocol::percent_decode)
        .ok_or_else(|| "导出名称无效。".to_string())?;
    let body = body.clone();
    let (_guard, epoch) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    drop(_guard);
    let name = export_file_name(&path);
    let target = app
        .dialog()
        .file()
        .set_file_name(&name)
        .blocking_save_file()
        .ok_or_else(|| "已取消导出。".to_string())?
        .into_path()
        .map_err(|error| error.to_string())?;
    let (_guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    state
        .require_access_epoch(epoch)
        .map_err(|e| e.to_string())?;
    std::fs::write(&target, body).map_err(|error| error.to_string())
}

async fn queue_local_write(
    state: &DesktopState,
    epoch: u64,
    path: &str,
    headers: HashMap<String, String>,
    body: &[u8],
) -> crate::Result<ApiPayload> {
    let (mut guard, _) = state.authorized_session_lock().await?;
    state.require_access_epoch(epoch)?;
    queue_file_in_session(state, require_session(&mut guard)?, path, headers, body)
}

fn queue_file_in_session(
    state: &DesktopState,
    session: &mut Session,
    path: &str,
    headers: HashMap<String, String>,
    body: &[u8],
) -> crate::Result<ApiPayload> {
    let (workspace, segments) = parse_file_path(path)
        .ok_or_else(|| AppError::Validation("只能离线保存知识文档。".into()))?;
    if !sync::offline_readable_workspace(
        &session.connection,
        &workspace,
        state.policy().offline_lease_days,
    )? {
        return Err(AppError::LeaseExpired);
    }
    let mut headers: HashMap<_, _> = filter_headers(headers).into_iter().collect();
    if let Some(tag) = headers.get_mut("if-match") {
        if let Some(node) = cache::resolve_path_node(&session.connection, &workspace, &segments)? {
            if let Some(revision) = local_revision_id(&session.connection, &workspace, &node, tag)?
            {
                if let Some(mapped) =
                    acknowledged_write_tag(&session.connection, &workspace, &node, &revision)?
                {
                    *tag = mapped;
                }
            }
        }
    }
    let mut payload = write_local(session, path, headers, body)?;
    if (200..300).contains(&payload.status) {
        payload.response_source = ResponseSource::QueuedLocalWrite;
        state.bump_cache_generation();
        state.bump_summary_version();
    }
    Ok(payload)
}

/// 离线写入核心：把界面发出的 `PUT /v1/workspaces/{id}/files/{path}` 落到本地
/// outbox，联网后由同步引擎按序写回。请求与响应形状与在线一致，前端无需分支（§7.2）。
pub fn write_local(
    session: &mut Session,
    path: &str,
    headers: HashMap<String, String>,
    body: &[u8],
) -> std::result::Result<ApiPayload, AppError> {
    let (workspace_id, segments) = parse_file_path(path)
        .ok_or_else(|| AppError::Validation("只能离线保存工作空间内的文件。".into()))?;
    let name = segments
        .last()
        .cloned()
        .ok_or_else(|| AppError::Validation("文件名为空。".into()))?;
    let parent_segments = &segments[..segments.len() - 1];
    let filtered = filter_headers(headers);
    let if_match = filtered
        .iter()
        .find(|(name, _)| name == "if-match")
        .map(|(_, value)| value.clone());
    let content_type = filtered
        .iter()
        .find(|(name, _)| name == "content-type")
        .map(|(_, value)| value.to_ascii_lowercase())
        .unwrap_or_default();

    let existing = cache::resolve_path_node(&session.connection, &workspace_id, &segments)?;
    let parent_id = cache::resolve_path_node(&session.connection, &workspace_id, parent_segments)?;

    let node_id = match (existing, if_match) {
        (Some(node_id), Some(if_match)) => {
            // 替换已存在节点：按节点 ID + ETag CAS 校验写入，避免过期 ETag 默默覆盖。
            let kind: i64 = session.connection.query_row(
                "SELECT kind FROM nodes WHERE id=?1 AND deleted_at IS NULL",
                rusqlite::params![node_id],
                |row| row.get(0),
            )?;
            if !(1..=3).contains(&kind) {
                return Err(AppError::Validation(
                    "该节点类型不支持离线正文写入。".into(),
                ));
            }
            match OutboxEngine::new(&mut session.connection, &session.store).save_file_with_cas(
                &workspace_id,
                Some(&node_id),
                None,
                &name,
                kind,
                body,
                Some(&if_match),
            )? {
                crate::outbox::LocalSaveOutcome::Saved { .. } => node_id,
                crate::outbox::LocalSaveOutcome::CasConflict {
                    current_revision_id,
                } => {
                    return revision_conflict(current_revision_id, ResponseSource::LocalPending);
                }
            }
        }
        (Some(_), None) => return Err(AppError::Conflict("同一目录已有同名文件。".into())),
        (None, Some(_)) => {
            return Err(AppError::Conflict(
                "本地没有该文件的基线版本，请重新同步。".into(),
            ))
        }
        (None, None) => {
            let kind = kind_for_content_type(&content_type)
                .ok_or_else(|| AppError::Validation("不支持的离线文件类型。".into()))?;
            let parent =
                parent_id.ok_or_else(|| AppError::Validation("目标目录不在本地缓存中。".into()))?;
            let id = filtered
                .iter()
                .find(|(key, _)| key == "x-client-node-id")
                .map(|(_, id)| uuid::Uuid::parse_str(id))
                .transpose()
                .map_err(|_| AppError::Validation("无效的文件标识。".into()))?
                .unwrap_or_else(uuid::Uuid::now_v7);
            OutboxEngine::new(&mut session.connection, &session.store).create_file_with_id(
                &workspace_id,
                &parent,
                &name,
                kind,
                body,
                id,
            )?
        }
    };

    let revision_id: Option<String> = session.connection.query_row(
        "SELECT current_revision_id FROM nodes WHERE id=?1",
        rusqlite::params![node_id],
        |row| row.get(0),
    )?;
    let etag = revision_id
        .as_deref()
        .map(|value| format!("\"{}\"", value.replace('-', "")))
        .unwrap_or_default();
    let mut response_headers = HashMap::new();
    if !etag.is_empty() {
        response_headers.insert("etag".to_string(), etag);
    }
    let body = serde_json::json!({
        "id": node_id,
        "revisionId": revision_id,
        "treeVersion": 0,
        "pendingSync": true,
    });
    Ok(ApiPayload {
        status: 200,
        response_source: ResponseSource::LocalPending,
        headers: response_headers,
        body: serde_json::to_vec(&body)?,
    })
}

fn revision_conflict(
    current_revision_id: Option<String>,
    response_source: ResponseSource,
) -> crate::Result<ApiPayload> {
    let mut headers = HashMap::from([("content-type".into(), "application/json".into())]);
    if let Some(revision) = &current_revision_id {
        headers.insert("etag".into(), format!("\"{}\"", revision.replace('-', "")));
    }
    Ok(ApiPayload {
        status: 412,
        response_source,
        headers,
        body: serde_json::to_vec(&serde_json::json!({
            "error": "revision_conflict",
            "currentRevisionId": current_revision_id,
        }))?,
    })
}

fn kind_for_content_type(content_type: &str) -> Option<i64> {
    let value = content_type.split(';').next().unwrap_or_default().trim();
    match value {
        "text/markdown" => Some(1),
        "text/html" => Some(2),
        value if value.starts_with("image/") => Some(3),
        _ => None,
    }
}

/// 只接受 `/v1/workspaces/{workspaceId}/files/{path...}`。
pub fn parse_file_path(path: &str) -> Option<(String, Vec<String>)> {
    let route = path.split('?').next().unwrap_or(path);
    let segments: Vec<&str> = route.split('/').filter(|value| !value.is_empty()).collect();
    if segments.len() < 5 || segments[0] != "v1" || segments[1] != "workspaces" {
        return None;
    }
    if segments[3] != "files" || segments[2].is_empty() {
        return None;
    }
    let mut decoded = Vec::new();
    for value in &segments[4..] {
        let segment = crate::protocol::percent_decode(value)?;
        if segment.is_empty()
            || segment == "."
            || segment == ".."
            || segment.contains(['/', '\\'])
            || segment.chars().any(|c| c.is_control())
        {
            return None;
        }
        decoded.push(segment);
    }
    if decoded.is_empty() {
        return None;
    }
    Some((segments[2].to_string(), decoded))
}

#[derive(Debug, serde::Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct EditorBuffer {
    file_path: String,
    content: String,
    etag: String,
}

#[tauri::command]
pub async fn store_editor_buffer(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    instance_id: String,
    workspace_id: String,
    node_id: String,
    buffer: Option<EditorBuffer>,
) -> Result<(), String> {
    require_local(&window)?;
    let mut guard = state.session_lock().await;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    if instance_id.is_empty() || state.instance_id() != instance_id {
        return Err(AppError::InstanceMismatch.to_string());
    }
    let changed = store_buffer(session, &instance_id, &workspace_id, &node_id, buffer)
        .map_err(|e| e.to_string())?;
    if changed > 0 {
        state.bump_summary_version();
    }
    Ok(())
}

fn store_buffer(
    session: &Session,
    instance_id: &str,
    workspace_id: &str,
    node_id: &str,
    buffer: Option<EditorBuffer>,
) -> crate::Result<usize> {
    use rusqlite::params;
    if let Some(buffer) = buffer {
        validate_id_segment(workspace_id, "知识库")?;
        validate_id_segment(node_id, "节点")?;
        draft_path(&buffer.file_path)?;
        Ok(session.connection.execute(
            "INSERT INTO editor_buffers VALUES (?1,?2,?3,?4,?5,?6,?7)
             ON CONFLICT(instance_id,workspace_id,node_id) DO UPDATE SET
             file_path=excluded.file_path, content=excluded.content, etag=excluded.etag, updated_at=excluded.updated_at",
            params![instance_id, workspace_id, node_id, buffer.file_path, buffer.content, buffer.etag, sync::now_seconds_public()],
        )?)
    } else {
        Ok(session.connection.execute(
            "DELETE FROM editor_buffers WHERE instance_id=?1 AND workspace_id=?2 AND node_id=?3",
            params![instance_id, workspace_id, node_id],
        )?)
    }
}

#[tauri::command]
pub async fn read_editor_buffer(
    window: WebviewWindow,
    state: State<'_, DesktopState>,
    workspace_id: String,
    node_id: String,
) -> Result<Option<EditorBuffer>, String> {
    require_local(&window)?;
    let (mut guard, _) = state
        .authorized_session_lock()
        .await
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    session.connection.query_row(
        "SELECT file_path,content,etag FROM editor_buffers WHERE instance_id=?1 AND workspace_id=?2 AND node_id=?3",
        rusqlite::params![state.instance_id(), workspace_id, node_id],
        |row| Ok(EditorBuffer { file_path: row.get(0)?, content: row.get(1)?, etag: row.get(2)? }),
    ).optional().map_err(|e| e.to_string())
}

fn draft_path(path: &str) -> crate::Result<Vec<String>> {
    let segments: Vec<_> = path.split('/').map(str::to_owned).collect();
    if segments.len() > 64
        || segments
            .iter()
            .any(|part| !crate::path_rules::valid_name(part))
    {
        return Err(AppError::Validation("无法表示文件路径。".into()));
    }
    Ok(segments)
}

/// 一份待导出的本地草稿：目标相对路径与当前正文。
pub struct LocalDraft {
    pub workspace_name: String,
    pub segments: Vec<String>,
    pub bytes: Vec<u8>,
}

/// 收集某个工作空间里尚未写回服务端的正文（§7.5）。
/// 权限被撤销后缓存读与资产协议都会拒绝该空间，这是用户取回草稿的唯一通道。
pub fn gather_drafts(
    session: &Session,
    workspace_id: &str,
) -> std::result::Result<Vec<LocalDraft>, AppError> {
    let conn = &session.connection;
    let workspace_name: String = conn
        .query_row(
            "SELECT name FROM workspaces WHERE id=?1",
            [workspace_id],
            |row| row.get(0),
        )
        .optional()?
        .unwrap_or_else(|| workspace_id.to_owned());
    let mut blobs = conn.prepare(
        "SELECT o.node_id,
             CASE WHEN json_valid(o.payload_json) AND json_extract(o.payload_json,'$.localRevisionId') IS NOT NULL
                   AND NOT EXISTS (
                       SELECT 1 FROM revisions r WHERE r.id=json_extract(o.payload_json,'$.localRevisionId')
                         AND r.node_id=o.node_id AND r.workspace_id=o.workspace_id
                   ) THEN NULL ELSE o.payload_sha256 END
         FROM outbox o
         WHERE o.workspace_id=?1 AND o.state<>'done'
           AND (o.payload_sha256 IS NOT NULL OR o.op_type IN ('create_file','update_file'))
         UNION SELECT node_id, local_sha256 FROM conflicts
         WHERE workspace_id=?1 AND resolved_at IS NULL AND local_sha256 IS NOT NULL
         UNION SELECT d.node_id, d.content_sha256 FROM drafts d LEFT JOIN nodes n ON n.id=d.node_id
         WHERE COALESCE(n.workspace_id,'')=?1
         UNION SELECT n.id, r.sha256 FROM nodes n LEFT JOIN revisions r
           ON r.id=n.current_revision_id AND r.node_id=n.id AND r.workspace_id=n.workspace_id
         WHERE n.workspace_id=?1 AND n.kind<>0 AND n.current_revision_id IS NOT NULL
           AND (n.current_revision_id IS NOT n.server_revision_id)
           AND (r.source IS NULL OR r.source<>'server')",
    )?;
    let mut drafts = Vec::new();
    let mut errors = Vec::new();
    for row in blobs.query_map([workspace_id], |row| {
        Ok((
            row.get::<_, Option<String>>(0)?,
            row.get::<_, Option<String>>(1)?,
        ))
    })? {
        let (node, hash) = row?;
        let id = node.as_deref().unwrap_or("未知节点");
        let result = (|| -> crate::Result<LocalDraft> {
            let hash =
                hash.ok_or_else(|| AppError::Validation("缺少正文版本或文件内容。".into()))?;
            let segments = export_segments(conn, workspace_id, id)?;
            let bytes = session
                .store
                .get(&hash)
                .map_err(|_| AppError::Validation("无法读取草稿内容。".into()))?;
            Ok(LocalDraft {
                workspace_name: workspace_name.clone(),
                segments,
                bytes,
            })
        })();
        match result {
            Ok(draft) => drafts.push(draft),
            Err(error) => errors.push(format!("{workspace_id}/{id}: {error}")),
        }
    }
    let mut buffers = conn.prepare(
        "SELECT file_path,content FROM editor_buffers WHERE workspace_id=?1 ORDER BY updated_at",
    )?;
    for row in buffers.query_map([workspace_id], |row| {
        Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
    })? {
        let (path, content) = row?;
        match draft_path(&path) {
            Ok(segments) => drafts.push(LocalDraft {
                workspace_name: workspace_name.clone(),
                segments,
                bytes: content.into_bytes(),
            }),
            Err(error) => errors.push(format!("{workspace_id}/{path}: {error}")),
        }
    }
    if errors.is_empty() {
        Ok(drafts)
    } else {
        Err(AppError::Validation(format!(
            "草稿导出不完整：{}",
            errors.join("；")
        )))
    }
}

/// 导出用路径：与 `outbox::node_path` 不同，这里**不因节点或祖先已被远程删除而截断**。
/// 服务器删掉文件夹后整棵子树都被标删除，而子孙的草稿仍在，截断会丢层级甚至导出失败。
fn export_segments(
    connection: &rusqlite::Connection,
    workspace_id: &str,
    node_id: &str,
) -> std::result::Result<Vec<String>, AppError> {
    let mut names = Vec::new();
    let mut current = Some(node_id.to_string());
    let mut visited = std::collections::HashSet::new();
    while let Some(id) = current {
        if !visited.insert(id.clone()) || names.len() > 64 {
            return Err(AppError::Validation("节点路径形成环或过深。".into()));
        }
        let row: Option<(String, Option<String>)> = connection
            .query_row(
                "SELECT name, parent_id FROM nodes WHERE id=?1 AND workspace_id=?2",
                rusqlite::params![id, workspace_id],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()?;
        let Some((name, parent)) = row else {
            return Err(AppError::Validation("缺少草稿节点或上级目录。".into()));
        };
        if parent.is_none() && !name.is_empty() {
            return Err(AppError::Validation("缺少知识库根目录。".into()));
        }
        // 根节点（parent 为空）不参与文件路径。
        if parent.is_some() {
            if !crate::path_rules::valid_name(&name) {
                return Err(AppError::Validation("无法表示文件路径。".into()));
            }
            names.push(name);
        }
        current = parent;
    }
    names.reverse();
    if names.is_empty() {
        return Err(AppError::Validation("草稿缺少文件名。".into()));
    }
    Ok(names)
}

fn write_drafts_to_folder(
    drafts: &[LocalDraft],
    folder: &std::path::Path,
) -> std::result::Result<usize, String> {
    let mut exported = 0usize;
    for draft in drafts {
        let mut target = folder.join(safe_directory(&draft.workspace_name));
        for segment in &draft.segments {
            target.push(segment);
        }
        if let Some(parent) = target.parent() {
            std::fs::create_dir_all(parent).map_err(|error| error.to_string())?;
        }
        // 绝不截断所选目录里已有的文件：重复导出或选到有内容的目录时改名。
        write_new_file(target, &draft.bytes).map_err(|error| error.to_string())?;
        exported += 1;
    }
    Ok(exported)
}

/// 把未写回的草稿导出到用户选择的目录，保持空间内的相对路径（§7.5）。
#[tauri::command]
pub async fn export_drafts(
    window: WebviewWindow,
    app: AppHandle,
    state: State<'_, DesktopState>,
    workspace_id: String,
) -> Result<usize, String> {
    require_local(&window)?;
    // 先取出内容再弹对话框：文件对话框是阻塞调用，不应持有会话锁。
    let (drafts, epoch) = {
        let epoch = state.current_sync_epoch();
        let mut guard = state.session_lock().await;
        let session = require_session(&mut guard).map_err(|e| e.to_string())?;
        (
            gather_drafts(session, &workspace_id).map_err(|e| e.to_string())?,
            epoch,
        )
    };
    if drafts.is_empty() {
        // 没有草稿不是错误：前端按返回 0 给出提示（§7.5）。
        return Ok(0);
    }
    let folder = app
        .dialog()
        .file()
        .blocking_pick_folder()
        .ok_or_else(|| "已取消导出。".to_string())?
        .into_path()
        .map_err(|error| error.to_string())?;
    let _guard = state.session_lock().await;
    state
        .require_access_epoch(epoch)
        .map_err(|e| e.to_string())?;
    write_drafts_to_folder(&drafts, &folder)
}

/// 退出或切换服务器前一次性导出全部工作空间的未同步草稿与冲突副本。
#[tauri::command]
pub async fn export_all_unsynced_drafts(
    window: WebviewWindow,
    app: AppHandle,
    state: State<'_, DesktopState>,
) -> Result<usize, String> {
    require_local(&window)?;
    let (drafts, snapshot, epoch) = {
        let epoch = state.current_sync_epoch();
        let mut guard = state.session_lock().await;
        let session = require_session(&mut guard).map_err(|e| e.to_string())?;
        let snapshot = state
            .session_unsynced_summary(session)
            .map_err(|e| e.to_string())?;
        let mut all = Vec::new();
        let mut errors = Vec::new();
        for workspace in &snapshot.workspaces {
            match gather_drafts(session, &workspace.workspace_id) {
                Ok(items) => all.extend(items),
                Err(error) => errors.push(error.to_string()),
            }
        }
        if !errors.is_empty() {
            return Err(errors.join("；"));
        }
        (all, snapshot, epoch)
    };
    if drafts.is_empty() {
        return if snapshot.has_unsynced {
            Err("草稿导出不完整：未同步项目没有可导出的文件。".into())
        } else {
            Ok(0)
        };
    }
    let folder = app
        .dialog()
        .file()
        .blocking_pick_folder()
        .ok_or_else(|| "已取消导出。".to_string())?
        .into_path()
        .map_err(|error| error.to_string())?;
    let mut guard = state.session_lock().await;
    state
        .require_access_epoch(epoch)
        .map_err(|e| e.to_string())?;
    let session = require_session(&mut guard).map_err(|e| e.to_string())?;
    let current = state
        .session_unsynced_summary(session)
        .map_err(|e| e.to_string())?;
    if current.summary_version != snapshot.summary_version {
        return Err(format!(
            "未同步修改摘要已更新（summary={}）。",
            current.summary_version
        ));
    }
    write_drafts_to_folder(&drafts, &folder)
}

/// 把一份完整内容原子地发布到导出目录，绝不覆盖已有文件。
///
/// 内容先写进同目录的短随机临时文件（`tempfile` 生成，长度与目标名无关），
/// 再 `persist_noclobber` 到候选名：目标已存在时**原子失败**并退还临时文件，
/// 于是「先检查再写」的 TOCTOU 窗口消失，导出名下也只会出现完整内容。
/// 临时文件的创建与清理都由 `tempfile` 负责，不需要我们按路径删除任何东西。
fn write_new_file(target: std::path::PathBuf, bytes: &[u8]) -> std::io::Result<std::path::PathBuf> {
    write_new_file_with(target, |file| file.write_all(bytes))
}

/// 写入动作抽成参数，便于测试「写一半失败」的分支。
fn write_new_file_with<F>(
    target: std::path::PathBuf,
    mut write: F,
) -> std::io::Result<std::path::PathBuf>
where
    F: FnMut(&mut std::fs::File) -> std::io::Result<()>,
{
    let stem = target
        .file_stem()
        .map(|value| value.to_string_lossy().into_owned())
        .filter(|value| !value.is_empty())
        .unwrap_or_else(|| "导出".into());
    let extension = target
        .extension()
        .map(|value| value.to_string_lossy().into_owned());
    let with_suffix = |suffix: &str| match &extension {
        Some(extension) => format!("{stem}（{suffix}）.{extension}"),
        None => format!("{stem}（{suffix}）"),
    };
    // 临时文件与目标同目录（`tempfile` 保证唯一且长度固定，不受目标名长度影响）。
    let directory = target
        .parent()
        .ok_or_else(|| std::io::Error::new(std::io::ErrorKind::InvalidInput, "导出目录无效"))?;
    let mut holder = tempfile::Builder::new()
        .prefix(".cairn-export-")
        .suffix(".part")
        .tempfile_in(directory)?;
    // 所有失败分支都用 keep() 保留临时文件，而不是让 Drop 去删：
    // 任何「按路径删除」在并发场景下都可能删掉别人刚替换进来的同名文件。
    // 残留物是名字明确的 `.cairn-export-*.part`，不会被误认为草稿。
    if let Err(error) = write(holder.as_file_mut()) {
        return Err(abort_export(error, keep_temp(holder)));
    }
    // 落盘失败必须暴露：否则会「报成功但草稿不可靠」。
    if let Err(error) = holder.as_file().sync_all() {
        return Err(abort_export(error, keep_temp(holder)));
    }

    let mut candidates = Vec::with_capacity(1000);
    candidates.push(target.clone());
    for index in 2..1000u32 {
        candidates.push(target.with_file_name(with_suffix(&index.to_string())));
    }
    // 极端情况下用一个必然唯一的名字，仍然不覆盖。
    let nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|value| value.as_nanos())
        .unwrap_or(0);
    candidates.push(target.with_file_name(with_suffix(&nanos.to_string())));

    for candidate in candidates {
        match holder.persist_noclobber(&candidate) {
            Ok(_) => return Ok(candidate),
            Err(error) if error.error.kind() == std::io::ErrorKind::AlreadyExists => {
                // 目标已被占用：取回临时文件，换下一个候选名继续。
                holder = error.file;
            }
            // 其它错误（权限、路径过长等）如实报出，不掩盖成「名字冲突」。
            Err(error) => return Err(abort_export(error.error, keep_temp(error.file))),
        }
    }
    Err(abort_export(
        std::io::Error::new(
            std::io::ErrorKind::AlreadyExists,
            "导出目录里同名文件过多，无法生成新名字",
        ),
        keep_temp(holder),
    ))
}

/// 失败时保留临时文件并返回它的路径。
///
/// 不删除是刻意的：任何「按路径删除」在并发场景下都可能删掉别人刚替换进来的同名文件，
/// 所以连 `tempfile` 的析构清理也不能让它发生——`keep()` 失败时用 `forget` 跳过析构，
/// 宁可留一个 `.part` 也不删。残留物名字明确，不会被误认为导出的草稿。
fn keep_temp(holder: tempfile::NamedTempFile) -> Option<std::path::PathBuf> {
    match holder.keep() {
        Ok((_file, path)) => Some(path),
        Err(error) => {
            // keep 失败时 PersistError 仍持有文件，析构会按路径删除；先取路径再跳过析构。
            let temp_path = error.file.into_temp_path();
            let path = temp_path.to_path_buf();
            std::mem::forget(temp_path);
            Some(path)
        }
    }
}

/// 把「残留了什么、在哪里」拼进错误信息：应用没有 tracing 订阅者，
/// 只写日志用户看不到，而残留文件里可能就是他的草稿内容。
fn abort_export(error: std::io::Error, kept: Option<std::path::PathBuf>) -> std::io::Error {
    match kept {
        Some(path) => std::io::Error::new(
            error.kind(),
            format!("{error}；导出已中止，未完成的内容保留在 {}", path.display()),
        ),
        None => error,
    }
}

/// 空间名不能直接当目录名：替换路径分隔符与保留字符。
fn safe_directory(name: &str) -> String {
    let cleaned: String = name
        .chars()
        .map(|value| {
            if matches!(value, '/' | '\\' | ':' | '*' | '?' | '"' | '<' | '>' | '|')
                || value.is_control()
            {
                '_'
            } else {
                value
            }
        })
        .collect();
    let trimmed = cleaned.trim().trim_matches('.');
    if trimmed.is_empty() {
        "本地草稿".into()
    } else {
        trimmed.to_string()
    }
}

/// 应用启动后的后台调度：启动即同步一次，之后每 5 分钟一次（§7.7）。
pub fn spawn_sync_loop(app: AppHandle) {
    tauri::async_runtime::spawn(async move {
        loop {
            sync_all_once(&app).await;
            tokio::time::sleep(std::time::Duration::from_secs(
                if app.state::<DesktopState>().desktop_access_status().await
                    == DesktopAccessStatus::Online
                {
                    300
                } else {
                    15
                },
            ))
            .await;
        }
    });
}

/// 登录成功后立即触发一次同步，避免等满一个调度周期。
pub fn spawn_initial_sync(app: AppHandle) {
    tauri::async_runtime::spawn(async move {
        sync_all_once(&app).await;
    });
}

async fn sync_all_locked(
    state: &DesktopState,
    epoch: u64,
    client: &ApiClient,
    token: &str,
    policy: &crate::security::DesktopPolicy,
    observe: &(dyn Fn(&[crate::events::RevisionSynced]) + Sync),
) -> Option<crate::Result<engine::SyncReport>> {
    let _sync_guard = state.sync_run_lock().await;
    if state.current_sync_epoch() != epoch {
        return None;
    }
    {
        let mut guard = state.session_lock().await;
        if state.current_sync_epoch() != epoch {
            return None;
        }
        let session = guard.as_mut()?;
        prepare_sync_outbox(state, session);
    }
    let result = engine::sync_all_with_state(state, epoch, client, token, policy, observe).await;
    note_sync_mutations(state, &result);
    Some(match result {
        Ok(value) => Ok(value),
        Err(AppError::AuthRequired) => Ok(engine::SyncReport {
            auth_required: true,
            ..Default::default()
        }),
        Err(error) => Err(error),
    })
}

async fn sync_all_once(app: &AppHandle) {
    let state = app.state::<DesktopState>();
    let verification = state.verify_online_access().await;
    let _ = app.emit("desktop:access", state.desktop_access_status().await);
    let Ok(epoch) = verification else {
        return;
    };
    let Ok(auth) = state.auth().await else {
        return;
    };
    let client = state.authenticated_api_client(&auth, epoch);
    let Ok(token) = auth.access_token().await else {
        return;
    };
    if state.current_sync_epoch() != epoch {
        return;
    }
    let policy = state.policy();
    let observe = |items: &[crate::events::RevisionSynced]| events::emit_revisions(app, items);
    let Some(initial) = sync_all_locked(&state, epoch, &client, &token, &policy, &observe).await
    else {
        return;
    };
    let final_result = match initial {
        Ok(mut report) if report.auth_required => match auth.force_refresh(&token).await {
            Ok(fresh_token) => {
                let Some(retry) =
                    sync_all_locked(&state, epoch, &client, &fresh_token, &policy, &observe).await
                else {
                    return;
                };
                match retry {
                    Ok(value) => {
                        report.auth_required = false;
                        report.merge(value);
                        Ok(report)
                    }
                    Err(error) => Err(error),
                }
            }
            Err(AppError::AuthRequired) => Ok(report),
            Err(error) => {
                tracing::warn!("scheduled sync refresh temporarily unavailable: {error}");
                report.auth_required = false;
                Ok(report)
            }
        },
        other => other,
    };
    if state.current_sync_epoch() != epoch {
        return;
    }
    match final_result {
        Ok(report) => {
            if report.auth_required {
                state.mark_revoked(epoch).await;
                let _ = app.emit("desktop:access", state.desktop_access_status().await);
                events::emit_auth_required(app);
            }
            events::emit_sync_state(
                app,
                SyncStateEvent {
                    workspace_id: None,
                    phase: "scheduled".into(),
                    pending_ops: 0,
                    conflicts: report.conflicts as i64,
                    online_only: report.online_only as i64,
                    message: report
                        .quota_exceeded
                        .then(|| "本地离线缓存已超出策略配额上限，超出部分仅保持在线访问。".into()),
                },
            );
        }
        Err(error) => {
            if matches!(error, AppError::NetworkOffline) {
                state.mark_offline(epoch);
                let _ = app.emit("desktop:access", state.desktop_access_status().await);
            }
            tracing::warn!("scheduled sync failed: {error}");
        }
    }
}

#[cfg(test)]
#[path = "live_recovery_test.rs"]
mod live_recovery_test;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn update_download_requires_the_catalog_session() {
        let session = UpdateSession {
            server: "https://one.example/".into(),
            instance_id: "first".into(),
            access_epoch: 4,
        };
        let server = Url::parse(&session.server).unwrap();
        assert!(session.validate(&server, "first", 4).is_ok());
        assert!(session
            .validate(&Url::parse("https://two.example/").unwrap(), "first", 4)
            .is_err());
        assert!(session.validate(&server, "second", 4).is_err());
        assert!(session.validate(&server, "first", 5).is_err());
    }

    #[test]
    fn project_reads_and_network_only_pickers_always_use_the_server() {
        for path in [
            "/v1/projects",
            "/v1/projects/tree",
            "/v1/tasks/from-document-targets?workspaceId=x",
            "/v1/users/me/preferences/tasks-list",
            "/v1/public/downloads",
            "/v1/public/downloads?check=1",
        ] {
            assert!(!allows_cached_response(path, false));
        }
        let files = "/v1/workspaces/id/files/tree";
        assert!(allows_cached_response(files, false));
        assert!(!allows_cached_response(files, true));
        for (source, expected) in [
            (ResponseSource::Network, "network"),
            (ResponseSource::LocalPending, "localPending"),
        ] {
            let payload = ApiPayload {
                status: 200,
                headers: HashMap::new(),
                body: br#"{"id":"n-existing","revisionId":"rev-v2","treeVersion":2,"contentType":"text/markdown"}"#.to_vec(),
                response_source: source,
            };
            assert_eq!(
                serde_json::to_value(payload).unwrap()["responseSource"],
                expected
            );
        }
    }

    #[test]
    fn id_segments_reject_percent_encoding_and_path_breakout() {
        for value in [
            "",
            "..",
            "%2e%2e%2f",
            "%5c",
            "%00",
            "a/b",
            "a\\b",
            "a?b",
            "a#b",
            "a%b",
        ] {
            assert!(validate_id_segment(value, "节点").is_err(), "{value}");
        }
        for value in ["n-1", "0123456789abcdef0123456789abcdef", "知识库"] {
            assert!(validate_id_segment(value, "节点").is_ok(), "{value}");
        }
    }

    #[test]
    fn desktop_version_matches_all_package_metadata() {
        let manifest = std::path::Path::new(env!("CARGO_MANIFEST_DIR"));
        let read = |name| std::fs::read_to_string(manifest.join(name)).unwrap();
        let cargo = read("Cargo.toml");
        let lock = read("Cargo.lock");
        let version = DESKTOP_VERSION;
        assert_eq!(version, "0.1.0-rc.3");
        assert_eq!(env!("CARGO_PKG_VERSION"), version);
        assert!(cargo.contains(&format!("version = \"{version}\"")));
        assert!(read("../../cli/Cargo.toml").contains(&format!("version = \"{version}\"")));
        assert!(lock.contains(&format!(
            "name = \"cairn-desktop\"\nversion = \"{version}\""
        )));
        for path in ["../package.json", "tauri.conf.json"] {
            let package: serde_json::Value = serde_json::from_str(&read(path)).unwrap();
            assert_eq!(package["version"], version, "{path}");
        }
        let tauri: serde_json::Value = serde_json::from_str(&read("tauri.conf.json")).unwrap();
        let csp = tauri["app"]["security"]["csp"].as_str().unwrap();
        assert!(
            csp.contains("cairn-asset://localhost cairn-asset://ws http://cairn-asset.localhost")
        );
        assert!(csp.contains("object-src 'none'"));
    }

    #[test]
    fn desktop_app_info_maps_supported_platforms_and_version() {
        assert_eq!(desktop_platform_for("windows", "x86_64"), "windows-x64");
        assert_eq!(desktop_platform_for("macos", "aarch64"), "macos-arm64");
        assert_eq!(desktop_platform_for("macos", "x86_64"), "macos-x64");
        assert_eq!(desktop_platform_for("linux", "x86_64"), "linux-x64");
        assert_eq!(desktop_platform_for("linux", "aarch64"), "linux-arm64");
        assert_eq!(desktop_platform_for("freebsd", "x86_64"), "unknown");

        let info = DesktopAppInfo {
            version: DESKTOP_VERSION.to_string(),
            platform: current_desktop_platform().to_string(),
        };
        let serialized = serde_json::to_value(&info).unwrap();
        let bundle: serde_json::Value =
            serde_json::from_str(include_str!("../tauri.conf.json")).unwrap();
        assert_eq!(serialized["version"], bundle["version"]);
        assert_eq!(serialized["version"], "0.1.0-rc.3");
        assert_eq!(serialized["platform"], current_desktop_platform());
    }

    #[test]
    fn only_local_window_labels_are_trusted() {
        assert!(label_allowed("workbench"));
        assert!(label_allowed("setup"));
        assert!(!label_allowed("site-1"));
        assert!(!label_allowed(""));
    }

    #[test]
    fn hop_by_hop_and_credential_headers_are_dropped() {
        let mut input = HashMap::new();
        input.insert("Content-Type".into(), "text/markdown".into());
        input.insert("If-Match".into(), "W/\"r1\"".into());
        input.insert("X-Expected-Revision".into(), "r1".into());
        input.insert("Authorization".into(), "Bearer stolen".into());
        input.insert("Cookie".into(), "a=b".into());
        input.insert("Host".into(), "evil.example".into());
        input.insert("X-Injected".into(), "1".into());
        let kept = filter_headers(input);
        let names: Vec<String> = kept.iter().map(|(name, _)| name.clone()).collect();
        assert!(names.contains(&"content-type".to_string()));
        assert!(names.contains(&"if-match".to_string()));
        assert!(names.contains(&"x-expected-revision".to_string()));
        assert!(!names.iter().any(|name| name == "authorization"));
        assert!(!names.iter().any(|name| name == "cookie"));
        assert!(!names.iter().any(|name| name == "host"));
        assert!(!names.iter().any(|name| name == "x-injected"));
    }

    #[test]
    fn command_idempotency_and_moderation_headers_pass_through() {
        let mut input = HashMap::new();
        input.insert(
            "X-Client-Request-Id".into(),
            "0f1c2d3e-0000-4000-8000-000000000001".into(),
        );
        input.insert(
            "X-Client-Comment-Id".into(),
            "0f1c2d3e-0000-4000-8000-000000000000".into(),
        );
        input.insert("X-Moderation-Confirmed".into(), "true".into());
        let kept = filter_headers(input);
        let names: Vec<String> = kept.iter().map(|(name, _)| name.clone()).collect();
        assert!(names.contains(&"x-client-request-id".to_string()));
        assert!(names.contains(&"x-client-comment-id".to_string()));
        assert!(names.contains(&"x-moderation-confirmed".to_string()));
    }

    #[test]
    fn header_values_cannot_smuggle_newlines() {
        let mut input = HashMap::new();
        input.insert("Accept".into(), "application/json\r\nX-Evil: 1".into());
        assert!(filter_headers(input).is_empty());
    }

    #[test]
    fn methods_are_restricted() {
        for method in ["GET", "post", "Put", "PATCH", "delete", "HEAD"] {
            assert!(parse_method(method).is_ok(), "{method}");
        }
        for method in ["TRACE", "CONNECT", "OPTIONS", ""] {
            assert!(parse_method(method).is_err(), "{method}");
        }
    }

    #[test]
    fn external_urls_must_be_http_or_https() {
        assert!(validate_external_url("https://work.example.com/s/1").is_ok());
        for bad in [
            "file:///C:/Windows/win.ini",
            "javascript:alert(1)",
            "ms-settings:privacy",
            "https://user:pw@work.example.com/",
            "not a url",
        ] {
            assert!(validate_external_url(bad).is_err(), "{bad}");
        }
    }

    #[test]
    fn export_name_is_stripped_to_a_basename() {
        assert_eq!(export_file_name("C:/Users/me/a.md"), "a.md");
        assert_eq!(export_file_name("../../etc/passwd"), "passwd");
        assert_eq!(export_file_name(""), "导出.txt");
        assert_eq!(export_file_name("   "), "导出.txt");
        assert_eq!(export_file_name(".."), "导出.txt");
    }

    fn offline_session() -> (tempfile::TempDir, crate::state::Session) {
        let dir = tempfile::tempdir().unwrap();
        let connection = crate::db::open(&dir.path().join("knowledge.db")).unwrap();
        connection
            .execute(
                "INSERT INTO workspaces (id,name,kind,role,sync_mode,local_state)
                 VALUES ('w1','个人空间',0,3,'full','synced')",
                [],
            )
            .unwrap();
        for (id, parent, name, kind) in [
            ("root", None::<&str>, "", 0),
            ("folder", Some("root"), "docs", 0),
        ] {
            connection
                .execute(
                    "INSERT INTO nodes (id,workspace_id,parent_id,name,normalized_name,kind)
                     VALUES (?1,'w1',?2,?3,?4,?5)",
                    rusqlite::params![
                        id,
                        parent,
                        name,
                        crate::path_rules::normalize_name(name),
                        kind
                    ],
                )
                .unwrap();
        }
        let store = crate::blob_store::BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let session = crate::state::Session {
            user_id: "u1".into(),
            display_name: "测试".into(),
            connection,
            store,
        };
        (dir, session)
    }

    #[test]
    fn conflict_destinations_use_the_real_root_id_without_duplicating_root() {
        let (_dir, session) = offline_session();
        let destinations = conflict_destinations(&session.connection, "w1");
        assert_eq!(destinations[0].name, "工作空间根目录");
        assert_eq!(
            destinations[0].node_id, "root",
            "根目录选项必须携带真实根节点 ID，不能是 null"
        );
        assert_eq!(
            destinations
                .iter()
                .filter(|destination| destination.node_id == "root")
                .count(),
            1,
            "根节点不得同时以子目录形式重复出现"
        );
        assert!(destinations
            .iter()
            .any(|destination| { destination.node_id == "folder" && destination.name == "docs" }));
    }

    #[test]
    fn offline_create_then_replace_queues_outbox_operations() {
        let (_dir, mut session) = offline_session();
        let body = "# 离线新建\n".as_bytes().to_vec();
        let mut headers = HashMap::new();
        headers.insert("Content-Type".into(), "text/markdown".into());
        headers.insert("If-None-Match".into(), "*".into());

        let created = write_local(
            &mut session,
            "/v1/workspaces/w1/files/docs/new.md",
            headers.clone(),
            &body,
        )
        .unwrap();
        assert_eq!(created.status, 200);
        let created_json: serde_json::Value = serde_json::from_slice(&created.body).unwrap();
        let node_id = created_json["id"].as_str().unwrap().to_string();
        assert_eq!(created_json["pendingSync"], true);
        assert!(created.headers.contains_key("etag"));

        // 再建同名文件：没有 If-Match 时必须按冲突拒绝，而不是覆盖。
        let duplicated = write_local(
            &mut session,
            "/v1/workspaces/w1/files/docs/new.md",
            headers.clone(),
            &body,
        );
        assert!(matches!(duplicated, Err(AppError::Conflict(_))));

        let mut replace_headers = HashMap::new();
        replace_headers.insert("Content-Type".into(), "text/markdown".into());
        replace_headers.insert("If-Match".into(), created.headers["etag"].clone());
        let replaced = write_local(
            &mut session,
            "/v1/workspaces/w1/files/docs/new.md",
            replace_headers,
            "改写后的正文".as_bytes(),
        )
        .unwrap();
        let replaced_json: serde_json::Value = serde_json::from_slice(&replaced.body).unwrap();
        assert_eq!(replaced_json["id"], node_id.as_str());

        let queued: i64 = session
            .connection
            .query_row(
                "SELECT COUNT(*) FROM outbox WHERE workspace_id='w1' AND state='pending'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        // 同一节点的「创建 + 替换」在 outbox 中合并为一次写回（§7.2 合并策略）。
        assert_eq!(queued, 1, "创建与替换应合并为一个待同步操作");
        let revision: String = session
            .connection
            .query_row(
                "SELECT current_revision_id FROM nodes WHERE id=?1",
                rusqlite::params![node_id],
                |row| row.get(0),
            )
            .unwrap();
        let sha: String = session
            .connection
            .query_row(
                "SELECT sha256 FROM revisions WHERE id=?1",
                rusqlite::params![revision],
                |row| row.get(0),
            )
            .unwrap();
        let bytes = session.store.get(&sha).unwrap();
        assert_eq!(
            bytes,
            "改写后的正文".as_bytes(),
            "队列里应是最后一次编辑的内容"
        );
    }

    #[test]
    fn offline_write_rejects_unknown_shapes() {
        let (_dir, mut session) = offline_session();
        let body = b"x".to_vec();
        let mut headers = HashMap::new();
        headers.insert("Content-Type".into(), "text/markdown".into());
        for bad in [
            "/v1/workspaces/w1/files/../evil.md",
            "/v1/workspaces/w1/files/nodes/x",
            "/v1/sites/s1",
            "/v1/workspaces/w1/files/docs/missing/../a.md",
        ] {
            if bad.contains("/nodes/") {
                // nodes 子资源不是文件路径，必须拒绝。
                assert!(
                    write_local(&mut session, bad, headers.clone(), &body).is_err(),
                    "{bad}"
                );
            } else {
                assert!(
                    write_local(&mut session, bad, headers.clone(), &body).is_err(),
                    "{bad}"
                );
            }
        }
        // 未缓存目录下的新文件不能凭空创建。
        assert!(write_local(
            &mut session,
            "/v1/workspaces/w1/files/unknown-dir/a.md",
            headers,
            &body
        )
        .is_err());
    }

    #[test]
    fn local_first_only_covers_affected_requests() {
        let (_dir, mut session) = offline_session();
        // 另建一个无关目录与文件，用来验证「不影响的内容仍以服务端为准」。
        for (id, parent, name, kind) in [
            ("other", Some("root"), "other", 0),
            ("keep", Some("folder"), "keep.md", 1),
        ] {
            session
                .connection
                .execute(
                    "INSERT INTO nodes (id,workspace_id,parent_id,name,normalized_name,kind)
                     VALUES (?1,'w1',?2,?3,?4,?5)",
                    rusqlite::params![
                        id,
                        parent,
                        name,
                        crate::path_rules::normalize_name(name),
                        kind
                    ],
                )
                .unwrap();
        }
        let mut headers = HashMap::new();
        headers.insert("Content-Type".into(), "text/markdown".into());
        headers.insert("If-None-Match".into(), "*".into());
        write_local(
            &mut session,
            "/v1/workspaces/w1/files/docs/new.md",
            headers,
            "# 草稿".as_bytes(),
        )
        .unwrap();

        let connection = &session.connection;
        let created: String = connection
            .query_row(
                "SELECT id FROM nodes WHERE workspace_id='w1' AND parent_id='folder'
                     AND name='new.md'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        let affected = |path: &str| {
            let (node, deep) =
                request_target(connection, "w1", path).unwrap_or_else(|| panic!("应能解析 {path}"));
            sync::pending_affects_node(connection, "w1", &node, deep).unwrap()
        };
        // 新文件自身、所在目录的树、以及根列表（docs 的 hasChildren 会变）。
        for path in [
            "/v1/workspaces/w1/files/docs/new.md".to_string(),
            format!("/v1/workspaces/w1/files/nodes/{created}"),
            "/v1/workspaces/w1/files/tree?parentId=folder".to_string(),
            "/v1/workspaces/w1/files/tree".to_string(),
        ] {
            assert!(affected(&path), "{path} 应本地优先");
        }
        // 未受影响的内容仍去服务端取，避免整个空间看到过期内容。
        for path in [
            "/v1/workspaces/w1/files/docs/keep.md",
            "/v1/workspaces/w1/files/nodes/docs",
            "/v1/workspaces/w1/files/tree?parentId=other",
        ] {
            assert!(!affected(path), "{path} 不应本地优先");
        }
        assert!(request_target(connection, "w1", "/v1/workspaces/w1/files/missing/x.md").is_none());
        assert!(request_target(connection, "w1", "/v1/workspaces").is_none());
    }

    #[test]
    fn drafts_can_be_gathered_for_export() {
        let (_dir, mut session) = offline_session();
        let mut headers = HashMap::new();
        headers.insert("Content-Type".into(), "text/markdown".into());
        headers.insert("If-None-Match".into(), "*".into());
        write_local(
            &mut session,
            "/v1/workspaces/w1/files/docs/draft.md",
            headers,
            "# 未写回".as_bytes(),
        )
        .unwrap();

        let drafts = gather_drafts(&session, "w1").unwrap();
        assert_eq!(drafts.len(), 1);
        assert_eq!(
            drafts[0].segments,
            vec!["docs".to_string(), "draft.md".to_string()]
        );
        assert_eq!(drafts[0].bytes, "# 未写回".as_bytes());
        assert_eq!(drafts[0].workspace_name, "个人空间");

        // 写回成功后不再算草稿。
        session
            .connection
            .execute_batch("UPDATE outbox SET state='done';
                UPDATE nodes SET server_revision_id=current_revision_id WHERE local_state='queued';")
            .unwrap();
        assert!(gather_drafts(&session, "w1").unwrap().is_empty());
    }

    #[test]
    fn incomplete_exports_identify_each_unreadable_or_unrepresentable_draft() {
        let (_temp, mut session) = offline_session();
        for name in ["good", "unreadable", "orphan"] {
            write_local(
                &mut session,
                &format!("/v1/workspaces/w1/files/docs/{name}.md"),
                HashMap::from([
                    ("If-None-Match".into(), "*".into()),
                    ("Content-Type".into(), "text/markdown".into()),
                ]),
                name.as_bytes(),
            )
            .unwrap();
        }
        let unreadable: (String, String) = session.connection.query_row(
            "SELECT n.id,o.payload_sha256 FROM nodes n JOIN outbox o ON o.node_id=n.id WHERE n.name='unreadable.md'",
            [], |row| Ok((row.get(0)?, row.get(1)?)),
        ).unwrap();
        assert!(session.store.remove(&unreadable.1).unwrap());
        session
            .connection
            .execute(
                "UPDATE nodes SET parent_id='missing' WHERE name='orphan.md'",
                [],
            )
            .unwrap();
        let orphan: String = session
            .connection
            .query_row("SELECT id FROM nodes WHERE name='orphan.md'", [], |row| {
                row.get(0)
            })
            .unwrap();
        let error = gather_drafts(&session, "w1").err().unwrap().to_string();
        assert!(error.contains("草稿导出不完整"), "{error}");
        assert!(
            error.contains(&unreadable.0) && error.contains(&orphan),
            "{error}"
        );
    }

    #[test]
    fn mounted_buffer_is_exported_with_or_without_an_older_queued_revision() {
        let (_temp, mut session) = offline_session();
        for with_pending in [false, true] {
            let node = if with_pending {
                let result = write_local(
                    &mut session,
                    "/v1/workspaces/w1/files/docs/doc.md",
                    HashMap::from([
                        ("If-None-Match".into(), "*".into()),
                        ("Content-Type".into(), "text/markdown".into()),
                    ]),
                    b"older queued",
                )
                .unwrap();
                serde_json::from_slice::<serde_json::Value>(&result.body).unwrap()["id"]
                    .as_str()
                    .unwrap()
                    .to_owned()
            } else {
                "mounted".into()
            };
            store_buffer(
                &session,
                "instance",
                "w1",
                &node,
                Some(EditorBuffer {
                    file_path: "docs/doc.md".into(),
                    content: "latest typing".into(),
                    etag: "base".into(),
                }),
            )
            .unwrap();
            let folder = tempfile::tempdir().unwrap();
            let drafts = gather_drafts(&session, "w1").unwrap();
            assert_eq!(
                write_drafts_to_folder(&drafts, folder.path()).unwrap(),
                1 + usize::from(with_pending)
            );
            assert!(drafts.iter().any(|draft| draft.bytes == b"latest typing"));
            assert_eq!(
                drafts.iter().any(|draft| draft.bytes == b"older queued"),
                with_pending
            );
            store_buffer(&session, "instance", "w1", &node, None).unwrap();
        }
    }

    #[test]
    fn drafts_survive_a_remotely_deleted_folder() {
        let (_dir, mut session) = offline_session();
        let mut headers = HashMap::new();
        headers.insert("Content-Type".into(), "text/markdown".into());
        headers.insert("If-None-Match".into(), "*".into());
        write_local(
            &mut session,
            "/v1/workspaces/w1/files/docs/draft.md",
            headers,
            "# 未写回".as_bytes(),
        )
        .unwrap();
        // 服务器删掉整个文件夹后整棵子树都会标删除，这恰恰是最需要导出草稿的场景。
        session
            .connection
            .execute("UPDATE nodes SET deleted_at='2026-11-09T00:00:00Z'", [])
            .unwrap();
        let drafts = gather_drafts(&session, "w1").unwrap();
        assert_eq!(drafts.len(), 1, "已删除子树里的草稿不能被丢掉");
        assert_eq!(
            drafts[0].segments,
            vec!["docs".to_string(), "draft.md".to_string()]
        );
    }

    #[test]
    fn a_failed_write_never_touches_the_target_name() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("a.md");
        let error = write_new_file_with(target.clone(), |file| {
            file.write_all("半截".as_bytes())?;
            Err(std::io::Error::other("磁盘满"))
        })
        .unwrap_err();
        // 失败发生在临时文件阶段：导出名不出现，错误信息把残留路径交给用户
        // （应用没有 tracing 订阅者，只写日志用户看不到）。
        assert!(error.to_string().starts_with("磁盘满"), "{error}");
        assert!(error.to_string().contains("未完成的内容保留在"), "{error}");
        assert!(!target.exists(), "内容不完整时不能在导出名下出现文件");
        // 临时文件被显式保留（keep），因为任何按路径删除都可能误删他人文件。
        let leftovers: Vec<String> = std::fs::read_dir(dir.path())
            .unwrap()
            .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
            .collect();
        assert_eq!(leftovers.len(), 1, "{leftovers:?}");
        assert!(leftovers[0].starts_with(".cairn-export-"), "{leftovers:?}");
        assert!(leftovers[0].ends_with(".part"), "{leftovers:?}");
        assert!(
            error.to_string().contains(&leftovers[0]),
            "错误信息要给出残留文件名：{error}"
        );
        // 重试直接占用原名，不会出现「后缀副本」。
        let written = write_new_file(target.clone(), "完整".as_bytes()).unwrap();
        assert_eq!(written.file_name().unwrap().to_string_lossy(), "a.md");
        assert_eq!(std::fs::read(&written).unwrap(), "完整".as_bytes());
    }

    #[test]
    fn existing_export_files_are_never_overwritten() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("a.md");
        std::fs::write(&target, "旧内容").unwrap();
        let written = write_new_file(target.clone(), "新内容".as_bytes()).unwrap();
        assert_eq!(written.file_name().unwrap().to_string_lossy(), "a（2）.md");
        assert_eq!(std::fs::read_to_string(&target).unwrap(), "旧内容");
        assert_eq!(std::fs::read_to_string(&written).unwrap(), "新内容");
        // 独占创建：第二次落盘不会覆盖第一次导出的内容。
        let again = write_new_file(target, "再一份".as_bytes()).unwrap();
        assert_eq!(again.file_name().unwrap().to_string_lossy(), "a（3）.md");
        assert_eq!(std::fs::read_to_string(&written).unwrap(), "新内容");
    }

    #[test]
    fn content_type_mapping_is_strict() {
        assert_eq!(kind_for_content_type("text/markdown"), Some(1));
        assert_eq!(kind_for_content_type("text/html; charset=utf-8"), Some(2));
        assert_eq!(kind_for_content_type("image/png"), Some(3));
        for bad in ["application/json", "text/plain", ""] {
            assert_eq!(kind_for_content_type(bad), None, "{bad}");
        }
    }

    #[test]
    fn workspace_is_parsed_from_request_path() {
        assert_eq!(
            workspace_from_path("/v1/workspaces/w1/files/docs/a.md").as_deref(),
            Some("w1")
        );
        assert_eq!(
            workspace_from_path("/v1/workspaces/w1/files/tree?parentId=n1").as_deref(),
            Some("w1")
        );
        assert_eq!(workspace_from_path("/v1/workspaces").as_deref(), None);
        assert_eq!(workspace_from_path("/v1/auth/me").as_deref(), None);
        assert_eq!(workspace_from_path("/connect/token").as_deref(), None);
    }

    #[test]
    fn write_local_rejects_stale_if_match_with_412_and_preserves_state() {
        let dir = tempfile::tempdir().unwrap();
        let connection = crate::db::open(&dir.path().join("knowledge.db")).unwrap();
        connection
            .execute(
                "INSERT INTO workspaces (id, name, kind, role, sync_mode, last_verified_at)
                 VALUES ('w1','个人',0,3,'full','1')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind,
                     tree_version, current_revision_id, server_revision_id, local_state)
                 VALUES ('n1','w1',NULL,'a.md','A.MD',1,2,'rev-current','rev-current','synced')",
                [],
            )
            .unwrap();
        let mut session = Session {
            user_id: "u1".into(),
            display_name: "U".into(),
            connection,
            store: crate::blob_store::BlobStore::new(dir.path().join("blobs"), None).unwrap(),
        };
        let mut stale_headers = HashMap::new();
        stale_headers.insert("Content-Type".into(), "text/markdown".into());
        stale_headers.insert("If-Match".into(), "\"rev-stale\"".into());

        let reply = write_local(
            &mut session,
            "/v1/workspaces/w1/files/a.md",
            stale_headers,
            b"stale overwrite",
        )
        .unwrap();
        assert_eq!(reply.status, 412);
        let json: serde_json::Value = serde_json::from_slice(&reply.body).unwrap();
        assert_eq!(json["currentRevisionId"], "rev-current");

        let (rev, local_state): (String, String) = session
            .connection
            .query_row(
                "SELECT current_revision_id, local_state FROM nodes WHERE id='n1'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(rev, "rev-current");
        assert_eq!(local_state, "synced");
        let queued: i64 = session
            .connection
            .query_row("SELECT COUNT(*) FROM outbox", [], |row| row.get(0))
            .unwrap();
        assert_eq!(queued, 0, "CAS 失败后不得写入任何 outbox 项");
    }

    #[derive(Default)]
    struct TestCredentials {
        items: std::sync::Mutex<HashMap<String, String>>,
    }

    impl CredentialStore for TestCredentials {
        fn get(&self, account: &str) -> crate::error::Result<Option<String>> {
            Ok(self.items.lock().unwrap().get(account).cloned())
        }
        fn set(&self, account: &str, value: &str) -> crate::error::Result<()> {
            self.items
                .lock()
                .unwrap()
                .insert(account.into(), value.into());
            Ok(())
        }
        fn delete(&self, account: &str) -> crate::error::Result<()> {
            self.items.lock().unwrap().remove(account);
            Ok(())
        }
    }

    fn future_unix(seconds: u64) -> u64 {
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_secs()
            .saturating_add(seconds)
    }

    async fn spawn_http_mock<F>(handler: F) -> (String, tokio::task::JoinHandle<()>)
    where
        F: Fn(String) -> (u16, String) + Send + Sync + 'static,
    {
        use tokio::io::{AsyncReadExt, AsyncWriteExt};
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let handler = std::sync::Arc::new(handler);
        let task = tokio::spawn(async move {
            loop {
                let Ok((mut socket, _)) = listener.accept().await else {
                    break;
                };
                let handler = std::sync::Arc::clone(&handler);
                tokio::spawn(async move {
                    let mut buf = vec![0u8; 8192];
                    let n = socket.read(&mut buf).await.unwrap_or(0);
                    let req = String::from_utf8_lossy(&buf[..n]).to_string();
                    let (status, body) = handler(req);
                    let reply = format!(
                        "HTTP/1.1 {status} OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                        body.len()
                    );
                    let _ = socket.write_all(reply.as_bytes()).await;
                });
            }
        });
        (format!("http://{addr}"), task)
    }

    #[tokio::test]
    async fn api_request_401_triggers_refresh_and_retries_once() {
        let (origin, server_task) = spawn_http_mock(|req| {
            if req.starts_with("POST /connect/token") {
                return (
                    200,
                    r#"{"access_token":"fresh-6h","refresh_token":"rotated-90d","expires_in":21600}"#
                        .into(),
                );
            }
            if req.contains("GET /v1/auth/me") && req.contains("Bearer fresh-6h") {
                return (200, r#"{"id":"u1"}"#.into());
            }
            if req.contains("GET /v1/auth/me") {
                return (401, "{}".into());
            }
            (404, "{}".into())
        })
        .await;

        let url = Url::parse(&origin).unwrap();
        let http = reqwest::Client::new();
        let client = ApiClient::new(url.clone(), http.clone());
        let auth = AuthManager::new(url, http, TestCredentials::default(), "u1");
        auth.store(&crate::auth::StoredToken {
            access_token: "revoked-6h".into(),
            refresh_token: "valid-90d".into(),
            expires_at: future_unix(3600),
        })
        .unwrap();

        let (response, auth_required) =
            execute_api_with_auth(&client, &auth, Method::GET, "/v1/auth/me", &[], vec![])
                .await
                .unwrap();

        assert_eq!(response.status, 200);
        assert!(!auth_required);
        let stored = auth.load().unwrap().unwrap();
        assert_eq!(stored.access_token, "fresh-6h");
        assert_eq!(stored.refresh_token, "rotated-90d");
        server_task.abort();
    }

    #[tokio::test]
    async fn api_request_401_with_revoked_refresh_clears_credentials_and_flags_auth_required() {
        let (origin, server_task) = spawn_http_mock(|req| {
            if req.starts_with("POST /connect/token") {
                return (400, r#"{"error":"invalid_grant"}"#.into());
            }
            if req.contains("GET /v1/workspaces") {
                return (401, "{}".into());
            }
            (404, "{}".into())
        })
        .await;

        let url = Url::parse(&origin).unwrap();
        let http = reqwest::Client::new();
        let client = ApiClient::new(url.clone(), http.clone());
        let auth = AuthManager::new(url, http, TestCredentials::default(), "u1");
        auth.store(&crate::auth::StoredToken {
            access_token: "old-6h".into(),
            refresh_token: "revoked-90d".into(),
            expires_at: future_unix(3600),
        })
        .unwrap();

        let (response, auth_required) =
            execute_api_with_auth(&client, &auth, Method::GET, "/v1/workspaces", &[], vec![])
                .await
                .unwrap();

        assert_eq!(response.status, 401);
        assert!(auth_required);
        assert!(auth.load().unwrap().is_none());
        server_task.abort();
    }

    #[tokio::test]
    async fn api_request_401_with_503_refresh_preserves_credentials_and_errors_transiently() {
        let (origin, server_task) = spawn_http_mock(|req| {
            if req.starts_with("POST /connect/token") {
                return (503, r#"{"error":"temporarily_unavailable"}"#.into());
            }
            if req.contains("GET /v1/workspaces") {
                return (401, "{}".into());
            }
            (404, "{}".into())
        })
        .await;

        let url = Url::parse(&origin).unwrap();
        let http = reqwest::Client::new();
        let client = ApiClient::new(url.clone(), http.clone());
        let auth = AuthManager::new(url, http, TestCredentials::default(), "u1");
        auth.store(&crate::auth::StoredToken {
            access_token: "old-6h".into(),
            refresh_token: "valid-90d".into(),
            expires_at: future_unix(3600),
        })
        .unwrap();

        let err = execute_api_with_auth(&client, &auth, Method::GET, "/v1/workspaces", &[], vec![])
            .await
            .unwrap_err();
        assert!(matches!(err, AppError::Api(_)));
        assert_eq!(auth.load().unwrap().unwrap().refresh_token, "valid-90d");
        server_task.abort();
    }

    #[test]
    fn ipc_response_payload_rejects_oversized_response_over_12mb() {
        let ok = ApiResponse {
            status: 200,
            headers: HashMap::new(),
            body: vec![b'a'; 1024],
        };
        assert!(ipc_response_payload(ok).is_ok());

        let oversized = ApiResponse {
            status: 200,
            headers: HashMap::new(),
            body: vec![b'a'; MAX_BODY_BYTES + 1],
        };
        let err = ipc_response_payload(oversized).unwrap_err();
        assert!(err.contains("12 MB"), "unexpected error: {err}");
    }

    #[test]
    fn cached_revisions_enforce_lease_revocation_and_2mb_guard() {
        let (_dir, session) = offline_session();
        session
            .connection
            .execute(
                "UPDATE workspaces SET last_verified_at=?1 WHERE id='w1'",
                rusqlite::params![crate::sync::now_seconds_public()],
            )
            .unwrap();
        session
            .connection
            .execute(
                "INSERT INTO nodes (id,workspace_id,parent_id,name,normalized_name,kind,current_revision_id)
                 VALUES ('doc','w1','folder','a.md','a.md',1,'rev-2')",
                [],
            )
            .unwrap();
        let meta1 = session.store.put(b"# v1", true).unwrap();
        let meta2 = session.store.put(b"# v2", true).unwrap();
        let big = vec![b'x'; MAX_CONFLICT_DIFF_BYTES + 1];
        let meta_big = session.store.put(&big, true).unwrap();
        for (id, sha, len, ts, src) in [
            ("rev-1", meta1.sha256.as_str(), 4i64, "100", "server"),
            ("rev-2", meta2.sha256.as_str(), 4i64, "200", "local"),
            (
                "rev-big",
                meta_big.sha256.as_str(),
                big.len() as i64,
                "300",
                "server",
            ),
        ] {
            session
                .connection
                .execute(
                    "INSERT INTO revisions (id,node_id,workspace_id,sha256,length,content_type,created_at,source)
                     VALUES (?1,'doc','w1',?2,?3,'text/markdown',?4,?5)",
                    rusqlite::params![id, sha, len, ts, src],
                )
                .unwrap();
        }

        let items = read_cached_revisions_for_node(&session, "w1", "doc", 7).unwrap();
        assert_eq!(items.len(), 3);
        assert_eq!(items[0].id, "rev-big");
        assert!(items.iter().find(|r| r.id == "rev-2").unwrap().is_current);
        assert!(!items.iter().find(|r| r.id == "rev-1").unwrap().is_current);
        assert_eq!(
            read_cached_revision_utf8(&session, "w1", "rev-1", 7).unwrap(),
            "# v1"
        );
        let big_err = read_cached_revision_utf8(&session, "w1", "rev-big", 7)
            .unwrap_err()
            .to_string();
        assert!(big_err.contains("2 MB"), "unexpected error: {big_err}");

        session
            .connection
            .execute(
                "UPDATE workspaces SET last_verified_at='1' WHERE id='w1'",
                [],
            )
            .unwrap();
        assert!(read_cached_revisions_for_node(&session, "w1", "doc", 7).is_err());
        assert!(read_cached_revision_utf8(&session, "w1", "rev-1", 7).is_err());

        session
            .connection
            .execute(
                "UPDATE workspaces SET last_verified_at=?1, local_state='revoked' WHERE id='w1'",
                rusqlite::params![crate::sync::now_seconds_public()],
            )
            .unwrap();
        assert!(read_cached_revisions_for_node(&session, "w1", "doc", 7).is_err());
    }

    #[tokio::test]
    async fn read_conflict_contents_fetches_server_and_enforces_boundaries() {
        let (_dir, session) = offline_session();
        session
            .connection
            .execute(
                "UPDATE workspaces SET last_verified_at=?1 WHERE id='w1'",
                rusqlite::params![crate::sync::now_seconds_public()],
            )
            .unwrap();
        session
            .connection
            .execute(
                "INSERT INTO nodes (id,workspace_id,parent_id,name,normalized_name,kind)
                 VALUES ('doc','w1','folder','spec.md','spec.md',1),
                        ('img','w1','folder','pic.png','pic.png',3)",
                [],
            )
            .unwrap();
        let base_meta = session.store.put(b"line1\n", true).unwrap();
        let local_meta = session.store.put(b"line1\nlocal edit\n", true).unwrap();
        session
            .connection
            .execute(
                "INSERT INTO revisions (id,node_id,workspace_id,sha256,length,content_type,created_at,source)
                 VALUES ('rev-base','doc','w1',?1,6,'text/markdown','100','server')",
                rusqlite::params![base_meta.sha256],
            )
            .unwrap();
        session
            .connection
            .execute(
                "INSERT INTO outbox (op_id,seq,workspace_id,op_type,node_id,base_revision_id,payload_sha256,payload_json,state,created_at,updated_at)
                 VALUES ('op-1',1,'w1','update_file','doc','rev-base',?1,'{}','conflict','100','100'),
                        ('op-img',2,'w1','update_file','img',NULL,?1,'{}','conflict','100','100')",
                rusqlite::params![local_meta.sha256],
            )
            .unwrap();
        session
            .connection
            .execute(
                "INSERT INTO conflicts (id,workspace_id,node_id,op_id,kind,base_revision_id,local_sha256,server_revision_id,created_at)
                 VALUES ('conf-1','w1','doc','op-1','content','rev-base',?1,'rev-srv','100'),
                        ('conf-img','w1','img','op-img','content',NULL,?1,'rev-img-srv','100')",
                rusqlite::params![local_meta.sha256],
            )
            .unwrap();

        let (origin, server_task) = spawn_http_mock(|req| {
            if req.contains("GET /v1/workspaces/w1/revisions/rev-srv/content") {
                return (200, "line1\nserver edit\n".into());
            }
            (404, "{}".into())
        })
        .await;
        let url = Url::parse(&origin).unwrap();
        let http = reqwest::Client::new();
        let client = ApiClient::new(url.clone(), http.clone());
        let auth = AuthManager::new(url, http, TestCredentials::default(), "u1");
        auth.store(&crate::auth::StoredToken {
            access_token: "tok-1".into(),
            refresh_token: "ref-1".into(),
            expires_at: future_unix(3600),
        })
        .unwrap();

        let snapshot = load_local_conflict_snapshot(&session, "w1", "conf-1", 7).unwrap();
        let (contents, auth_required) = complete_conflict_contents(snapshot, &client, &auth, "w1")
            .await
            .unwrap();
        assert!(!auth_required);
        assert_eq!(contents.file_name, "spec.md");
        assert_eq!(contents.base_text.as_deref(), Some("line1\n"));
        assert_eq!(contents.local_text.as_deref(), Some("line1\nlocal edit\n"));
        assert_eq!(
            contents.server_text.as_deref(),
            Some("line1\nserver edit\n")
        );

        let img_err = load_local_conflict_snapshot(&session, "w1", "conf-img", 7)
            .err()
            .expect("image conflicts must reject text diff")
            .to_string();
        assert!(img_err.contains("Markdown"), "unexpected error: {img_err}");

        session
            .connection
            .execute(
                "UPDATE workspaces SET local_state='revoked' WHERE id='w1'",
                [],
            )
            .unwrap();
        assert!(load_local_conflict_snapshot(&session, "w1", "conf-1", 7).is_err());
        server_task.abort();
    }

    async fn spawn_gated_http_mock<F, Fut>(handler: F) -> (String, tokio::task::JoinHandle<()>)
    where
        F: Fn(String) -> Fut + Send + Sync + 'static,
        Fut: std::future::Future<Output = (u16, String, String)> + Send + 'static,
    {
        use tokio::io::{AsyncReadExt, AsyncWriteExt};
        let handler = std::sync::Arc::new(handler);
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let task = tokio::spawn(async move {
            loop {
                let Ok((mut socket, _)) = listener.accept().await else {
                    break;
                };
                let handler = std::sync::Arc::clone(&handler);
                tokio::spawn(async move {
                    let mut buf = Vec::new();
                    let mut chunk = [0u8; 8192];
                    loop {
                        let n = socket.read(&mut chunk).await.unwrap_or(0);
                        if n == 0 {
                            break;
                        }
                        buf.extend_from_slice(&chunk[..n]);
                        let text = String::from_utf8_lossy(&buf);
                        if let Some(header_end) = text.find("\r\n\r\n") {
                            let content_length = text[..header_end]
                                .lines()
                                .find_map(|line| {
                                    let (name, value) = line.split_once(':')?;
                                    name.trim()
                                        .eq_ignore_ascii_case("content-length")
                                        .then(|| value.trim().parse::<usize>().ok())
                                        .flatten()
                                })
                                .unwrap_or(0);
                            if buf.len() >= header_end + 4 + content_length {
                                break;
                            }
                        }
                    }
                    if buf.is_empty() {
                        return;
                    }
                    let req = String::from_utf8_lossy(&buf).to_string();
                    let (status, extra_headers, body) = handler(req).await;
                    let reason = match status {
                        200 => "OK",
                        201 => "Created",
                        206 => "Partial Content",
                        404 => "Not Found",
                        _ => "Error",
                    };
                    let response = format!(
                        "HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\nContent-Length: {}\r\n{extra_headers}Connection: close\r\n\r\n{body}",
                        body.len()
                    );
                    let _ = socket.write_all(response.as_bytes()).await;
                    let _ = socket.shutdown().await;
                });
            }
        });
        (format!("http://{addr}"), task)
    }

    fn seed_state_session(
        dir: &tempfile::TempDir,
        server_origin: &str,
    ) -> (std::sync::Arc<DesktopState>, u64) {
        let state = std::sync::Arc::new(
            DesktopState::new(dir.path().join("config"), dir.path().join("data")).unwrap(),
        );
        state.set_policy(crate::security::DesktopPolicy {
            offline_lease_days: 7,
            offline_lease_expires_unix: future_unix(7 * 86_400),
            cache_limit_bytes: 10 * 1024 * 1024,
            allow_site_offline: true,
            ..crate::security::DesktopPolicy::default()
        });
        let connection = crate::db::open(&dir.path().join("knowledge.db")).unwrap();
        let store = crate::blob_store::BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let now = crate::sync::now_seconds_public();
        connection
            .execute(
                "INSERT INTO workspaces (id, name, kind, role, sync_mode, local_state, last_verified_at)
                 VALUES ('w1', '个人空间', 0, 4, 'full', 'synced', ?1)",
                rusqlite::params![now],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO nodes (id, server_id, workspace_id, parent_id, name, normalized_name,
                     kind, tree_version, sort_order, current_revision_id, server_revision_id, local_state)
                 VALUES ('n-existing', 'n-existing', 'w1', NULL, 'existing.md', 'EXISTING.MD', 1, 1, 0, 'r-old', 'r-old', 'synced')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
                 VALUES ('n-existing', 'w1', 'existing.md', '', '[]', '锁分离基准词')",
                [],
            )
            .unwrap();
        let session = Session {
            user_id: "u1".into(),
            display_name: "LocalOwner".into(),
            connection,
            store,
        };
        // Persist a minimal config so `mark_revoked` updates a valid desktop.json.
        crate::config::save(
            &dir.path().join("config"),
            &crate::config::DesktopConfig {
                server: server_origin.to_string(),
                user_id: "u1".into(),
                display_name: "LocalOwner".into(),
                instance_id: "inst-1".into(),
                ..crate::config::DesktopConfig::default()
            },
        )
        .unwrap();
        let epoch = state.current_sync_epoch();
        // Synchronously place session via try_lock (freshly constructed state has no contention).
        let rt = tokio::runtime::Handle::current();
        tokio::task::block_in_place(|| {
            rt.block_on(async {
                *state.session_lock().await = Some(session);
            });
        });
        (state, epoch)
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn local_search_is_not_blocked_while_manifest_sync_waits_on_http() {
        use sha2::{Digest, Sha256};

        let new_doc_body = "# 新同步文档\n包含 同步完成检索词".to_string();
        let new_doc_hash = crate::config::to_hex(&Sha256::digest(new_doc_body.as_bytes()));
        let manifest_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_manifest = std::sync::Arc::new(tokio::sync::Notify::new());
        let reached = std::sync::Arc::clone(&manifest_reached);
        let release = std::sync::Arc::clone(&release_manifest);
        let body_clone = new_doc_body.clone();
        let hash_clone = new_doc_hash.clone();

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            let body_clone = body_clone.clone();
            let hash_clone = hash_clone.clone();
            async move {
                if req.starts_with("GET /v1/workspaces ") {
                    (
                        200,
                        String::new(),
                        r#"{"defaultWorkspaceId":"w1","workspaces":[{"id":"w1","name":"个人空间","kind":0,"role":4}]}"#.to_string(),
                    )
                } else if req.contains("/sync/manifest") {
                    reached.notify_one();
                    release.notified().await;
                    (
                        200,
                        "ETag: \"m-new\"\r\n".to_string(),
                        format!(
                            r#"{{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[{{"id":"n-new","parentId":null,"name":"new.md","kind":1,"treeVersion":1,"sortOrder":0,"currentRevisionId":"r-new","revision":{{"id":"r-new","sha256":"{hash_clone}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:00Z"}}}}]}}"#,
                            body_clone.len()
                        ),
                    )
                } else if req.contains("/revisions/r-new/content") {
                    (200, String::new(), body_clone)
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let policy = state.policy();
        let sync_state = std::sync::Arc::clone(&state);
        let sync_task = tokio::spawn(async move {
            sync_all_locked(&sync_state, epoch, &client, "token", &policy, &|_| {}).await
        });

        tokio::time::timeout(
            std::time::Duration::from_secs(5),
            manifest_reached.notified(),
        )
        .await
        .expect("sync should reach manifest HTTP endpoint");

        // While sync holds `sync_run` and waits on `/sync/manifest`, `local_search` must complete promptly.
        assert!(state.is_sync_run_locked());
        let search_state = std::sync::Arc::clone(&state);
        let hits = tokio::time::timeout(std::time::Duration::from_millis(500), async move {
            local_search_in_state(&search_state, "锁分离基准词", 10).await
        })
        .await
        .expect("local_search must not block while manifest HTTP sync is in flight")
        .unwrap();
        assert!(hits.iter().any(|hit| hit.node_id == "n-existing"));

        // A concurrent sync run must still be serialized on `sync_run_lock()`.
        // Poll the lock future explicitly until we observe `Poll::Pending` before signalling.
        let waiter_state = std::sync::Arc::clone(&state);
        let waiter_pending = std::sync::Arc::new(tokio::sync::Notify::new());
        let waiter_pending_tx = std::sync::Arc::clone(&waiter_pending);
        let second_acquired = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
        let second_acquired_flag = std::sync::Arc::clone(&second_acquired);
        let waiter_task = tokio::spawn(async move {
            let mut lock_fut = std::pin::pin!(waiter_state.sync_run_lock());
            let mut notified = false;
            let _guard =
                std::future::poll_fn(
                    |cx| match std::future::Future::poll(lock_fut.as_mut(), cx) {
                        std::task::Poll::Ready(guard) => std::task::Poll::Ready(guard),
                        std::task::Poll::Pending => {
                            if !notified {
                                notified = true;
                                waiter_pending_tx.notify_one();
                            }
                            std::task::Poll::Pending
                        }
                    },
                )
                .await;
            second_acquired_flag.store(true, std::sync::atomic::Ordering::SeqCst);
        });
        tokio::time::timeout(std::time::Duration::from_secs(5), waiter_pending.notified())
            .await
            .expect("second sync must block on sync_run_lock");
        assert!(
            state.is_sync_run_locked()
                && !second_acquired.load(std::sync::atomic::Ordering::SeqCst),
            "second sync must wait while first sync holds sync_run_lock"
        );

        // Release the slow manifest and verify the newly synced document is indexed.
        release_manifest.notify_one();
        let report = tokio::time::timeout(std::time::Duration::from_secs(5), sync_task)
            .await
            .expect("sync task timed out")
            .unwrap()
            .expect("sync should still be active")
            .unwrap();
        assert_eq!(report.upserted, 1);
        assert_eq!(report.downloaded, 1);
        tokio::time::timeout(std::time::Duration::from_secs(5), waiter_task)
            .await
            .expect("waiter task timed out")
            .unwrap();
        assert!(second_acquired.load(std::sync::atomic::Ordering::SeqCst));

        let hits_after = local_search_in_state(&state, "同步完成检索词", 10)
            .await
            .unwrap();
        assert!(hits_after.iter().any(|hit| hit.node_id == "n-new"));
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn sync_workspace_with_state_rejects_stale_epoch_after_revocation_in_flight() {
        let manifest_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_manifest = std::sync::Arc::new(tokio::sync::Notify::new());
        let reached = std::sync::Arc::clone(&manifest_reached);
        let release = std::sync::Arc::clone(&release_manifest);

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            async move {
                if req.contains("/sync/manifest") {
                    reached.notify_one();
                    release.notified().await;
                    (
                        200,
                        "ETag: \"m-stale\"\r\n".to_string(),
                        r#"{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[{"id":"n-stale","parentId":null,"name":"stale.md","kind":1,"treeVersion":1,"sortOrder":0,"currentRevisionId":null}]}"#.to_string(),
                    )
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        // Intentionally omit `with_access_epoch` so the test exercises the post-I/O & post-lock guards.
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let policy = state.policy();
        let sync_state = std::sync::Arc::clone(&state);
        let sync_task = tokio::spawn(async move {
            engine::sync_workspace_with_state(
                &sync_state,
                epoch,
                &client,
                "token",
                "w1",
                &policy,
                &|_| {},
            )
            .await
        });

        tokio::time::timeout(
            std::time::Duration::from_secs(5),
            manifest_reached.notified(),
        )
        .await
        .expect("sync should reach manifest HTTP endpoint");

        tokio::time::timeout(std::time::Duration::from_secs(5), state.mark_revoked(epoch))
            .await
            .expect("mark_revoked must not block on in-flight manifest sync");
        release_manifest.notify_one();

        let err = tokio::time::timeout(std::time::Duration::from_secs(5), sync_task)
            .await
            .expect("revoked manifest sync must terminate promptly")
            .unwrap()
            .expect_err("revocation during unlocked manifest fetch must abort commit");
        assert!(matches!(err, AppError::DesktopAccessUnavailable));

        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        let stale_count: i64 = session
            .connection
            .query_row("SELECT COUNT(*) FROM nodes WHERE id='n-stale'", [], |r| {
                r.get(0)
            })
            .unwrap();
        assert_eq!(
            stale_count, 0,
            "stale manifest must never be written after revocation"
        );
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn drain_with_state_rejects_stale_epoch_after_revocation_during_upload() {
        let upload_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_upload = std::sync::Arc::new(tokio::sync::Notify::new());
        let reached = std::sync::Arc::clone(&upload_reached);
        let release = std::sync::Arc::clone(&release_upload);

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            async move {
                if req.starts_with("PUT /v1/workspaces/w1/files/") {
                    reached.notify_one();
                    release.notified().await;
                    (
                        201,
                        String::new(),
                        r#"{"id":"srv-1","revisionId":"rev-srv-1","treeVersion":2}"#.to_string(),
                    )
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            OutboxEngine::new(&mut session.connection, &session.store)
                .save_file("w1", None, None, "draft.md", 1, b"pending draft")
                .unwrap();
        }
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let observed = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let observed_clone = std::sync::Arc::clone(&observed);
        let drain_state = std::sync::Arc::clone(&state);
        let drain_task = tokio::spawn(async move {
            crate::outbox::drain_with_state(&drain_state, epoch, &client, "w1", "token", &|items| {
                observed_clone.fetch_add(items.len(), std::sync::atomic::Ordering::SeqCst);
            })
            .await
        });

        tokio::time::timeout(std::time::Duration::from_secs(5), upload_reached.notified())
            .await
            .expect("drain should reach upload HTTP endpoint");

        tokio::time::timeout(std::time::Duration::from_secs(5), state.mark_revoked(epoch))
            .await
            .expect("mark_revoked must not block on in-flight upload");
        release_upload.notify_one();

        let err = tokio::time::timeout(std::time::Duration::from_secs(5), drain_task)
            .await
            .expect("revoked drain must terminate promptly")
            .unwrap()
            .expect_err("revocation during unlocked upload must abort commit");
        assert!(matches!(err, AppError::DesktopAccessUnavailable));
        assert_eq!(observed.load(std::sync::atomic::Ordering::SeqCst), 0);

        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        let (op_state, op_err): (String, Option<String>) = session
            .connection
            .query_row("SELECT state, last_error FROM outbox LIMIT 1", [], |r| {
                Ok((r.get(0)?, r.get(1)?))
            })
            .unwrap();
        assert_eq!(
            op_state, "sending",
            "claimed op must not be marked done after revocation"
        );
        assert!(op_err.as_deref().is_some_and(|e| e.starts_with("claim:")));
        assert_eq!(
            crate::outbox::reset_sending(&session.connection).unwrap(),
            1
        );
        let (reset_state, reset_err): (String, Option<String>) = session
            .connection
            .query_row("SELECT state, last_error FROM outbox LIMIT 1", [], |r| {
                Ok((r.get(0)?, r.get(1)?))
            })
            .unwrap();
        assert_eq!(reset_state, "pending");
        assert!(reset_err.is_none());
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn download_and_site_verify_with_state_reject_stale_epoch_in_flight() {
        use sha2::{Digest, Sha256};

        let body = b"blob payload bytes".to_vec();
        let hash = crate::config::to_hex(&Sha256::digest(&body));
        let blob_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_blob = std::sync::Arc::new(tokio::sync::Notify::new());
        let site_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_site = std::sync::Arc::new(tokio::sync::Notify::new());

        let b_reached = std::sync::Arc::clone(&blob_reached);
        let b_release = std::sync::Arc::clone(&release_blob);
        let s_reached = std::sync::Arc::clone(&site_reached);
        let s_release = std::sync::Arc::clone(&release_site);
        let body_text = String::from_utf8(body.clone()).unwrap();

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let b_reached = std::sync::Arc::clone(&b_reached);
            let b_release = std::sync::Arc::clone(&b_release);
            let s_reached = std::sync::Arc::clone(&s_reached);
            let s_release = std::sync::Arc::clone(&s_release);
            let body_text = body_text.clone();
            async move {
                if req.contains("/revisions/rev-seg/content") {
                    b_reached.notify_one();
                    b_release.notified().await;
                    (200, String::new(), body_text)
                } else if req.contains("/v1/sites/s1/releases/r1/manifest") {
                    s_reached.notify_one();
                    s_release.notified().await;
                    (404, String::new(), "{}".to_string())
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        // 1. Blob download stale-epoch test
        let dir1 = tempfile::tempdir().unwrap();
        let (state1, epoch1) = seed_state_session(&dir1, &origin);
        let client1 = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let plan = vec![crate::sync::MissingBlob {
            node_id: "n-seg".into(),
            revision_id: "rev-seg".into(),
            hash: hash.clone(),
            is_text: true,
            length: body.len() as i64,
        }];
        let s1 = std::sync::Arc::clone(&state1);
        let mode_gen1 = s1.sync_mode_generation();
        let dl_task = tokio::spawn(async move {
            crate::sync::download_blobs_with_state(
                &s1,
                epoch1,
                &client1,
                "token",
                "w1",
                &plan,
                10 * 1024 * 1024,
                1024,
                None,
                "full",
                mode_gen1,
            )
            .await
        });
        tokio::time::timeout(std::time::Duration::from_secs(5), blob_reached.notified())
            .await
            .expect("download should reach content HTTP endpoint");
        tokio::time::timeout(
            std::time::Duration::from_secs(5),
            state1.mark_revoked(epoch1),
        )
        .await
        .expect("mark_revoked must not block on in-flight blob download");
        release_blob.notify_one();
        let err1 = tokio::time::timeout(std::time::Duration::from_secs(5), dl_task)
            .await
            .expect("revoked download must terminate promptly")
            .unwrap()
            .unwrap_err();
        assert!(matches!(err1, AppError::DesktopAccessUnavailable));
        {
            let guard = state1.session_lock().await;
            let session = guard.as_ref().unwrap();
            assert!(!session.store.exists(&hash));
            let segs: i64 = session
                .connection
                .query_row("SELECT COUNT(*) FROM sync_read_segments", [], |r| r.get(0))
                .unwrap();
            assert_eq!(segs, 0);
        }

        // 2. Site verification stale-epoch test
        let dir2 = tempfile::tempdir().unwrap();
        let (state2, epoch2) = seed_state_session(&dir2, &origin);
        {
            let guard = state2.session_lock().await;
            let session = guard.as_ref().unwrap();
            session
                .connection
                .execute(
                    "INSERT INTO sites (id, title, role, current_release_id, last_verified_at, local_state)
                     VALUES ('s1', 'Site', 1, 'r1', ?1, 'synced')",
                    rusqlite::params![crate::sync::now_seconds_public()],
                )
                .unwrap();
        }
        let client2 = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let s2 = std::sync::Arc::clone(&state2);
        let site_task = tokio::spawn(async move {
            crate::sites::verify_cached_sites_with_state(&s2, epoch2, &client2, "token").await
        });
        tokio::time::timeout(std::time::Duration::from_secs(5), site_reached.notified())
            .await
            .expect("site verification should reach manifest HTTP endpoint");
        tokio::time::timeout(
            std::time::Duration::from_secs(5),
            state2.mark_revoked(epoch2),
        )
        .await
        .expect("mark_revoked must not block on in-flight site verify");
        release_site.notify_one();
        let err2 = tokio::time::timeout(std::time::Duration::from_secs(5), site_task)
            .await
            .expect("revoked site verify must terminate promptly")
            .unwrap()
            .unwrap_err();
        assert!(matches!(err2, AppError::DesktopAccessUnavailable));
        {
            let guard = state2.session_lock().await;
            let session = guard.as_ref().unwrap();
            let sites: i64 = session
                .connection
                .query_row("SELECT COUNT(*) FROM sites WHERE id='s1'", [], |r| r.get(0))
                .unwrap();
            assert_eq!(sites, 1, "stale 404 must not purge site after revocation");
        }
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn concurrent_offline_edit_during_in_flight_update_is_preserved_as_successor() {
        let upload_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_upload = std::sync::Arc::new(tokio::sync::Notify::new());
        let reached = std::sync::Arc::clone(&upload_reached);
        let release = std::sync::Arc::clone(&release_upload);
        let server_body_a = "edit-A-body".to_string();
        let server_hash_a = crate::config::to_hex(&<sha2::Sha256 as sha2::Digest>::digest(
            server_body_a.as_bytes(),
        ));
        let hash_clone = server_hash_a.clone();
        let body_clone = server_body_a.clone();

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            let hash_clone = hash_clone.clone();
            let body_clone = body_clone.clone();
            async move {
                if req.starts_with("PUT /v1/workspaces/w1/files/nodes/n-existing/content ") {
                    reached.notify_one();
                    release.notified().await;
                    (
                        200,
                        "ETag: \"rev-a-srv\"\r\n".to_string(),
                        r#"{"id":"n-existing","revisionId":"rev-a-srv","treeVersion":2}"#
                            .to_string(),
                    )
                } else if req.contains("/sync/manifest") {
                    (
                        200,
                        "ETag: \"m-after-a\"\r\n".to_string(),
                        format!(
                            r#"{{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[{{"id":"n-existing","parentId":null,"name":"existing.md","kind":1,"treeVersion":2,"sortOrder":0,"currentRevisionId":"rev-a-srv","revision":{{"id":"rev-a-srv","sha256":"{hash_clone}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:00Z"}}}}]}}"#,
                            body_clone.len()
                        ),
                    )
                } else if req.contains("/revisions/rev-a-srv/content") {
                    (200, String::new(), body_clone)
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            OutboxEngine::new(&mut session.connection, &session.store)
                .save_file(
                    "w1",
                    Some("n-existing"),
                    None,
                    "existing.md",
                    1,
                    server_body_a.as_bytes(),
                )
                .unwrap();
        }
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let policy = state.policy();
        let sync_state = std::sync::Arc::clone(&state);
        let sync_task = tokio::spawn(async move {
            engine::sync_workspace_with_state(
                &sync_state,
                epoch,
                &client,
                "token",
                "w1",
                &policy,
                &|_| {},
            )
            .await
        });

        tokio::time::timeout(std::time::Duration::from_secs(5), upload_reached.notified())
            .await
            .expect("upload A should be in flight");

        // Concurrent offline edit B arrives while op A is `sending`.
        let rev_b_local: String;
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            OutboxEngine::new(&mut session.connection, &session.store)
                .save_file(
                    "w1",
                    Some("n-existing"),
                    None,
                    "existing.md",
                    1,
                    "editBuniqueMarker".as_bytes(),
                )
                .unwrap();
            rev_b_local = session
                .connection
                .query_row(
                    "SELECT current_revision_id FROM nodes WHERE id='n-existing'",
                    [],
                    |r| r.get(0),
                )
                .unwrap();
        }

        release_upload.notify_one();
        let report = tokio::time::timeout(std::time::Duration::from_secs(5), sync_task)
            .await
            .expect("sync timed out")
            .unwrap()
            .unwrap();
        assert_eq!(report.succeeded, 1);

        // Op A is done, op B survives as a pending successor inheriting A's server baseline,
        // and apply_manifest did NOT revert nodes.current_revision_id or FTS away from B!
        {
            let guard = state.session_lock().await;
            let session = guard.as_ref().unwrap();
            type PendingOutboxRow = (String, Option<String>, Option<i64>, Option<String>);
            let pending: Vec<PendingOutboxRow> = session
                .connection
                .prepare(
                    "SELECT state, base_revision_id, base_tree_version, depends_on
                     FROM outbox WHERE node_id='n-existing' ORDER BY seq",
                )
                .unwrap()
                .query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)))
                .unwrap()
                .collect::<std::result::Result<_, _>>()
                .unwrap();
            assert_eq!(pending.len(), 2, "edit B must not coalesce into sending A");
            assert_eq!(pending[0].0, "done");
            assert_eq!(pending[1].0, "pending");
            assert_eq!(pending[1].1.as_deref(), Some("rev-a-srv"));
            assert_eq!(pending[1].2, Some(2));
            assert!(pending[1].3.is_some());

            let current_rev: String = session
                .connection
                .query_row(
                    "SELECT current_revision_id FROM nodes WHERE id='n-existing'",
                    [],
                    |r| r.get(0),
                )
                .unwrap();
            assert_eq!(current_rev, rev_b_local);
            let local_state: String = session
                .connection
                .query_row(
                    "SELECT local_state FROM nodes WHERE id='n-existing'",
                    [],
                    |r| r.get(0),
                )
                .unwrap();
            assert_eq!(local_state, "queued");
        }
        let hits = local_search_in_state(&state, "editBuniqueMarker", 10)
            .await
            .unwrap();
        assert!(hits.iter().any(|h| h.node_id == "n-existing"));
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn concurrent_offline_edit_during_in_flight_create_propagates_server_baseline() {
        let create_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_create = std::sync::Arc::new(tokio::sync::Notify::new());
        let seen_requests = std::sync::Arc::new(std::sync::Mutex::new(Vec::<String>::new()));
        let reached = std::sync::Arc::clone(&create_reached);
        let release = std::sync::Arc::clone(&release_create);
        let reqs_clone = std::sync::Arc::clone(&seen_requests);

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            let reqs_clone = std::sync::Arc::clone(&reqs_clone);
            async move {
                reqs_clone.lock().unwrap().push(req.clone());
                if req.starts_with("PUT /v1/workspaces/w1/files/created.md ") {
                    reached.notify_one();
                    release.notified().await;
                    (
                        201,
                        "ETag: \"rev-create-srv\"\r\n".to_string(),
                        r#"{"revisionId":"rev-create-srv","treeVersion":3}"#.to_string(),
                    )
                } else if req.starts_with("PUT /v1/workspaces/w1/files/nodes/") {
                    (
                        200,
                        "ETag: \"rev-edit-srv\"\r\n".to_string(),
                        r#"{"revisionId":"rev-edit-srv","treeVersion":4}"#.to_string(),
                    )
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        let node_id: String;
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            node_id = OutboxEngine::new(&mut session.connection, &session.store)
                .save_file("w1", None, None, "created.md", 1, b"initial create")
                .unwrap();
        }
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let drain_state = std::sync::Arc::clone(&state);
        let drain_task = tokio::spawn(async move {
            crate::outbox::drain_with_state(&drain_state, epoch, &client, "w1", "token", &|_| {})
                .await
        });

        tokio::time::timeout(std::time::Duration::from_secs(5), create_reached.notified())
            .await
            .expect("create_file should be in flight");

        // Concurrent edit B during in-flight create_file A must NOT coalesce into A.
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            OutboxEngine::new(&mut session.connection, &session.store)
                .save_file(
                    "w1",
                    Some(&node_id),
                    None,
                    "created.md",
                    1,
                    b"edit after create",
                )
                .unwrap();
        }

        release_create.notify_one();
        let summary = tokio::time::timeout(std::time::Duration::from_secs(5), drain_task)
            .await
            .expect("first drain timed out")
            .unwrap()
            .unwrap();
        assert_eq!(summary.succeeded, 1);

        // Verify successor B carries create_file's server baseline and replays as PUT .../content with If-Match.
        {
            let guard = state.session_lock().await;
            let session = guard.as_ref().unwrap();
            let row: (String, String, Option<String>, Option<i64>) = session
                .connection
                .query_row(
                    "SELECT op_type, state, base_revision_id, base_tree_version
                     FROM outbox WHERE node_id=?1 ORDER BY seq DESC LIMIT 1",
                    [&node_id],
                    |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
                )
                .unwrap();
            assert_eq!(row.0, "update_file");
            assert_eq!(row.1, "pending");
            assert_eq!(row.2.as_deref(), Some("rev-create-srv"));
            assert_eq!(row.3, Some(3));
        }

        let client2 = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let summary2 =
            crate::outbox::drain_with_state(&state, epoch, &client2, "w1", "token", &|_| {})
                .await
                .unwrap();
        assert_eq!(summary2.succeeded, 1);
        let reqs = seen_requests.lock().unwrap().clone();
        assert!(reqs.iter().any(|r| {
            r.starts_with(&format!(
                "PUT /v1/workspaces/w1/files/nodes/{node_id}/content "
            )) && r
                .to_ascii_lowercase()
                .contains("if-match: \"revcreatesrv\"")
        }));
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn foreground_write_online_file_defers_to_in_flight_sending_op_without_duplicate_put() {
        let put_count = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let upload_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_upload = std::sync::Arc::new(tokio::sync::Notify::new());
        let count_clone = std::sync::Arc::clone(&put_count);
        let reached = std::sync::Arc::clone(&upload_reached);
        let release = std::sync::Arc::clone(&release_upload);

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let count_clone = std::sync::Arc::clone(&count_clone);
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            async move {
                if req.starts_with("PUT /v1/workspaces/w1/files/") {
                    count_clone.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                    reached.notify_one();
                    release.notified().await;
                    (
                        200,
                        "ETag: \"rev-bg-srv\"\r\n".to_string(),
                        r#"{"id":"n-existing","revisionId":"rev-bg-srv","treeVersion":2}"#
                            .to_string(),
                    )
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        let local_rev_a: String;
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            OutboxEngine::new(&mut session.connection, &session.store)
                .save_file("w1", Some("n-existing"), None, "existing.md", 1, b"bg-edit")
                .unwrap();
            local_rev_a = session
                .connection
                .query_row(
                    "SELECT current_revision_id FROM nodes WHERE id='n-existing'",
                    [],
                    |r| r.get(0),
                )
                .unwrap();
        }

        let url = Url::parse(&origin).unwrap();
        let http = reqwest::Client::builder().no_proxy().build().unwrap();
        let bg_client = ApiClient::new(url.clone(), http.clone());
        let fg_client = ApiClient::new(url.clone(), http.clone());
        let creds: std::sync::Arc<dyn CredentialStore> =
            std::sync::Arc::new(TestCredentials::default());
        let auth = AuthManager::new(url, http, creds, "u1");
        auth.store(&crate::auth::StoredToken {
            access_token: "tok-1".into(),
            refresh_token: "ref-1".into(),
            expires_at: future_unix(3600),
        })
        .unwrap();

        let drain_state = std::sync::Arc::clone(&state);
        let drain_task = tokio::spawn(async move {
            crate::outbox::drain_with_state(&drain_state, epoch, &bg_client, "w1", "tok-1", &|_| {})
                .await
        });

        tokio::time::timeout(std::time::Duration::from_secs(5), upload_reached.notified())
            .await
            .expect("background drain should be in flight");

        // Foreground write_online_file arrives on the same node while background op is `sending`.
        let mut headers = HashMap::from([
            ("if-match".into(), format!("\"{local_rev_a}\"")),
            ("content-type".into(), "text/markdown".into()),
        ]);
        let fg_payload = {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut();
            write_online_file(
                &state,
                &auth,
                &fg_client,
                session,
                "/v1/workspaces/w1/files/existing.md",
                "w1",
                &["existing.md".to_string()],
                &mut headers,
                b"fg-edit-queued",
            )
            .await
            .unwrap()
        };
        assert!(matches!(
            fg_payload.response_source,
            ResponseSource::QueuedLocalWrite
        ));
        assert_eq!(
            put_count.load(std::sync::atomic::Ordering::SeqCst),
            1,
            "foreground write must NOT emit a duplicate PUT while background op is sending"
        );

        release_upload.notify_one();
        let bg_summary = tokio::time::timeout(std::time::Duration::from_secs(5), drain_task)
            .await
            .expect("drain timed out")
            .unwrap()
            .unwrap();
        assert_eq!(bg_summary.succeeded, 1);
        assert_eq!(bg_summary.conflicts, 0);
        assert_eq!(put_count.load(std::sync::atomic::Ordering::SeqCst), 1);

        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        let states: Vec<String> = session
            .connection
            .prepare("SELECT state FROM outbox WHERE node_id='n-existing' ORDER BY seq")
            .unwrap()
            .query_map([], |r| r.get(0))
            .unwrap()
            .collect::<std::result::Result<_, _>>()
            .unwrap();
        assert_eq!(states, vec!["done", "pending"]);
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn stale_manifest_does_not_revert_intervening_foreground_online_save() {
        use sha2::{Digest, Sha256};

        let old_body = "old-manifest-v1";
        let old_hash = crate::config::to_hex(&Sha256::digest(old_body.as_bytes()));
        let new_body = "newForegroundV2Marker";
        let new_hash = crate::config::to_hex(&Sha256::digest(new_body.as_bytes()));
        let manifest_attempts = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let first_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_first = std::sync::Arc::new(tokio::sync::Notify::new());

        let attempts = std::sync::Arc::clone(&manifest_attempts);
        let reached = std::sync::Arc::clone(&first_reached);
        let release = std::sync::Arc::clone(&release_first);

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let attempts = std::sync::Arc::clone(&attempts);
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            let old_hash = old_hash.clone();
            let new_hash = new_hash.clone();
            async move {
                if req.contains("/sync/manifest") {
                    let n = attempts.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                    if n == 0 {
                        reached.notify_one();
                        release.notified().await;
                        (
                            200,
                            "ETag: \"m-v1\"\r\n".to_string(),
                            format!(
                                r#"{{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[{{"id":"n-existing","parentId":null,"name":"existing.md","kind":1,"treeVersion":1,"sortOrder":0,"currentRevisionId":"rev-v1","revision":{{"id":"rev-v1","sha256":"{old_hash}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:00Z"}}}}]}}"#,
                                old_body.len()
                            ),
                        )
                    } else {
                        (
                            200,
                            "ETag: \"m-v2\"\r\n".to_string(),
                            format!(
                                r#"{{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[{{"id":"n-existing","parentId":null,"name":"existing.md","kind":1,"treeVersion":2,"sortOrder":0,"currentRevisionId":"rev-v2","revision":{{"id":"rev-v2","sha256":"{new_hash}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:01Z"}}}}]}}"#,
                                new_body.len()
                            ),
                        )
                    }
                } else if req.starts_with("PUT /v1/workspaces/w1/files/existing.md ") {
                    (
                        200,
                        "ETag: \"rev-v2\"\r\n".to_string(),
                        r#"{"id":"n-existing","revisionId":"rev-v2","treeVersion":2,"contentType":"text/markdown"}"#.to_string(),
                    )
                } else if req.contains("/revisions/rev-v1/content") {
                    (200, String::new(), old_body.to_string())
                } else if req.contains("/revisions/rev-v2/content") {
                    (200, String::new(), new_body.to_string())
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let policy = state.policy();
        let sync_state = std::sync::Arc::clone(&state);
        let sync_task = tokio::spawn(async move {
            engine::sync_workspace_with_state(
                &sync_state,
                epoch,
                &client,
                "token",
                "w1",
                &policy,
                &|_| {},
            )
            .await
        });

        tokio::time::timeout(std::time::Duration::from_secs(5), first_reached.notified())
            .await
            .expect("first manifest fetch should be in flight");

        // Drive a real foreground `write_online_file` (no manual `bump_cache_generation()`).
        let url = Url::parse(&origin).unwrap();
        let http = reqwest::Client::builder().no_proxy().build().unwrap();
        let fg_client = ApiClient::new(url.clone(), http.clone());
        let creds: std::sync::Arc<dyn CredentialStore> =
            std::sync::Arc::new(TestCredentials::default());
        let auth = AuthManager::new(url, http, creds, "u1");
        auth.store(&crate::auth::StoredToken {
            access_token: "tok-1".into(),
            refresh_token: "ref-1".into(),
            expires_at: future_unix(3600),
        })
        .unwrap();
        let mut headers = HashMap::from([
            ("if-match".into(), "\"r-old\"".into()),
            ("content-type".into(), "text/markdown".into()),
        ]);
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut();
            let payload = write_online_file(
                &state,
                &auth,
                &fg_client,
                session,
                "/v1/workspaces/w1/files/existing.md",
                "w1",
                &["existing.md".to_string()],
                &mut headers,
                new_body.as_bytes(),
            )
            .await
            .unwrap();
            assert_eq!(payload.status, 200);
        }

        release_first.notify_one();
        let _report = tokio::time::timeout(std::time::Duration::from_secs(5), sync_task)
            .await
            .expect("sync timed out")
            .unwrap()
            .unwrap();

        assert!(
            manifest_attempts.load(std::sync::atomic::Ordering::SeqCst) >= 2,
            "sync must discard stale manifest v1 and refetch after cache_generation bump"
        );
        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        let current_rev: String = session
            .connection
            .query_row(
                "SELECT current_revision_id FROM nodes WHERE id='n-existing'",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert_eq!(current_rev, "rev-v2");
        let hits = search::search(&session.connection, "newForegroundV2Marker", 10, 7).unwrap();
        assert!(hits.iter().any(|h| h.node_id == "n-existing"));
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn deselecting_workspace_during_in_flight_pull_aborts_cache_and_segment_writes() {
        use sha2::{Digest, Sha256};

        let body = "deselected-body-content";
        let hash = crate::config::to_hex(&Sha256::digest(body.as_bytes()));
        let content_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_content = std::sync::Arc::new(tokio::sync::Notify::new());
        let reached = std::sync::Arc::clone(&content_reached);
        let release = std::sync::Arc::clone(&release_content);
        let hash_clone = hash.clone();

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            let hash_clone = hash_clone.clone();
            async move {
                if req.contains("/sync/manifest") {
                    (
                        200,
                        "ETag: \"m-deselect\"\r\n".to_string(),
                        format!(
                            r#"{{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[{{"id":"n-deselected","parentId":null,"name":"drop.md","kind":1,"treeVersion":1,"sortOrder":0,"currentRevisionId":"rev-drop","revision":{{"id":"rev-drop","sha256":"{hash_clone}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:00Z"}}}}]}}"#,
                            body.len()
                        ),
                    )
                } else if req.contains("/revisions/rev-drop/content") {
                    reached.notify_one();
                    release.notified().await;
                    (
                        206,
                        format!("Content-Range: bytes 0-{}/{}\r\n", 4, body.len()),
                        body[..5].to_string(),
                    )
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let mut policy = state.policy();
        policy.sync_segment_bytes = 5;
        let sync_state = std::sync::Arc::clone(&state);
        let sync_task = tokio::spawn(async move {
            engine::sync_workspace_with_state(
                &sync_state,
                epoch,
                &client,
                "token",
                "w1",
                &policy,
                &|_| {},
            )
            .await
        });

        tokio::time::timeout(
            std::time::Duration::from_secs(5),
            content_reached.notified(),
        )
        .await
        .expect("segment download should be in flight");

        // User deselects workspace to `none` while segment HTTP request is in flight.
        set_sync_mode_in_state(&state, "w1", "none").await.unwrap();
        release_content.notify_one();

        let report = tokio::time::timeout(std::time::Duration::from_secs(5), sync_task)
            .await
            .expect("sync timed out")
            .unwrap()
            .unwrap();
        assert_eq!(report.downloaded, 0);
        assert_eq!(report.upserted, 0);

        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        assert!(!session.store.exists(&hash));
        let segs: i64 = session
            .connection
            .query_row(
                "SELECT COUNT(*) FROM sync_read_segments WHERE workspace_id='w1'",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert_eq!(segs, 0);
        let nodes: i64 = session
            .connection
            .query_row(
                "SELECT COUNT(*) FROM nodes WHERE id='n-deselected'",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert_eq!(nodes, 0);
        let verified: Option<String> = session
            .connection
            .query_row(
                "SELECT last_verified_at FROM workspaces WHERE id='w1'",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert!(
            verified.is_none(),
            "deselected workspace must not renew last_verified_at"
        );
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn mid_sync_conflict_bumps_summary_version_before_releasing_session_lock() {
        let second_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_second = std::sync::Arc::new(tokio::sync::Notify::new());
        let reached = std::sync::Arc::clone(&second_reached);
        let release = std::sync::Arc::clone(&release_second);

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            async move {
                if req.starts_with("PUT /v1/workspaces/w1/files/first.md ") {
                    (
                        412,
                        String::new(),
                        r#"{"error":"revision_conflict","currentRevisionId":"srv-1"}"#.to_string(),
                    )
                } else if req.starts_with("PUT /v1/workspaces/w1/files/second.md ") {
                    reached.notify_one();
                    release.notified().await;
                    (
                        201,
                        String::new(),
                        r#"{"revisionId":"srv-2","treeVersion":2}"#.to_string(),
                    )
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            let mut engine = OutboxEngine::new(&mut session.connection, &session.store);
            engine
                .save_file("w1", None, None, "first.md", 1, b"first conflict")
                .unwrap();
            engine
                .save_file("w1", None, None, "second.md", 1, b"second stalled")
                .unwrap();
        }
        let pre_conflict_version = state.unsynced_summary().await.unwrap().summary_version;

        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let drain_state = std::sync::Arc::clone(&state);
        let drain_task = tokio::spawn(async move {
            crate::outbox::drain_with_state(&drain_state, epoch, &client, "w1", "token", &|_| {})
                .await
        });

        tokio::time::timeout(std::time::Duration::from_secs(5), second_reached.notified())
            .await
            .expect("second op should be stalled in flight after first op conflicted");

        // While second op is STILL stalled, summary_version must ALREADY reflect the conflict!
        let mid_summary = state.unsynced_summary().await.unwrap();
        assert_eq!(mid_summary.conflicts, 1);
        assert!(
            mid_summary.summary_version > pre_conflict_version,
            "summary_version must bump before releasing session lock on mid-sync conflict"
        );
        let logout_err = state
            .logout_confirmed(Some(pre_conflict_version))
            .await
            .expect_err("stale pre-conflict confirmation must be rejected mid-sync");
        assert!(matches!(logout_err, AppError::Conflict(_)));

        // logout_confirmed bumped sync_epoch before rejecting the stale confirmation.
        release_second.notify_one();
        let _ = tokio::time::timeout(std::time::Duration::from_secs(5), drain_task)
            .await
            .expect("drain timed out")
            .unwrap();
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn create_retry_then_edit_c_never_overwrites_c_with_older_b() {
        let create_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_create = std::sync::Arc::new(tokio::sync::Notify::new());
        let create_attempts = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let final_body = std::sync::Arc::new(std::sync::Mutex::new(String::new()));

        let reached = std::sync::Arc::clone(&create_reached);
        let release = std::sync::Arc::clone(&release_create);
        let attempts = std::sync::Arc::clone(&create_attempts);
        let final_body_w = std::sync::Arc::clone(&final_body);

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            let attempts = std::sync::Arc::clone(&attempts);
            let final_body_w = std::sync::Arc::clone(&final_body_w);
            async move {
                if req.starts_with("PUT /v1/workspaces/w1/files/chain.md ") {
                    let n = attempts.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                    if n == 0 {
                        reached.notify_one();
                        release.notified().await;
                        return (503, String::new(), "{}".to_string());
                    }
                    let body = req.split("\r\n\r\n").nth(1).unwrap_or_default();
                    *final_body_w.lock().unwrap() = format!("create:{body}");
                    return (
                        201,
                        "ETag: \"rev-create-srv\"\r\n".to_string(),
                        r#"{"revisionId":"rev-create-srv","treeVersion":1}"#.to_string(),
                    );
                }
                if req.starts_with("PUT /v1/workspaces/w1/files/nodes/") {
                    let body = req.split("\r\n\r\n").nth(1).unwrap_or_default();
                    *final_body_w.lock().unwrap() = body.to_string();
                    return (
                        200,
                        "ETag: \"rev-c-srv\"\r\n".to_string(),
                        r#"{"revisionId":"rev-c-srv","treeVersion":2}"#.to_string(),
                    );
                }
                (404, String::new(), "{}".to_string())
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        let node_id: String;
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            node_id = OutboxEngine::new(&mut session.connection, &session.store)
                .save_file("w1", None, None, "chain.md", 1, b"edit-A")
                .unwrap();
        }
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let s1 = std::sync::Arc::clone(&state);
        let drain_task = tokio::spawn(async move {
            crate::outbox::drain_with_state(&s1, epoch, &client, "w1", "token", &|_| {}).await
        });

        tokio::time::timeout(std::time::Duration::from_secs(5), create_reached.notified())
            .await
            .expect("create_file A should be in flight");

        // Edit B arrives while A is `sending`.
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            OutboxEngine::new(&mut session.connection, &session.store)
                .save_file("w1", Some(&node_id), None, "chain.md", 1, b"edit-B-older")
                .unwrap();
        }

        // A fails with 503 -> `state='retry'`.
        release_create.notify_one();
        let summary1 = tokio::time::timeout(std::time::Duration::from_secs(5), drain_task)
            .await
            .expect("first drain timed out")
            .unwrap()
            .unwrap();
        assert_eq!(summary1.retried, 1);

        // Edit C arrives after A is back in `retry` with successor B still queued.
        // Tail-only coalescing MUST merge C into B, never into A!
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            OutboxEngine::new(&mut session.connection, &session.store)
                .save_file("w1", Some(&node_id), None, "chain.md", 1, b"edit-C-latest")
                .unwrap();
            let rows: Vec<(String, String)> = session
                .connection
                .prepare("SELECT op_type, state FROM outbox WHERE node_id=?1 ORDER BY seq")
                .unwrap()
                .query_map([&node_id], |r| Ok((r.get(0)?, r.get(1)?)))
                .unwrap()
                .collect::<std::result::Result<_, _>>()
                .unwrap();
            assert_eq!(
                rows,
                vec![
                    ("create_file".to_string(), "retry".to_string()),
                    ("update_file".to_string(), "pending".to_string())
                ]
            );
        }

        let client2 = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let summary2 =
            crate::outbox::drain_with_state(&state, epoch, &client2, "w1", "token", &|_| {})
                .await
                .unwrap();
        assert_eq!(summary2.succeeded, 2);
        assert_eq!(*final_body.lock().unwrap(), "edit-C-latest");
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn delete_node_after_failed_create_with_successor_leaves_no_dangling_rows() {
        let dir = tempfile::tempdir().unwrap();
        let (state, _epoch) = seed_state_session(&dir, "http://127.0.0.1:9");
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            let node_id = OutboxEngine::new(&mut session.connection, &session.store)
                .save_file("w1", None, None, "ephemeral.md", 1, b"create-v1")
                .unwrap();
            // Simulate A claimed `sending` so edit B queues as a successor, then A falls back to `retry`.
            session
                .connection
                .execute(
                    "UPDATE outbox SET state='sending', last_error='claim:test' WHERE node_id=?1",
                    [&node_id],
                )
                .unwrap();
            OutboxEngine::new(&mut session.connection, &session.store)
                .save_file("w1", Some(&node_id), None, "ephemeral.md", 1, b"edit-v2")
                .unwrap();
            crate::outbox::reset_sending(&session.connection).unwrap();

            // Delete uncreated node after failed create + queued successor.
            OutboxEngine::new(&mut session.connection, &session.store)
                .delete_node("w1", &node_id)
                .unwrap();

            let remaining_ops: i64 = session
                .connection
                .query_row(
                    "SELECT COUNT(*) FROM outbox WHERE node_id=?1",
                    [&node_id],
                    |r| r.get(0),
                )
                .unwrap();
            let remaining_nodes: i64 = session
                .connection
                .query_row("SELECT COUNT(*) FROM nodes WHERE id=?1", [&node_id], |r| {
                    r.get(0)
                })
                .unwrap();
            assert_eq!(remaining_ops, 0, "all unfinished ops must be cancelled");
            assert_eq!(remaining_nodes, 0, "local-only node must be removed");

            // Now verify deleting while a row is actively `sending` appends at tail safely.
            let node2 = OutboxEngine::new(&mut session.connection, &session.store)
                .save_file("w1", None, None, "inflight.md", 1, b"inflight")
                .unwrap();
            let op_create: String = session
                .connection
                .query_row("SELECT op_id FROM outbox WHERE node_id=?1", [&node2], |r| {
                    r.get(0)
                })
                .unwrap();
            session
                .connection
                .execute(
                    "UPDATE outbox SET state='sending', last_error='claim:active' WHERE op_id=?1",
                    [&op_create],
                )
                .unwrap();
            OutboxEngine::new(&mut session.connection, &session.store)
                .delete_node("w1", &node2)
                .unwrap();
            let ops: Vec<(String, String, Option<String>)> = session
                .connection
                .prepare(
                    "SELECT op_type, state, depends_on FROM outbox WHERE node_id=?1 ORDER BY seq",
                )
                .unwrap()
                .query_map([&node2], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))
                .unwrap()
                .collect::<std::result::Result<_, _>>()
                .unwrap();
            assert_eq!(ops.len(), 2);
            assert_eq!(ops[0].0, "create_file");
            assert_eq!(ops[0].1, "sending");
            assert_eq!(ops[1].0, "delete_node");
            assert_eq!(ops[1].1, "pending");
            assert_eq!(ops[1].2.as_deref(), Some(op_create.as_str()));
        }
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn segmented_download_429_persists_retry_delay_and_preserves_saved_segments() {
        use sha2::{Digest, Sha256};

        let body = "0123456789abcdefghij"; // 20 bytes, 2 segments of 10 bytes
        let hash = crate::config::to_hex(&Sha256::digest(body.as_bytes()));
        let req_count = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let count = std::sync::Arc::clone(&req_count);
        let hash_clone = hash.clone();

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let count = std::sync::Arc::clone(&count);
            let hash_clone = hash_clone.clone();
            async move {
                if req.contains("/sync/manifest") {
                    (
                        200,
                        "ETag: \"m-429\"\r\n".to_string(),
                        format!(
                            r#"{{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[{{"id":"n-seg429","parentId":null,"name":"seg.md","kind":1,"treeVersion":1,"sortOrder":0,"currentRevisionId":"rev-seg429","revision":{{"id":"rev-seg429","sha256":"{hash_clone}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:00Z"}}}}]}}"#,
                            body.len()
                        ),
                    )
                } else if req.contains("/revisions/rev-seg429/content") {
                    let n = count.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                    if n == 0 {
                        (
                            206,
                            format!("Content-Range: bytes 0-9/{}\r\n", body.len()),
                            body[..10].to_string(),
                        )
                    } else if n == 1 {
                        (429, "Retry-After: 45\r\n".to_string(), "{}".to_string())
                    } else {
                        (
                            206,
                            format!("Content-Range: bytes 10-19/{}\r\n", body.len()),
                            body[10..].to_string(),
                        )
                    }
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let mut policy = state.policy();
        policy.sync_segment_bytes = 10;
        let report = engine::sync_workspace_with_state(
            &state,
            epoch,
            &client,
            "token",
            "w1",
            &policy,
            &|_| {},
        )
        .await
        .unwrap();
        assert_eq!(report.retry_after_seconds, Some(45));

        // Segment 0 must remain saved and sync_read_delays must record the retry deadline.
        {
            let guard = state.session_lock().await;
            let session = guard.as_ref().unwrap();
            let segs: i64 = session
                .connection
                .query_row(
                    "SELECT COUNT(*) FROM sync_read_segments WHERE workspace_id='w1' AND revision_id='rev-seg429'",
                    [],
                    |r| r.get(0),
                )
                .unwrap();
            assert_eq!(segs, 1);
            let delay = crate::sync::retry_delay(&session.connection, "w1").unwrap();
            assert!(delay.is_some_and(|s| s > 0 && s <= 45));
            // Expire delay to verify seamless resume without re-downloading segment 0.
            session
                .connection
                .execute("DELETE FROM sync_read_delays WHERE workspace_id='w1'", [])
                .unwrap();
        }
        let report2 = engine::sync_workspace_with_state(
            &state,
            epoch,
            &client,
            "token",
            "w1",
            &policy,
            &|_| {},
        )
        .await
        .unwrap();
        assert_eq!(report2.downloaded, 1);
        assert_eq!(report2.upserted, 1);
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn segmented_download_404_skips_missing_blob_and_applies_other_nodes() {
        use sha2::{Digest, Sha256};

        let ok_body = "good-second-blob";
        let ok_hash = crate::config::to_hex(&Sha256::digest(ok_body.as_bytes()));
        let missing_hash = crate::config::to_hex(&Sha256::digest(b"missing-blob-bytes"));
        let ok_hash_c = ok_hash.clone();

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let ok_hash_c = ok_hash_c.clone();
            let missing_hash = missing_hash.clone();
            async move {
                if req.contains("/sync/manifest") {
                    (
                        200,
                        "ETag: \"m-404\"\r\n".to_string(),
                        format!(
                            r#"{{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[
                                {{"id":"n-missing","parentId":null,"name":"missing.md","kind":1,"treeVersion":1,"sortOrder":0,"currentRevisionId":"rev-miss","revision":{{"id":"rev-miss","sha256":"{missing_hash}","length":18,"contentType":"text/markdown","createdAt":"2026-12-20T00:00:00Z"}}}},
                                {{"id":"n-ok","parentId":null,"name":"ok.md","kind":1,"treeVersion":1,"sortOrder":1,"currentRevisionId":"rev-ok","revision":{{"id":"rev-ok","sha256":"{ok_hash_c}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:00Z"}}}}
                            ]}}"#,
                            ok_body.len()
                        ),
                    )
                } else if req.contains("/revisions/rev-miss/content") {
                    (404, String::new(), "{}".to_string())
                } else if req.contains("/revisions/rev-ok/content") {
                    (200, String::new(), ok_body.to_string())
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let policy = state.policy();
        let report = engine::sync_workspace_with_state(
            &state,
            epoch,
            &client,
            "token",
            "w1",
            &policy,
            &|_| {},
        )
        .await
        .unwrap();
        assert_eq!(report.downloaded, 1);
        assert_eq!(report.upserted, 2);
        assert_eq!(report.online_only, 1);
        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        assert!(session.store.exists(&ok_hash));
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn deselect_during_two_blob_pull_removes_orphan_revisions_and_blobs() {
        use sha2::{Digest, Sha256};

        let body1 = "orphan-first-blob-bytes";
        let hash1 = crate::config::to_hex(&Sha256::digest(body1.as_bytes()));
        let body2 = "stalled-second-blob-bytes";
        let hash2 = crate::config::to_hex(&Sha256::digest(body2.as_bytes()));
        let blob2_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_blob2 = std::sync::Arc::new(tokio::sync::Notify::new());
        let reached = std::sync::Arc::clone(&blob2_reached);
        let release = std::sync::Arc::clone(&release_blob2);
        let h1 = hash1.clone();
        let h2 = hash2.clone();

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            let h1 = h1.clone();
            let h2 = h2.clone();
            async move {
                if req.contains("/sync/manifest") {
                    (
                        200,
                        "ETag: \"m-two\"\r\n".to_string(),
                        format!(
                            r#"{{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[
                                {{"id":"n-brand-1","parentId":null,"name":"one.md","kind":1,"treeVersion":1,"sortOrder":0,"currentRevisionId":"rev-brand-1","revision":{{"id":"rev-brand-1","sha256":"{h1}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:00Z"}}}},
                                {{"id":"n-brand-2","parentId":null,"name":"two.md","kind":1,"treeVersion":1,"sortOrder":1,"currentRevisionId":"rev-brand-2","revision":{{"id":"rev-brand-2","sha256":"{h2}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:00Z"}}}}
                            ]}}"#,
                            body1.len(),
                            body2.len()
                        ),
                    )
                } else if req.contains("/revisions/rev-brand-1/content") {
                    (200, String::new(), body1.to_string())
                } else if req.contains("/revisions/rev-brand-2/content") {
                    reached.notify_one();
                    release.notified().await;
                    (200, String::new(), body2.to_string())
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        let client = ApiClient::new(
            Url::parse(&origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let policy = state.policy();
        let s1 = std::sync::Arc::clone(&state);
        let sync_task = tokio::spawn(async move {
            engine::sync_workspace_with_state(&s1, epoch, &client, "token", "w1", &policy, &|_| {})
                .await
        });

        tokio::time::timeout(std::time::Duration::from_secs(5), blob2_reached.notified())
            .await
            .expect("blob #1 should be downloaded and blob #2 stalled");

        // Deselect workspace while blob #2 is stalled (before apply_manifest created nodes rows).
        set_sync_mode_in_state(&state, "w1", "none").await.unwrap();
        release_blob2.notify_one();
        let _ = tokio::time::timeout(std::time::Duration::from_secs(5), sync_task)
            .await
            .expect("sync timed out")
            .unwrap()
            .unwrap();

        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        let _ = crate::security::collect_garbage(&session.connection, &session.store);
        let rev_count: i64 = session
            .connection
            .query_row(
                "SELECT COUNT(*) FROM revisions WHERE workspace_id='w1' AND source='server'",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert_eq!(rev_count, 0, "orphan server revisions must be scrubbed");
        assert!(
            !session.store.exists(&hash1),
            "blob #1 must be removed from BlobStore after deselection + GC"
        );
        assert!(!session.store.exists(&hash2));
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn foreground_drain_node_with_412_followup_put_bumps_cache_generation_and_prevents_revert(
    ) {
        use sha2::{Digest, Sha256};

        let stale_body = "stale-manifest-body";
        let stale_hash = crate::config::to_hex(&Sha256::digest(stale_body.as_bytes()));
        let retry_body = "drainRetriedAckBody";
        let retry_hash = crate::config::to_hex(&Sha256::digest(retry_body.as_bytes()));
        let manifest_attempts = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let first_manifest = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_manifest = std::sync::Arc::new(tokio::sync::Notify::new());

        let attempts = std::sync::Arc::clone(&manifest_attempts);
        let reached = std::sync::Arc::clone(&first_manifest);
        let release = std::sync::Arc::clone(&release_manifest);
        let stale_hash_c = stale_hash.clone();
        let retry_hash_c = retry_hash.clone();

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let attempts = std::sync::Arc::clone(&attempts);
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            let stale_hash_c = stale_hash_c.clone();
            let retry_hash_c = retry_hash_c.clone();
            async move {
                if req.contains("/sync/manifest") {
                    let n = attempts.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                    if n == 0 {
                        reached.notify_one();
                        release.notified().await;
                        (
                            200,
                            "ETag: \"m-stale\"\r\n".to_string(),
                            format!(
                                r#"{{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[{{"id":"n-existing","parentId":null,"name":"existing.md","kind":1,"treeVersion":1,"sortOrder":0,"currentRevisionId":"rev-stale","revision":{{"id":"rev-stale","sha256":"{stale_hash_c}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:00Z"}}}}]}}"#,
                                stale_body.len()
                            ),
                        )
                    } else {
                        (
                            200,
                            "ETag: \"m-fresh\"\r\n".to_string(),
                            format!(
                                r#"{{"workspaceId":"w1","name":"个人空间","role":4,"nodes":[{{"id":"n-existing","parentId":null,"name":"existing.md","kind":1,"treeVersion":2,"sortOrder":0,"currentRevisionId":"rev-ack","revision":{{"id":"rev-ack","sha256":"{retry_hash_c}","length":{},"contentType":"text/markdown","createdAt":"2026-12-20T00:00:01Z"}}}}]}}"#,
                                retry_body.len()
                            ),
                        )
                    }
                } else if req.starts_with("PUT /v1/workspaces/w1/files/nodes/n-existing/content ") {
                    (
                        200,
                        "ETag: \"rev-ack\"\r\n".to_string(),
                        r#"{"id":"n-existing","revisionId":"rev-ack","treeVersion":2}"#.to_string(),
                    )
                } else if req.starts_with("PUT /v1/workspaces/w1/files/existing.md ") {
                    (
                        412,
                        String::new(),
                        r#"{"error":"revision_conflict","currentRevisionId":"rev-ack"}"#.to_string(),
                    )
                } else if req.contains("/revisions/rev-stale/content") {
                    (200, String::new(), stale_body.to_string())
                } else if req.contains("/revisions/rev-ack/content") {
                    (200, String::new(), retry_body.to_string())
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);

        let url = Url::parse(&origin).unwrap();
        let http = reqwest::Client::builder().no_proxy().build().unwrap();
        let sync_client = ApiClient::new(url.clone(), http.clone());
        let fg_client = ApiClient::new(url.clone(), http.clone());
        let creds: std::sync::Arc<dyn CredentialStore> =
            std::sync::Arc::new(TestCredentials::default());
        let auth = AuthManager::new(url, http, creds, "u1");
        auth.store(&crate::auth::StoredToken {
            access_token: "tok-1".into(),
            refresh_token: "ref-1".into(),
            expires_at: future_unix(3600),
        })
        .unwrap();

        let policy = state.policy();
        let s1 = std::sync::Arc::clone(&state);
        let sync_task = tokio::spawn(async move {
            engine::sync_workspace_with_state(
                &s1,
                epoch,
                &sync_client,
                "token",
                "w1",
                &policy,
                &|_| {},
            )
            .await
        });

        tokio::time::timeout(std::time::Duration::from_secs(5), first_manifest.notified())
            .await
            .expect("stale manifest fetch should be in flight");

        // Now queue an offline edit on n-existing while the stale manifest fetch is in flight,
        // then drive real `write_online_file` so `drain_node` acknowledges `rev-ack` right before
        // the follow-up PUT returns 412. `cache_generation` MUST bump and trigger a refetch!
        let local_rev: String;
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut().unwrap();
            OutboxEngine::new(&mut session.connection, &session.store)
                .save_file(
                    "w1",
                    Some("n-existing"),
                    None,
                    "existing.md",
                    1,
                    retry_body.as_bytes(),
                )
                .unwrap();
            local_rev = session
                .connection
                .query_row(
                    "SELECT current_revision_id FROM nodes WHERE id='n-existing'",
                    [],
                    |r| r.get(0),
                )
                .unwrap();
        }
        let mut headers = HashMap::from([
            ("if-match".into(), format!("\"{local_rev}\"")),
            ("content-type".into(), "text/markdown".into()),
        ]);
        let gen_before_fg = state.cache_generation();
        let fg_payload = {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut();
            write_online_file(
                &state,
                &auth,
                &fg_client,
                session,
                "/v1/workspaces/w1/files/existing.md",
                "w1",
                &["existing.md".to_string()],
                &mut headers,
                b"followup-412",
            )
            .await
            .unwrap()
        };
        assert_eq!(fg_payload.status, 412);
        assert!(
            state.cache_generation() > gen_before_fg,
            "write_online_file must bump cache_generation after drain_node even when follow-up PUT returns 412"
        );

        release_manifest.notify_one();
        let _ = tokio::time::timeout(std::time::Duration::from_secs(5), sync_task)
            .await
            .expect("sync timed out")
            .unwrap()
            .unwrap();

        assert!(
            manifest_attempts.load(std::sync::atomic::Ordering::SeqCst) >= 2,
            "drain_node ack before 412 must bump cache_generation and trigger refetch"
        );
        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        let current_rev: String = session
            .connection
            .query_row(
                "SELECT current_revision_id FROM nodes WHERE id='n-existing'",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert_eq!(current_rev, "rev-ack");
        server_task.abort();
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn not_modified_repair_reindexes_repaired_node_despite_unrelated_foreground_save() {
        use sha2::{Digest, Sha256};

        let repaired_body = "repairedBodySearchToken";
        let repaired_hash = crate::config::to_hex(&Sha256::digest(repaired_body.as_bytes()));
        let repair_reached = std::sync::Arc::new(tokio::sync::Notify::new());
        let release_repair = std::sync::Arc::new(tokio::sync::Notify::new());
        let reached = std::sync::Arc::clone(&repair_reached);
        let release = std::sync::Arc::clone(&release_repair);

        let (origin, server_task) = spawn_gated_http_mock(move |req| {
            let reached = std::sync::Arc::clone(&reached);
            let release = std::sync::Arc::clone(&release);
            async move {
                if req.contains("/sync/manifest") {
                    (304, String::new(), String::new())
                } else if req.contains("/revisions/r-old/content") {
                    reached.notify_one();
                    release.notified().await;
                    (200, String::new(), repaired_body.to_string())
                } else if req.starts_with("PUT /v1/workspaces/w1/files/other.md ") {
                    (
                        200,
                        "ETag: \"r-other-2\"\r\n".to_string(),
                        r#"{"id":"n-other","revisionId":"r-other-2","treeVersion":2,"contentType":"text/markdown"}"#.to_string(),
                    )
                } else {
                    (404, String::new(), "{}".to_string())
                }
            }
        })
        .await;

        let dir = tempfile::tempdir().unwrap();
        let (state, epoch) = seed_state_session(&dir, &origin);
        {
            let guard = state.session_lock().await;
            let session = guard.as_ref().unwrap();
            session
                .connection
                .execute(
                    "UPDATE workspaces SET manifest_etag='\"m1\"' WHERE id='w1'",
                    [],
                )
                .unwrap();
            // Seed missing revision row for n-existing (blob not in store) + unrelated n-other.
            session
                .connection
                .execute(
                    "INSERT INTO revisions (id, node_id, workspace_id, sha256, length, content_type, created_at, source)
                     VALUES ('r-old', 'n-existing', 'w1', ?1, ?2, 'text/markdown', '1', 'server')",
                    rusqlite::params![repaired_hash, repaired_body.len() as i64],
                )
                .unwrap();
            session
                .connection
                .execute(
                    "INSERT INTO nodes (id, server_id, workspace_id, parent_id, name, normalized_name,
                         kind, tree_version, sort_order, current_revision_id, server_revision_id, local_state)
                     VALUES ('n-other', 'n-other', 'w1', NULL, 'other.md', 'OTHER.MD', 1, 1, 1, 'r-other-1', 'r-other-1', 'synced')",
                    [],
                )
                .unwrap();
        }

        let url = Url::parse(&origin).unwrap();
        let http = reqwest::Client::builder().no_proxy().build().unwrap();
        let sync_client = ApiClient::new(url.clone(), http.clone());
        let fg_client = ApiClient::new(url.clone(), http.clone());
        let creds: std::sync::Arc<dyn CredentialStore> =
            std::sync::Arc::new(TestCredentials::default());
        let auth = AuthManager::new(url, http, creds, "u1");
        auth.store(&crate::auth::StoredToken {
            access_token: "tok-1".into(),
            refresh_token: "ref-1".into(),
            expires_at: future_unix(3600),
        })
        .unwrap();

        let policy = state.policy();
        let s1 = std::sync::Arc::clone(&state);
        let sync_task = tokio::spawn(async move {
            engine::sync_workspace_with_state(
                &s1,
                epoch,
                &sync_client,
                "token",
                "w1",
                &policy,
                &|_| {},
            )
            .await
        });

        tokio::time::timeout(std::time::Duration::from_secs(5), repair_reached.notified())
            .await
            .expect("304 repair should be downloading missing blob");

        // Unrelated foreground save bumps global cache_generation while 304 repair is in flight.
        let mut headers = HashMap::from([
            ("if-match".into(), "\"r-other-1\"".into()),
            ("content-type".into(), "text/markdown".into()),
        ]);
        {
            let mut guard = state.session_lock().await;
            let session = guard.as_mut();
            let payload = write_online_file(
                &state,
                &auth,
                &fg_client,
                session,
                "/v1/workspaces/w1/files/other.md",
                "w1",
                &["other.md".to_string()],
                &mut headers,
                b"unrelated-save",
            )
            .await
            .unwrap();
            assert_eq!(payload.status, 200);
        }

        release_repair.notify_one();
        let _ = tokio::time::timeout(std::time::Duration::from_secs(5), sync_task)
            .await
            .expect("304 repair sync timed out")
            .unwrap()
            .unwrap();

        let hits = local_search_in_state(&state, "repairedBodySearchToken", 10)
            .await
            .unwrap();
        assert!(
            hits.iter().any(|h| h.node_id == "n-existing"),
            "repaired blob must still be reindexed in FTS even when an unrelated node bumped cache_generation"
        );
        server_task.abort();
    }
}
