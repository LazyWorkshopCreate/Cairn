use crate::{
    api::ApiClient,
    auth::{self, AuthManager, CredentialStore, SystemKeyring},
    blob_store::BlobStore,
    bootstrap::PairingQueue,
    config::{self, DesktopConfig},
    db,
    error::{AppError, Result},
    pairing::{PairingPreview, PairingRequest},
    security::{self, DesktopPolicy},
};
use reqwest::Client;
use rusqlite::Connection;
use serde::Serialize;
use std::{
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, AtomicU64, Ordering},
        Arc, Mutex as StdMutex, RwLock,
    },
    time::Duration,
};
use tokio::sync::{Mutex, RwLock as AsyncRwLock};
use url::Url;

/// 已登录会话：SQLite 与 Blob 仓按「服务器 Origin + 用户」隔离（§6.1）。
pub struct Session {
    pub user_id: String,
    pub display_name: String,
    pub connection: Connection,
    pub store: BlobStore,
}

type DeviceAuth = AuthManager<Arc<dyn CredentialStore>>;

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SessionStatus {
    pub access_epoch: u64,
    pub signed_in: bool,
    pub instance_id: String,
    pub user_id: Option<String>,
    pub display_name: Option<String>,
    pub server: String,
    pub last_verified_at: Option<String>,
}

#[derive(Clone, Copy, Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum DesktopAccessStatus {
    Online,
    Unpaired,
    NetworkOffline,
    LeaseExpired,
    DeviceRevoked,
    InstanceMismatch,
}

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct UnsyncedWorkspaceSummary {
    pub workspace_id: String,
    pub workspace_name: String,
    pub pending_ops: usize,
    pub conflicts: usize,
    pub editor_buffers: usize,
}

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct UnsyncedSummary {
    pub summary_version: u64,
    pub pending_ops: usize,
    pub conflicts: usize,
    pub editor_buffers: usize,
    pub has_unsynced: bool,
    pub workspaces: Vec<UnsyncedWorkspaceSummary>,
}

#[derive(Clone)]
struct PolicyBinding {
    directory: PathBuf,
    origin: String,
    user_id: String,
    data_key: [u8; 32],
}

/// 桌面端唯一状态：窗口之间共享，权限边界由命令层的窗口 label 校验保证（§10.2）。
pub struct DesktopState {
    config_root: PathBuf,
    data_root: PathBuf,
    credentials: Arc<dyn CredentialStore>,
    instance_id: RwLock<String>,
    online: AtomicBool,
    revoked: AtomicBool,
    mismatch: AtomicBool,
    server: RwLock<Option<Url>>,
    auth: AsyncRwLock<Option<Arc<DeviceAuth>>>,
    pending: PairingQueue,
    identity_transition: Mutex<()>,
    /// 串行化后台与手动同步轮次；锁顺序约定：总是先取 `sync_run` 再短暂取 `session`，
    /// 网络 I/O 期间不持有 `session`，避免阻塞 `local_search` 等本地读写。
    sync_run: Mutex<()>,
    session: Mutex<Option<Session>>,
    policy: RwLock<DesktopPolicy>,
    policy_binding: StdMutex<Option<PolicyBinding>>,
    summary_version: AtomicU64,
    /// 本地前台在线写入/冲突解决变更代际：用于丢弃在途拉取的过期 manifest。
    cache_generation: AtomicU64,
    /// 离线范围切换代际：防止 `full -> none -> full` ABA 竞态把过期拉取写回。
    sync_mode_generation: AtomicU64,
    sync_epoch: tokio::sync::watch::Sender<u64>,
    /// 记录「已通过未同步摘要校验、但目录删除失败」的待清理目录，允许下次退出/切服重试。
    pending_cleanup: StdMutex<Option<PathBuf>>,
    external_login_attempt_seq: std::sync::atomic::AtomicU64,
    external_login_cancel: StdMutex<Option<(u64, tokio::sync::watch::Sender<bool>)>>,
}

impl DesktopState {
    pub fn new(config_root: PathBuf, data_root: PathBuf) -> Result<Self> {
        Self::with_credentials(config_root, data_root, Arc::new(SystemKeyring))
    }

    pub fn with_credentials(
        config_root: PathBuf,
        data_root: PathBuf,
        credentials: Arc<dyn CredentialStore>,
    ) -> Result<Self> {
        Ok(Self {
            config_root,
            data_root,
            credentials,
            instance_id: RwLock::new(String::new()),
            online: AtomicBool::new(false),
            revoked: AtomicBool::new(false),
            mismatch: AtomicBool::new(false),
            server: RwLock::new(None),
            auth: AsyncRwLock::new(None),
            pending: PairingQueue::default(),
            identity_transition: Mutex::new(()),
            sync_run: Mutex::new(()),
            session: Mutex::new(None),
            policy: RwLock::new(DesktopPolicy::fail_closed()),
            policy_binding: StdMutex::new(None),
            summary_version: AtomicU64::new(1),
            cache_generation: AtomicU64::new(1),
            sync_mode_generation: AtomicU64::new(1),
            sync_epoch: tokio::sync::watch::channel(1).0,
            pending_cleanup: StdMutex::new(None),
            external_login_attempt_seq: std::sync::atomic::AtomicU64::new(0),
            external_login_cancel: StdMutex::new(None),
        })
    }

    pub async fn initialize_launch(
        mut self,
        server: Option<&str>,
        startup_pairing: PairingQueue,
    ) -> Self {
        if let Some(server) = server {
            if let Err(error) = self.apply_server_argument(server).await {
                tracing::warn!("--server ignored: {error}");
            }
        }
        if let Err(error) = self.initialize().await {
            tracing::warn!("desktop session restore failed: {error}");
        }
        // Initial server configuration can drop the session and clear its pairing queue.
        self.pending = startup_pairing;
        self
    }

    pub fn bump_summary_version(&self) -> u64 {
        self.summary_version.fetch_add(1, Ordering::SeqCst) + 1
    }

    pub fn cache_generation(&self) -> u64 {
        self.cache_generation.load(Ordering::SeqCst)
    }

    pub fn bump_cache_generation(&self) -> u64 {
        self.cache_generation.fetch_add(1, Ordering::SeqCst) + 1
    }

    pub fn sync_mode_generation(&self) -> u64 {
        self.sync_mode_generation.load(Ordering::SeqCst)
    }

    pub fn bump_sync_mode_generation(&self) -> u64 {
        self.sync_mode_generation.fetch_add(1, Ordering::SeqCst) + 1
    }

    #[cfg(test)]
    pub fn is_sync_run_locked(&self) -> bool {
        self.sync_run.try_lock().is_err()
    }

    pub fn current_sync_epoch(&self) -> u64 {
        *self.sync_epoch.borrow()
    }

    /// 启动时恢复服务器地址与上次登录用户：只知道用户 ID 才能定位凭据库条目，
    /// 因此把「上次登录用户」作为非敏感提示记在 desktop.json（§5.1）。
    pub async fn initialize(&self) -> Result<()> {
        let config = config::load(&self.config_root)?;
        if config.server.is_empty() {
            return Ok(());
        }
        let server =
            config::consented_server(&config.server, config.private_http_origin.as_deref())?;
        *self.server.write().unwrap() = Some(server.clone());
        if config.user_id.is_empty() {
            return Ok(());
        }
        if config.instance_id.is_empty() {
            return Err(AppError::Config("现有配置缺少服务器实例标识。".into()));
        }
        *self.instance_id.write().unwrap() = config.instance_id.clone();
        let http = config::http_client(Some(&server))?;
        let auth = Arc::new(AuthManager::new_bound(
            server,
            http,
            self.credentials.clone(),
            &config.instance_id,
            &config.user_id,
        ));
        *self.auth.write().await = Some(Arc::clone(&auth));
        self.revoked.store(
            config.device_revoked || auth.load()?.is_none(),
            Ordering::SeqCst,
        );
        self.open_session(&auth, &config.user_id, &config.display_name)
            .await?;
        Ok(())
    }

    pub async fn bootstrap_local(&self, data_directory: &std::path::Path) -> Result<bool> {
        use crate::bootstrap::{self, LocalServer};

        let _transition = self.identity_transition.lock().await;
        let saved = config::load(&self.config_root)?;
        if !saved.user_id.is_empty() || saved.device_revoked {
            return Ok(false);
        }
        let Some(generation) = self.pending.bootstrap_generation() else {
            return Ok(false);
        };
        let Some(local) = LocalServer::discover(data_directory)? else {
            return Ok(false);
        };
        if bootstrap::is_blocked(&self.config_root, local.instance_id)? {
            return Ok(false);
        }
        let (server, _) = config::normalize_server(&local.origin())?;
        if self.server().is_some_and(|existing| existing != server)
            || (!saved.server.is_empty()
                && config::consented_server(&saved.server, saved.private_http_origin.as_deref())?
                    != server)
        {
            return Ok(false);
        }
        let expected = local.instance_id.to_string();
        let http = config::http_client(Some(&server))?;
        let instance = fetch_instance(&server, &http).await;
        if self.pending.bootstrap_generation() != Some(generation) {
            return Ok(false);
        }
        if instance? != expected {
            return Err(AppError::InstanceMismatch);
        }
        let request = local.request(data_directory).await;
        if self.pending.bootstrap_generation() != Some(generation) {
            return Ok(false);
        }
        self.install_pairing(request?, false, None, Some((&expected, generation)))
            .await
    }

    pub fn server(&self) -> Option<Url> {
        self.server.read().unwrap().clone()
    }

    pub fn require_server(&self) -> Result<Url> {
        self.server()
            .ok_or_else(|| AppError::Validation("尚未设置管理站点地址。".into()))
    }

    pub fn authenticated_api_client(&self, auth: &DeviceAuth, epoch: u64) -> ApiClient {
        ApiClient::new(auth.server().clone(), auth.http().clone())
            .with_access_epoch(self.sync_epoch.subscribe(), epoch)
    }

    pub fn policy(&self) -> DesktopPolicy {
        self.policy.read().unwrap().clone()
    }

    pub fn set_policy(&self, policy: DesktopPolicy) {
        *self.policy.write().unwrap() = policy;
    }

    /// 联网刷新策略并签名落盘（绑定 Origin + UserId）；请求失败保留既有快照或 Fail-Closed，绝不放宽。
    pub async fn refresh_policy(&self, client: &ApiClient, token: &str) -> Result<DesktopPolicy> {
        let epoch = self.current_sync_epoch();
        let binding = self.policy_binding.lock().unwrap().clone();
        let fetched = security::fetch_policy(client, token).await?;
        let guard = self.session.lock().await;
        if self.current_sync_epoch() != epoch {
            return Err(AppError::DesktopAccessUnavailable);
        }
        if let Some(ref b) = binding {
            if b.origin != self.storage_origin(client.server())
                || (!self.instance_id.read().unwrap().is_empty()
                    && !fetched.matches_identity(&self.instance_id.read().unwrap(), &b.user_id))
            {
                return Err(AppError::DesktopAccessUnavailable);
            }
            security::save_policy_snapshot(
                &b.directory,
                &b.data_key,
                &b.origin,
                &b.user_id,
                &fetched,
            )?;
        }
        self.set_policy(fetched.clone());

        if !fetched.allow_site_offline {
            if let Some(session) = guard.as_ref() {
                let _ = crate::sites::purge_sites(&session.connection);
            }
        }
        Ok(fetched)
    }

    /// 切换服务器必须清空旧会话：缓存按 Origin 分库，不能串用（§13.2 场景 14）。
    /// 若已登录且存在未同步草稿/冲突，必须经用户通过单调 `summary_version` 确认后先关闭句柄再删除旧目录。
    pub async fn set_server(&self, input: &str) -> Result<Url> {
        self.set_server_confirmed(input, None).await
    }

    pub async fn set_server_confirmed(
        &self,
        input: &str,
        confirmed_version: Option<u64>,
    ) -> Result<Url> {
        let _transition = self.identity_transition.lock().await;
        let saved = config::load(&self.config_root)?;
        let server = config::consented_server(input, saved.private_http_origin.as_deref())?;
        if self.server().as_ref() == Some(&server)
            || (!saved.server.is_empty()
                && config::consented_server(&saved.server, saved.private_http_origin.as_deref())?
                    == server)
        {
            *self.server.write().unwrap() = Some(server.clone());
            return Ok(server);
        }
        let has_session_or_auth = self.session.lock().await.is_some()
            || self.auth.read().await.is_some()
            || !saved.user_id.is_empty();
        if has_session_or_auth {
            self.destroy_session_and_data(confirmed_version, true)
                .await?;
        } else {
            self.drop_session().await;
        }
        *self.server.write().unwrap() = Some(server.clone());
        config::save(
            &self.config_root,
            &DesktopConfig {
                server: server.to_string(),
                ..DesktopConfig::default()
            },
        )?;
        Ok(server)
    }

    /// 命令行 `--server` 只用于首次配置：已有不同的服务器地址时忽略，避免一次
    /// 启动参数就静默清掉用户身份与本地缓存（§13.2 场景 14）。
    pub async fn apply_server_argument(&self, input: &str) -> Result<bool> {
        let server = config::consented_server(input, None)?;
        let saved = config::load(&self.config_root)?;
        if !saved.server.is_empty() {
            let current =
                config::consented_server(&saved.server, saved.private_http_origin.as_deref())?;
            if current != server {
                tracing::warn!("--server ignored: saved server is {current}, got {server}");
                return Ok(false);
            }
            *self.server.write().unwrap() = Some(server);
            return Ok(true);
        }
        self.set_server(input).await?;
        Ok(true)
    }

    pub fn set_pending_pairing(&self, request: PairingRequest) -> PairingPreview {
        self.pending.set(request)
    }

    pub fn pending_pairing(&self) -> Option<PairingPreview> {
        self.pending
            .0
            .lock()
            .unwrap()
            .request
            .as_ref()
            .map(PairingRequest::preview)
    }

    pub fn cancel_pairing(&self, id: uuid::Uuid) {
        let mut queue = self.pending.0.lock().unwrap();
        let pending = &mut queue.request;
        if pending.as_ref().is_some_and(|request| request.id == id) {
            pending.take();
        }
    }

    pub fn begin_external_login_cancel(&self) -> (u64, tokio::sync::watch::Receiver<bool>) {
        let attempt_id = self
            .external_login_attempt_seq
            .fetch_add(1, std::sync::atomic::Ordering::Relaxed)
            + 1;
        let (tx, rx) = tokio::sync::watch::channel(false);
        if let Some((_, previous)) = self
            .external_login_cancel
            .lock()
            .unwrap()
            .replace((attempt_id, tx))
        {
            let _ = previous.send(true);
        }
        (attempt_id, rx)
    }

    pub fn clear_external_login_cancel(&self, attempt_id: u64) {
        let mut slot = self.external_login_cancel.lock().unwrap();
        if slot.as_ref().is_some_and(|(id, _)| *id == attempt_id) {
            slot.take();
        }
    }

    pub fn cancel_external_login(&self) {
        if let Some((_, tx)) = self.external_login_cancel.lock().unwrap().take() {
            let _ = tx.send(true);
        }
    }

    #[cfg(test)]
    pub(crate) fn has_active_external_login_cancel(&self) -> bool {
        self.external_login_cancel.lock().unwrap().is_some()
    }

    pub async fn fetch_auth_providers(
        &self,
        server_input: &str,
        allow_private_http: bool,
    ) -> Result<crate::external_login::ServerAuthProvidersInfo> {
        let (normalized, transport) = config::normalize_server(server_input)?;
        let private_http = transport == config::Transport::Consent;
        let consent = (private_http && allow_private_http).then(|| config::origin(&normalized));
        let server = config::consented_server(normalized.as_str(), consent.as_deref())?;
        let http = config::http_client(Some(&server))?;
        crate::external_login::fetch_server_auth_providers(&server, &http, private_http).await
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn install_external_login(
        &self,
        server: &Url,
        http: &Client,
        expected_instance: &str,
        private_http_origin: Option<String>,
        code: zeroize::Zeroizing<String>,
        code_verifier: zeroize::Zeroizing<String>,
        cancel_attempt: Option<(u64, tokio::sync::watch::Receiver<bool>)>,
    ) -> Result<SessionStatus> {
        fn check_cancelled(cancel_rx: &Option<tokio::sync::watch::Receiver<bool>>) -> Result<()> {
            if cancel_rx.as_ref().is_some_and(|rx| *rx.borrow()) {
                return Err(AppError::Validation("已取消浏览器登录。".into()));
            }
            Ok(())
        }
        async fn wait_cancelled(rx: &mut tokio::sync::watch::Receiver<bool>) {
            while !*rx.borrow() {
                if rx.changed().await.is_err() {
                    std::future::pending::<()>().await;
                }
            }
        }
        async fn race_cancel<T, F: std::future::Future<Output = Result<T>>>(
            cancel_rx: &mut Option<tokio::sync::watch::Receiver<bool>>,
            fut: F,
        ) -> Result<T> {
            check_cancelled(cancel_rx)?;
            if let Some(rx) = cancel_rx.as_mut() {
                tokio::select! {
                    biased;
                    _ = wait_cancelled(rx) => Err(AppError::Validation("已取消浏览器登录。".into())),
                    res = fut => res,
                }
            } else {
                fut.await
            }
        }

        let (attempt_id, mut cancel_rx) = match cancel_attempt {
            Some((id, rx)) => (Some(id), Some(rx)),
            None => (None, None),
        };

        check_cancelled(&cancel_rx)?;
        let _transition = race_cancel(&mut cancel_rx, async {
            Ok(self.identity_transition.lock().await)
        })
        .await?;
        check_cancelled(&cancel_rx)?;
        race_cancel(&mut cancel_rx, self.require_disconnected()).await?;
        let current_instance = race_cancel(&mut cancel_rx, fetch_instance(server, http)).await?;
        if current_instance != expected_instance {
            return Err(AppError::InstanceMismatch);
        }

        // Do not drop an initiated token exchange mid-flight; drain it and revoke if cancelled.
        check_cancelled(&cancel_rx)?;
        let token =
            match auth::exchange_external_browser_login(server, http, code, code_verifier).await {
                Ok(token) => {
                    if cancel_rx.as_ref().is_some_and(|rx| *rx.borrow()) {
                        let _ = auth::revoke(server, http, &token.access_token).await;
                        return Err(AppError::Validation("已取消浏览器登录。".into()));
                    }
                    token
                }
                Err(error) => {
                    check_cancelled(&cancel_rx)?;
                    return Err(error);
                }
            };

        let client = ApiClient::new(server.clone(), http.clone());
        let installed = async {
            let policy = race_cancel(
                &mut cancel_rx,
                security::fetch_policy(&client, &token.access_token),
            )
            .await?;
            if policy.instance_id != current_instance
                || uuid::Uuid::parse_str(&policy.owner_id).is_err()
            {
                return Err(AppError::InstanceMismatch);
            }
            check_cancelled(&cancel_rx)?;
            let owner_id = &policy.owner_id;
            let auth = Arc::new(AuthManager::new_bound(
                server.clone(),
                http.clone(),
                self.credentials.clone(),
                &current_instance,
                owner_id,
            ));
            let binding_origin = config::instance_origin(server, &current_instance);
            let directory = config::data_dir(&self.data_root, &binding_origin, owner_id);
            let configured = DesktopConfig {
                server: server.to_string(),
                user_id: owner_id.clone(),
                display_name: "LocalOwner".into(),
                instance_id: current_instance.clone(),
                private_http_origin,
                device_revoked: false,
            };

            let mut session_guard =
                race_cancel(&mut cancel_rx, async { Ok(self.session.lock().await) }).await?;
            let mut active_auth =
                race_cancel(&mut cancel_rx, async { Ok(self.auth.write().await) }).await?;

            // Purely synchronous critical section serialized with cancel_external_login().
            let commit_result: Result<()> = {
                let mut cancel_slot = self.external_login_cancel.lock().unwrap();
                if let Some(id) = attempt_id {
                    let still_active = !cancel_rx.as_ref().is_some_and(|rx| *rx.borrow())
                        && cancel_slot
                            .as_ref()
                            .is_some_and(|(slot_id, _)| *slot_id == id);
                    if !still_active {
                        return Err(AppError::Validation("已取消浏览器登录。".into()));
                    }
                }
                let clear_slot = |slot: &mut Option<(u64, tokio::sync::watch::Sender<bool>)>| {
                    if let Some(id) = attempt_id {
                        if slot.as_ref().is_some_and(|(slot_id, _)| *slot_id == id) {
                            slot.take();
                        }
                    }
                };
                let existing_data = directory.try_exists()?;
                let key_account = security::data_key_account(auth.account());
                let had_data_key = self.credentials.get(&key_account)?.is_some();
                let policy_path = directory.join(security::POLICY_SNAPSHOT_FILE);
                let old_policy_bytes = match std::fs::read(&policy_path) {
                    Ok(bytes) => Some(bytes),
                    Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
                    Err(e) => return Err(e.into()),
                };
                let db_path = directory.join("knowledge.db");
                let had_prior_db = db::has_existing_database_or_backup(&db_path)?;
                let blobs_dir = directory.join("blobs");
                let had_blobs = blobs_dir.try_exists()?;
                let old_token = auth.load()?;
                auth.store(&token)?;
                let install = self
                    .prepare_session(
                        auth.account(),
                        &configured.user_id,
                        &configured.display_name,
                        binding_origin,
                        self.credentials.as_ref(),
                        Some(&policy),
                    )
                    .and_then(|prepared| {
                        config::save(&self.config_root, &configured)?;
                        Ok(prepared)
                    });
                match install {
                    Ok(prepared) => {
                        self.activate_session(&mut session_guard, prepared);
                        *self.instance_id.write().unwrap() = current_instance;
                        *self.server.write().unwrap() = Some(server.clone());
                        *active_auth = Some(Arc::clone(&auth));
                        self.revoked.store(false, Ordering::SeqCst);
                        self.mismatch.store(false, Ordering::SeqCst);
                        self.online.store(true, Ordering::SeqCst);
                        self.sync_epoch.send_modify(|current| *current += 1);
                        clear_slot(&mut cancel_slot);
                        Ok(())
                    }
                    Err(error) => {
                        if let Some(previous) = old_token {
                            let _ = auth.store(&previous);
                        } else {
                            let _ = auth.clear();
                        }
                        let db_might_be_encrypted = db_path.try_exists().unwrap_or(true)
                            && std::fs::metadata(&db_path)
                                .map(|m| m.len() > 0)
                                .unwrap_or(true)
                            && !db::is_plaintext_sqlite(&db_path).unwrap_or(false);
                        let keep_new_key = had_prior_db && db_might_be_encrypted;
                        if !had_data_key && !keep_new_key {
                            let _ = self.credentials.delete(&key_account);
                        }
                        if !existing_data {
                            let _ = remove_dir_with_windows_retry(&directory);
                        } else {
                            if let Some(previous_policy) = old_policy_bytes {
                                let _ = config::atomic_write(&policy_path, &previous_policy);
                            } else {
                                let _ = std::fs::remove_file(&policy_path);
                            }
                            if !had_prior_db {
                                let _ = std::fs::remove_file(&db_path);
                                let _ = std::fs::remove_file(directory.join("knowledge.db-wal"));
                                let _ = std::fs::remove_file(directory.join("knowledge.db-shm"));
                            }
                            if !had_blobs {
                                let _ = remove_dir_with_windows_retry(&blobs_dir);
                            }
                        }
                        clear_slot(&mut cancel_slot);
                        Err(error)
                    }
                }
            };
            commit_result
        }
        .await;
        if installed.is_err() {
            let _ = auth::revoke(server, http, &token.access_token).await;
        }
        installed?;
        self.status().await
    }

    pub async fn confirm_pairing(
        &self,
        id: uuid::Uuid,
        private_http: bool,
        device_name: Option<String>,
    ) -> Result<SessionStatus> {
        let _transition = self.identity_transition.lock().await;
        auth::validate_device_name(device_name.as_deref())?;
        self.require_disconnected().await?;
        let request = {
            let mut queue = self.pending.0.lock().unwrap();
            let pending = &mut queue.request;
            let request = pending
                .as_ref()
                .filter(|request| request.id == id)
                .ok_or_else(|| AppError::Validation("配对链接已被替换，请确认当前链接。".into()))?;
            if request.private_http && !private_http {
                return Err(AppError::Validation(
                    "请确认允许此局域网 HTTP 连接。".into(),
                ));
            }
            pending.take().unwrap()
        };
        self.install_pairing(request, private_http, device_name.as_deref(), None)
            .await?;
        self.status().await
    }

    #[cfg(test)]
    pub async fn pair(
        &self,
        request: PairingRequest,
        private_http: bool,
        device_name: Option<&str>,
    ) -> Result<SessionStatus> {
        let _transition = self.identity_transition.lock().await;
        self.require_disconnected().await?;
        self.install_pairing(request, private_http, device_name, None)
            .await?;
        self.status().await
    }

    pub(crate) async fn require_disconnected(&self) -> Result<()> {
        let saved = config::load(&self.config_root)?;
        if !saved.user_id.is_empty() || self.session.lock().await.is_some() {
            return Err(AppError::Conflict(
                "请先断开当前设备授权，处理本地草稿后再配对。".into(),
            ));
        }
        Ok(())
    }

    async fn install_pairing(
        &self,
        request: PairingRequest,
        private_http: bool,
        device_name: Option<&str>,
        bootstrap: Option<(&str, u64)>,
    ) -> Result<bool> {
        let consent =
            (request.private_http && private_http).then(|| config::origin(&request.server));
        let server = config::consented_server(request.server.as_str(), consent.as_deref())?;
        let http = config::http_client(Some(&server))?;
        let instance = fetch_instance(&server, &http).await;
        let generation = bootstrap.map(|(_, generation)| generation);
        let superseded =
            || generation.is_some_and(|id| self.pending.bootstrap_generation() != Some(id));
        if superseded() {
            return Ok(false);
        }
        let instance = instance?;
        if bootstrap.is_some_and(|(expected, _)| expected != instance) {
            return Err(AppError::InstanceMismatch);
        }
        let token = auth::redeem(&server, &http, request.code, device_name).await;
        let token = match token {
            Err(_) if superseded() => return Ok(false),
            result => result?,
        };
        let client = ApiClient::new(server.clone(), http.clone());
        let prepared = async {
            if superseded() {
                return Ok(false);
            }
            let policy = security::fetch_policy(&client, &token.access_token).await;
            let mut session = self.session.lock().await;
            let mut active_auth = self.auth.write().await;
            // Serialize the entire synchronous commit with incoming explicit links.
            let pending = self.pending.0.lock().unwrap();
            if generation.is_some_and(|id| pending.bootstrap_generation() != Some(id)) {
                return Ok(false);
            }
            let policy = policy?;
            if policy.instance_id != instance || uuid::Uuid::parse_str(&policy.owner_id).is_err() {
                return Err(AppError::InstanceMismatch);
            }
            let owner_id = &policy.owner_id;
            let auth = Arc::new(AuthManager::new_bound(
                server.clone(),
                http.clone(),
                self.credentials.clone(),
                &instance,
                owner_id,
            ));
            let binding_origin = config::instance_origin(&server, &instance);
            let directory = config::data_dir(&self.data_root, &binding_origin, owner_id);
            let existing_data = directory.try_exists()?;
            let old_token = auth.load()?;
            auth.store(&token)?;
            let configured = DesktopConfig {
                server: server.to_string(),
                user_id: owner_id.clone(),
                display_name: "LocalOwner".into(),
                instance_id: instance.clone(),
                private_http_origin: consent,
                device_revoked: false,
            };
            let install = self
                .prepare_session(
                    auth.account(),
                    &configured.user_id,
                    &configured.display_name,
                    binding_origin,
                    self.credentials.as_ref(),
                    Some(&policy),
                )
                .and_then(|prepared| {
                    config::save(&self.config_root, &configured)?;
                    Ok(prepared)
                });
            let prepared = match install {
                Ok(prepared) => prepared,
                Err(error) => {
                    if let Some(previous) = old_token {
                        let _ = auth.store(&previous);
                    } else {
                        let _ = auth.clear();
                    }
                    if !existing_data {
                        let _ = remove_dir_with_windows_retry(&directory);
                        let _ = self
                            .credentials
                            .delete(&format!("{}|data-key", auth.account()));
                    }
                    return Err(error);
                }
            };
            self.activate_session(&mut session, prepared);
            *self.instance_id.write().unwrap() = instance;
            *self.server.write().unwrap() = Some(server.clone());
            *active_auth = Some(auth);
            self.revoked.store(false, Ordering::SeqCst);
            self.mismatch.store(false, Ordering::SeqCst);
            self.online.store(true, Ordering::SeqCst);
            self.sync_epoch.send_modify(|current| *current += 1);
            Ok(true)
        }
        .await;
        if !matches!(prepared, Ok(true)) {
            let revoked = auth::revoke(&server, &http, &token.access_token).await;
            if matches!(prepared, Ok(false)) {
                revoked?;
            }
        }
        prepared
    }

    pub async fn status(&self) -> Result<SessionStatus> {
        let guard = self.session.lock().await;
        let server = self.server().map(|url| url.to_string()).unwrap_or_default();
        let access_epoch = self.current_sync_epoch();
        match guard.as_ref() {
            Some(session) => {
                let verified: Option<String> = session
                    .connection
                    .query_row("SELECT MAX(last_verified_at) FROM workspaces", [], |row| {
                        row.get(0)
                    })
                    .unwrap_or(None);
                Ok(SessionStatus {
                    access_epoch,
                    instance_id: self.instance_id(),
                    signed_in: true,
                    user_id: Some(session.user_id.clone()),
                    display_name: Some(session.display_name.clone()),
                    server,
                    last_verified_at: verified,
                })
            }
            None => Ok(SessionStatus {
                access_epoch,
                instance_id: self.instance_id(),
                signed_in: false,
                user_id: None,
                display_name: None,
                server,
                last_verified_at: None,
            }),
        }
    }

    pub async fn auth(&self) -> Result<Arc<DeviceAuth>> {
        self.auth.read().await.clone().ok_or(AppError::AuthRequired)
    }

    #[cfg(test)]
    pub async fn access_token(&self) -> Result<String> {
        self.auth().await?.access_token().await
    }

    pub async fn desktop_access_status(&self) -> DesktopAccessStatus {
        if self.revoked.load(Ordering::SeqCst) {
            DesktopAccessStatus::DeviceRevoked
        } else if self.mismatch.load(Ordering::SeqCst) {
            DesktopAccessStatus::InstanceMismatch
        } else if self.auth.read().await.is_none() {
            DesktopAccessStatus::Unpaired
        } else if self.online.load(Ordering::SeqCst) {
            DesktopAccessStatus::Online
        } else if self.policy().lease_active(now_unix()) {
            DesktopAccessStatus::NetworkOffline
        } else {
            DesktopAccessStatus::LeaseExpired
        }
    }

    pub async fn mark_revoked(&self, epoch: u64) {
        let _transition = self.identity_transition.lock().await;
        if self.current_sync_epoch() != epoch {
            return;
        }
        let _session = self.session.lock().await;
        self.revoked.store(true, Ordering::SeqCst);
        self.online.store(false, Ordering::SeqCst);
        self.sync_epoch.send_modify(|current| *current += 1);
        if let Ok(mut saved) = config::load(&self.config_root) {
            if let Err(error) = crate::bootstrap::block(&self.config_root, &saved.instance_id) {
                tracing::warn!("could not persist local bootstrap block: {error}");
            }
            saved.device_revoked = true;
            if let Err(error) = config::save(&self.config_root, &saved) {
                tracing::warn!("could not persist desktop revocation: {error}");
            }
        }
    }

    pub fn mark_offline(&self, epoch: u64) {
        if self.current_sync_epoch() == epoch {
            self.online.store(false, Ordering::SeqCst);
        }
    }

    pub async fn verify_instance(&self, auth: &DeviceAuth, epoch: u64) -> Result<()> {
        if self.revoked.load(Ordering::SeqCst) {
            return Err(AppError::AuthRequired);
        }
        let expected = self.instance_id.read().unwrap().clone();
        let instance = fetch_instance(auth.server(), auth.http())
            .await
            .inspect_err(|_| self.mark_offline(epoch))?;
        self.require_access_epoch(epoch)?;
        if instance != expected {
            self.online.store(false, Ordering::SeqCst);
            self.mismatch.store(true, Ordering::SeqCst);
            return Err(AppError::InstanceMismatch);
        }
        self.mismatch.store(false, Ordering::SeqCst);
        Ok(())
    }

    pub async fn verify_online_access(&self) -> Result<u64> {
        let epoch = self.current_sync_epoch();
        let auth = self.auth().await?;
        self.verify_instance(&auth, epoch).await?;
        let client = self.authenticated_api_client(&auth, epoch);
        let result: Result<DesktopPolicy> = async {
            let token = auth.access_token().await?;
            match self.refresh_policy(&client, &token).await {
                Err(AppError::AuthRequired) => {
                    let token = auth.force_refresh(&token).await?;
                    self.refresh_policy(&client, &token).await
                }
                other => other,
            }
        }
        .await;
        if matches!(result, Err(AppError::AuthRequired)) {
            self.mark_revoked(epoch).await;
        } else if result.is_err() {
            self.mark_offline(epoch);
        }
        let refreshed = result?;
        self.require_access_epoch(epoch)?;
        if self.session.lock().await.is_none() {
            let saved = config::load(&self.config_root)?;
            if !saved.user_id.is_empty() {
                self.open_session_at(
                    auth.account(),
                    &saved,
                    self.storage_origin(auth.server()),
                    Some(&refreshed),
                )
                .await?;
            }
        }
        self.require_access_epoch(epoch)?;
        self.online.store(true, Ordering::SeqCst);
        Ok(epoch)
    }

    pub async fn authorized_session_lock(
        &self,
    ) -> Result<(tokio::sync::MutexGuard<'_, Option<Session>>, u64)> {
        let epoch = self.current_sync_epoch();
        let session = self.session.lock().await;
        self.require_access_epoch(epoch)?;
        if self.revoked.load(Ordering::SeqCst) {
            return Err(AppError::AuthRequired);
        }
        if self.mismatch.load(Ordering::SeqCst) {
            return Err(AppError::InstanceMismatch);
        }
        if session.is_some()
            && !self.online.load(Ordering::SeqCst)
            && !self.policy().lease_active(now_unix())
        {
            return Err(AppError::LeaseExpired);
        }
        Ok((session, epoch))
    }

    pub fn require_access_epoch(&self, epoch: u64) -> Result<()> {
        if epoch != self.current_sync_epoch() {
            return Err(AppError::DesktopAccessUnavailable);
        }
        Ok(())
    }

    pub fn instance_id(&self) -> String {
        self.instance_id.read().unwrap().clone()
    }

    pub(crate) fn session_unsynced_summary(&self, session: &Session) -> Result<UnsyncedSummary> {
        compute_unsynced_summary(
            &session.connection,
            self.summary_version.load(Ordering::SeqCst),
        )
    }

    pub async fn unsynced_summary(&self) -> Result<UnsyncedSummary> {
        let guard = self.session.lock().await;
        let version = self.summary_version.load(Ordering::SeqCst);
        match guard.as_ref() {
            Some(session) => self.session_unsynced_summary(session),
            None => Ok(UnsyncedSummary {
                summary_version: version,
                pending_ops: 0,
                conflicts: 0,
                editor_buffers: 0,
                has_unsynced: false,
                workspaces: Vec::new(),
            }),
        }
    }

    /// 退出登录：先停止同步并校验未同步摘要，再关闭 SQLite/Blob 句柄并删除缓存目录，
    /// 最后撤销设备授权与清除 Keyring 密钥（§10.1、Windows 句柄先闭后删规则）。
    pub async fn logout(&self) -> Result<()> {
        self.logout_confirmed(None).await
    }

    pub async fn logout_confirmed(&self, confirmed_version: Option<u64>) -> Result<()> {
        let _transition = self.identity_transition.lock().await;
        self.destroy_session_and_data(confirmed_version, false)
            .await?;
        let saved = config::load(&self.config_root)?;
        config::save(
            &self.config_root,
            &DesktopConfig {
                server: self.server().map(|url| url.to_string()).unwrap_or_default(),
                private_http_origin: saved.private_http_origin,
                ..DesktopConfig::default()
            },
        )?;
        Ok(())
    }

    async fn destroy_session_and_data(
        &self,
        confirmed_version: Option<u64>,
        require_auth_revocation_if_present: bool,
    ) -> Result<()> {
        // 1. 停止任何尚未开始的同步轮次，防止销毁期间继续读写库或重放队列。
        self.sync_epoch.send_modify(|current| *current += 1);
        let auth = self.auth.read().await.clone();
        let server_opt = self.server();

        // 2. 在持有 session 互斥锁期间完成单调 summary_version 原子校验，
        // 随后立刻释放 Session 以关闭 SQLite/WAL/SHM 的 OS 文件句柄（Windows）。
        let target_dir: Option<PathBuf> = {
            let mut guard = self.session.lock().await;
            let version = self.summary_version.load(Ordering::SeqCst);
            let mut user_id: Option<String> = None;
            if let Some(session) = guard.as_ref() {
                let summary = compute_unsynced_summary(&session.connection, version)?;
                if summary.has_unsynced {
                    match confirmed_version {
                        None => {
                            return Err(AppError::Conflict(format!(
                                "当前仍有 {} 条待同步修改与 {} 个未解决冲突，请先导出草稿或确认放弃（summary={}）。",
                                summary.pending_ops, summary.conflicts, summary.summary_version
                            )));
                        }
                        Some(expected) if expected != summary.summary_version => {
                            return Err(AppError::Conflict(format!(
                                "未同步修改摘要已更新，请重新确认后再继续（summary={}）。",
                                summary.summary_version
                            )));
                        }
                        Some(_) => {}
                    }
                }
                user_id = Some(session.user_id.clone());
            }
            if user_id.is_none() {
                if let Some(ref auth) = auth {
                    if let Some((_, uid)) = auth.account().rsplit_once('|') {
                        if !uid.is_empty() {
                            user_id = Some(uid.to_string());
                        }
                    }
                }
            }
            let dir = match (
                auth.as_ref().map(|a| a.server().clone()).or(server_opt),
                user_id,
            ) {
                (Some(srv), Some(uid)) => Some(config::data_dir(
                    &self.data_root,
                    &self.storage_origin(&srv),
                    &uid,
                )),
                _ => None,
            };
            if guard.is_none() {
                if let Some(directory) = dir.as_ref() {
                    // 上一次销毁已通过摘要校验并释放句柄、仅目录删除失败（Windows 文件锁）时，
                    // 允许重试删除；否则仍拒绝删除无法读取的本地数据库，避免丢失草稿。
                    let already_verified = self.pending_cleanup.lock().unwrap().as_deref()
                        == Some(directory.as_path());
                    if !already_verified
                        && directory.try_exists()?
                        && std::fs::read_dir(directory)?.next().is_some()
                    {
                        return Err(AppError::Storage("本地数据库暂不可读，已保留草稿和缓存。恢复访问后可再次退出或切换服务器。".into()));
                    }
                }
            }
            crate::bootstrap::block(&self.config_root, &self.instance_id())?;
            // 关闭数据库与 Blob 句柄后再清理目录。
            guard.take();
            dir
        };

        if require_auth_revocation_if_present {
            self.pending.0.lock().unwrap().request.take();
        }

        // 3. 在确认已无任何活动 SQLite 句柄后删除本地用户缓存目录，失败绝不静默忽略。
        if let Some(directory) = target_dir {
            *self.pending_cleanup.lock().unwrap() = Some(directory.clone());
            remove_dir_with_windows_retry(&directory)?;
            let mut pending = self.pending_cleanup.lock().unwrap();
            if pending.as_deref() == Some(directory.as_path()) {
                *pending = None;
            }
        }

        // 4. 目录清除成功后才撤销远端设备令牌并清空 Keyring（失败可重登/重试而不丢数据状态）。
        if let Some(auth) = auth {
            let account = auth.account().to_string();
            let expected = self.instance_id.read().unwrap().clone();
            if !self.revoked.load(Ordering::SeqCst)
                && fetch_instance(auth.server(), auth.http())
                    .await
                    .is_ok_and(|actual| actual == expected)
            {
                let _ = auth.logout().await;
            } else {
                let _ = auth.clear();
            }
            let _ = self.credentials.delete(&format!("{account}|data-key"));
        } else if require_auth_revocation_if_present {
            // 无 auth 对象无需远端撤销。
        }
        self.auth.write().await.take();
        self.revoked.store(false, Ordering::SeqCst);
        self.online.store(false, Ordering::SeqCst);
        self.mismatch.store(false, Ordering::SeqCst);
        self.instance_id.write().unwrap().clear();
        *self.policy.write().unwrap() = DesktopPolicy::fail_closed();
        *self.policy_binding.lock().unwrap() = None;
        Ok(())
    }

    pub async fn sync_run_lock(&self) -> tokio::sync::MutexGuard<'_, ()> {
        self.sync_run.lock().await
    }

    pub async fn session_lock(&self) -> tokio::sync::MutexGuard<'_, Option<Session>> {
        self.session.lock().await
    }

    fn storage_origin(&self, server: &Url) -> String {
        let instance = self.instance_id.read().unwrap();
        if instance.is_empty() {
            config::origin(server)
        } else {
            config::instance_origin(server, &instance)
        }
    }

    async fn open_session(
        &self,
        auth: &DeviceAuth,
        user_id: &str,
        display_name: &str,
    ) -> Result<()> {
        self.open_session_at(
            auth.account(),
            &DesktopConfig {
                user_id: user_id.to_owned(),
                display_name: display_name.to_owned(),
                ..Default::default()
            },
            self.storage_origin(auth.server()),
            None,
        )
        .await
    }

    async fn open_session_at(
        &self,
        account: &str,
        saved: &DesktopConfig,
        origin: String,
        policy: Option<&DesktopPolicy>,
    ) -> Result<()> {
        self.open_session_bound(
            account,
            &saved.user_id,
            &saved.display_name,
            origin,
            self.credentials.as_ref(),
            policy,
        )
        .await
    }

    #[cfg(test)]
    async fn open_session_with_credentials(
        &self,
        server: &Url,
        account: &str,
        user_id: &str,
        display_name: &str,
        credentials: &dyn CredentialStore,
    ) -> Result<()> {
        self.open_session_bound(
            account,
            user_id,
            display_name,
            self.storage_origin(server),
            credentials,
            None,
        )
        .await
    }

    async fn open_session_bound(
        &self,
        account: &str,
        user_id: &str,
        display_name: &str,
        origin: String,
        credentials: &dyn CredentialStore,
        policy: Option<&DesktopPolicy>,
    ) -> Result<()> {
        let mut session = self.session.lock().await;
        let prepared =
            self.prepare_session(account, user_id, display_name, origin, credentials, policy)?;
        self.activate_session(&mut session, prepared);
        Ok(())
    }

    fn prepare_session(
        &self,
        account: &str,
        user_id: &str,
        display_name: &str,
        origin: String,
        credentials: &dyn CredentialStore,
        policy: Option<&DesktopPolicy>,
    ) -> Result<(Session, PolicyBinding, DesktopPolicy)> {
        let directory = config::data_dir(&self.data_root, &origin, user_id);
        std::fs::create_dir_all(&directory)?;
        // Blob 与 SQLite 密钥均派生自系统凭据库里的 data-key，退出登录即销毁（§6.3、D-03）。
        let key = security::load_or_create_data_key(credentials, account, &directory)?;
        let policy = match policy {
            Some(verified) => {
                security::save_policy_snapshot(&directory, &key, &origin, user_id, verified)?;
                verified.clone()
            }
            None => security::load_policy_snapshot(&directory, &key, &origin, user_id)?
                .unwrap_or_else(DesktopPolicy::fail_closed),
        };
        let sqlite_key = security::derive_sqlite_key(&key);
        let connection = db::open_encrypted(&directory.join("knowledge.db"), &sqlite_key)?;
        let store = BlobStore::new(directory.join("blobs"), Some(key))?;
        let binding = PolicyBinding {
            directory,
            origin,
            user_id: user_id.to_string(),
            data_key: key,
        };
        let session = Session {
            user_id: user_id.to_string(),
            display_name: display_name.to_string(),
            connection,
            store,
        };
        Ok((session, binding, policy))
    }

    fn activate_session(
        &self,
        session: &mut Option<Session>,
        (prepared, binding, policy): (Session, PolicyBinding, DesktopPolicy),
    ) {
        if crate::outbox::reset_sending(&prepared.connection).unwrap_or(0) > 0 {
            self.bump_summary_version();
        }
        self.set_policy(policy);
        *self.policy_binding.lock().unwrap() = Some(binding);
        *session = Some(prepared);
        *self.pending_cleanup.lock().unwrap() = None;
    }

    async fn drop_session(&self) {
        self.session.lock().await.take();
        self.auth.write().await.take();
        self.pending.0.lock().unwrap().request.take();
        *self.policy.write().unwrap() = DesktopPolicy::fail_closed();
        *self.policy_binding.lock().unwrap() = None;
    }
}

fn remove_dir_with_windows_retry(directory: &Path) -> Result<()> {
    if !directory.exists() {
        return Ok(());
    }
    let mut last_error: Option<std::io::Error> = None;
    for attempt in 0..4 {
        match std::fs::remove_dir_all(directory) {
            Ok(()) => return Ok(()),
            Err(error) if attempt < 3 => {
                last_error = Some(error);
                std::thread::sleep(Duration::from_millis(40));
            }
            Err(error) => {
                last_error = Some(error);
                break;
            }
        }
    }
    if directory.exists() {
        if let Some(error) = last_error {
            return Err(AppError::Storage(format!(
                "无法删除本地离线缓存目录：{}",
                error
            )));
        }
    }
    Ok(())
}

pub fn compute_unsynced_summary(
    connection: &Connection,
    summary_version: u64,
) -> Result<UnsyncedSummary> {
    // SQLite drafts and non-server current revisions can survive without an Outbox row.
    let mut statement = connection.prepare(
        "WITH pending AS (
            SELECT workspace_id FROM outbox WHERE state <> 'done'
            UNION ALL
            SELECT n.workspace_id FROM drafts d LEFT JOIN nodes n ON n.id=d.node_id
            WHERE NOT EXISTS (SELECT 1 FROM outbox o WHERE o.node_id=d.node_id AND o.state<>'done')
            UNION ALL
            SELECT n.workspace_id FROM nodes n
            WHERE n.current_revision_id IS NOT NULL
              AND (n.current_revision_id IS NOT n.server_revision_id)
              AND NOT EXISTS (SELECT 1 FROM revisions r WHERE r.id=n.current_revision_id AND r.source='server')
              AND NOT EXISTS (SELECT 1 FROM outbox o WHERE o.node_id=n.id AND o.state<>'done')
              AND NOT EXISTS (SELECT 1 FROM drafts d WHERE d.node_id=n.id)
        ), affected AS (
            SELECT COALESCE(workspace_id, '') AS id FROM pending
            UNION SELECT workspace_id FROM conflicts WHERE resolved_at IS NULL
            UNION SELECT workspace_id FROM editor_buffers
        )
        SELECT a.id, COALESCE(w.name, a.id),
            (SELECT COUNT(*) FROM pending p WHERE COALESCE(p.workspace_id, '')=a.id),
            (SELECT COUNT(*) FROM conflicts c WHERE c.workspace_id=a.id AND c.resolved_at IS NULL),
            (SELECT COUNT(*) FROM editor_buffers b WHERE b.workspace_id=a.id)
        FROM affected a LEFT JOIN workspaces w ON w.id=a.id ORDER BY 2",
    )?;
    let workspaces = statement
        .query_map([], |row| {
            Ok(UnsyncedWorkspaceSummary {
                workspace_id: row.get(0)?,
                workspace_name: row.get(1)?,
                pending_ops: row.get::<_, i64>(2)? as usize,
                conflicts: row.get::<_, i64>(3)? as usize,
                editor_buffers: row.get::<_, i64>(4)? as usize,
            })
        })?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    Ok(UnsyncedSummary {
        summary_version,
        pending_ops: workspaces.iter().map(|w| w.pending_ops).sum(),
        conflicts: workspaces.iter().map(|w| w.conflicts).sum(),
        editor_buffers: workspaces.iter().map(|w| w.editor_buffers).sum(),
        has_unsynced: !workspaces.is_empty(),
        workspaces,
    })
}

fn now_unix() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}

pub(crate) async fn fetch_instance(server: &Url, http: &Client) -> Result<String> {
    #[derive(serde::Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Instance {
        instance_id: uuid::Uuid,
    }
    let response = http
        .get(server.join("v1/auth/config")?)
        .timeout(Duration::from_secs(3))
        .send()
        .await?;
    crate::api::reject_redirect(&response)?;
    if !response.status().is_success() {
        return Err(AppError::Api(format!(
            "无法验证服务器实例（HTTP {}）。",
            response.status()
        )));
    }
    let instance = response.json::<Instance>().await?.instance_id;
    if instance.is_nil() {
        return Err(AppError::InstanceMismatch);
    }
    Ok(instance.to_string())
}

pub(crate) async fn check_desktop_token(
    http: &Client,
    server: &Url,
    token: &str,
) -> Result<reqwest::StatusCode> {
    let response = http
        .get(server.join("v1/sync/desktop-policy")?)
        .bearer_auth(token)
        .timeout(Duration::from_secs(4))
        .send()
        .await?;
    crate::api::reject_redirect(&response)?;
    Ok(response.status())
}

/// 命令层只暴露内存中已登录会话的数据库；未登录时统一报 `AuthRequired`。
pub fn require_session(session: &mut Option<Session>) -> Result<&mut Session> {
    session.as_mut().ok_or(AppError::AuthRequired)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::MockServer;

    #[cfg(unix)]
    async fn exercise_bootstrap_launch(startup_link: bool, delay: Option<&'static str>) {
        use tokio::io::{AsyncReadExt, AsyncWriteExt};

        let temp = tempfile::tempdir().unwrap();
        let config_root = temp.path().join("config");
        let data_root = temp.path().join("data");
        let credentials: Arc<dyn CredentialStore> =
            Arc::new(crate::auth::MemoryCredentials::default());
        let queue = PairingQueue::default();
        let state = DesktopState::with_credentials(
            config_root.clone(),
            data_root.clone(),
            credentials.clone(),
        )
        .unwrap();
        let instance = uuid::Uuid::now_v7();
        let owner = uuid::Uuid::now_v7();
        let (started, in_flight) = tokio::sync::oneshot::channel();
        let (release, resume) = std::sync::mpsc::channel();
        let barrier = StdMutex::new(Some((started, resume)));
        let lookups = AtomicU64::new(0);
        let http = MockServer::spawn(move |request| {
            let line = request.lines().next().unwrap();
            let (step, body) = if line.starts_with("GET /v1/auth/config ") {
                let step = if lookups.fetch_add(1, Ordering::SeqCst) == 0 {
                    "first"
                } else {
                    "lookup"
                };
                (step, serde_json::json!({ "instanceId": instance }))
            } else if line.starts_with("POST /connect/token ") {
                (
                    "redeem",
                    serde_json::json!({
                        "access_token": "local-test-access", "refresh_token": "local-test-refresh", "expires_in": 3600
                    }),
                )
            } else if line.starts_with("GET /v1/sync/desktop-policy ") {
                (
                    "policy",
                    serde_json::json!({
                        "instanceId": instance, "ownerId": owner, "offlineLeaseDays": 1,
                        "cacheLimitBytes": 2048, "allowSiteOffline": false, "requireEncryption": true,
                        "manifestMaxNodes": 100, "manifestMaxBytes": 65536, "defaultOfflinePersonalWorkspace": false
                    }),
                )
            } else if line.starts_with("DELETE /v1/auth/devices/current ") {
                return (204, String::new(), vec![]);
            } else {
                return (404, "{}".to_string(), vec![]);
            };
            if delay == Some(step) {
                let (started, resume) = barrier.lock().unwrap().take().unwrap();
                started.send(()).unwrap();
                resume.recv_timeout(Duration::from_secs(5)).unwrap();
            }
            (200, body.to_string(), vec![])
        });
        let url = Url::parse(&http.origin).unwrap();
        let port = url.port().unwrap();
        let mut args = vec![format!("--server=http://127.0.0.1:{port}")];
        if startup_link {
            args.push(format!(
                "cairn://pair?s=https%3A%2F%2Fremote.example&k={}",
                "b".repeat(43),
            ));
        }
        let (request, server) = crate::pairing::launch_arguments(args);
        let startup_preview = request.map(|request| queue.set(request));
        assert!(!config::config_path(&config_root).exists());
        let state = state
            .initialize_launch(server.as_deref(), queue.clone())
            .await;
        assert_eq!(state.server().as_ref(), Some(&url));
        assert_eq!(config::load(&config_root).unwrap().server, url.as_str());

        let local = temp.path().join("server");
        std::fs::create_dir(&local).unwrap();
        std::fs::write(
            local.join("server.json"),
            serde_json::json!({ "instanceId": instance, "port": port }).to_string(),
        )
        .unwrap();
        let socket = tokio::net::UnixListener::bind(local.join("cairn-server.sock")).unwrap();
        let ipc = tokio::spawn(async move {
            let (mut connection, _) = socket.accept().await.unwrap();
            let mut request = vec![0; connection.read_u32().await.unwrap() as usize];
            connection.read_exact(&mut request).await.unwrap();
            assert_eq!(
                serde_json::from_slice::<serde_json::Value>(&request).unwrap()["value"],
                instance.to_string()
            );
            let ticket = serde_json::json!({
                "ok": true, "result": { "instanceId": instance, "port": port, "code": "a".repeat(43) }
            }).to_string();
            connection.write_u32(ticket.len() as u32).await.unwrap();
            connection.write_all(ticket.as_bytes()).await.unwrap();
        });
        let bootstrap = state.bootstrap_local(&local);
        let (paired, preview) = if delay.is_some() {
            let launch = async {
                tokio::time::timeout(Duration::from_secs(5), in_flight)
                    .await
                    .unwrap()
                    .unwrap();
                let preview = queue
                    .capture_launch([format!(
                        "cairn://pair?s=https%3A%2F%2Fremote.example&k={}",
                        "b".repeat(43),
                    )])
                    .unwrap();
                release.send(()).unwrap();
                preview
            };
            let (result, preview) = tokio::join!(bootstrap, launch);
            (result.unwrap(), Some(preview))
        } else {
            (bootstrap.await.unwrap(), startup_preview)
        };

        if startup_link && !paired {
            ipc.abort();
            assert!(ipc.await.unwrap_err().is_cancelled());
        } else {
            ipc.await.unwrap();
        }
        assert_eq!(
            http.count("GET /v1/auth/config "),
            if startup_link { 0 } else { 2 }
        );
        let auth = AuthManager::new_bound(
            url,
            Client::new(),
            state.credentials.clone(),
            &instance.to_string(),
            &owner.to_string(),
        );
        if let Some(preview) = preview {
            assert!(!paired);
            assert_eq!(state.pending_pairing().unwrap().id, preview.id);
            assert_eq!(preview.server, "https://remote.example/");
            state.require_disconnected().await.unwrap();
            assert!(!state.status().await.unwrap().signed_in);
            let saved = config::load(&config_root).unwrap();
            assert_eq!(saved.server, http.origin);
            assert!(saved.user_id.is_empty() && saved.instance_id.is_empty());
            assert!(!data_root.exists());
            assert!(auth.load().unwrap().is_none());
            let grants = usize::from(delay == Some("policy"));
            assert_eq!(http.count("POST /connect/token "), grants);
            assert_eq!(http.count("DELETE /v1/auth/devices/current "), grants);
        } else {
            assert!(paired);
            assert!(state.status().await.unwrap().signed_in);
            assert!(auth.load().unwrap().is_some());
            assert_eq!(http.count("POST /connect/token "), 1);
            assert_eq!(http.count("DELETE /v1/auth/devices/current "), 0);
            let preview = queue
                .capture_launch([format!(
                    "cairn://pair?s=https%3A%2F%2Fwarm.example&k={}",
                    "c".repeat(43),
                )])
                .unwrap();
            assert_eq!(state.pending_pairing().unwrap().id, preview.id);
            assert_eq!(state.instance_id(), instance.to_string());
            assert!(matches!(
                state.confirm_pairing(preview.id, false, None).await,
                Err(AppError::Conflict(_))
            ));
        }
    }

    #[cfg(unix)]
    #[tokio::test]
    async fn launch_during_final_instance_lookup_prevents_local_redemption() {
        exercise_bootstrap_launch(false, Some("lookup")).await;
    }

    #[cfg(unix)]
    #[tokio::test]
    async fn launch_during_policy_fetch_revokes_the_uncommitted_local_grant() {
        exercise_bootstrap_launch(false, Some("policy")).await;
    }

    #[cfg(unix)]
    #[tokio::test]
    async fn server_argument_alone_bootstraps_and_a_later_warm_link_keeps_the_session() {
        exercise_bootstrap_launch(false, None).await;
    }

    #[cfg(unix)]
    #[tokio::test]
    async fn cold_remote_link_with_server_argument_suppresses_a_ready_local_daemon() {
        exercise_bootstrap_launch(true, None).await;
    }

    #[tokio::test]
    async fn invalid_name_keeps_the_pairing_request_available_until_explicit_cancellation() {
        let temp = tempfile::tempdir().unwrap();
        let state =
            DesktopState::new(temp.path().join("config"), temp.path().join("data")).unwrap();
        let request = PairingRequest::manual(
            "https://personal.example/",
            zeroize::Zeroizing::new("a".repeat(43)),
        )
        .unwrap();
        let preview = state.set_pending_pairing(request);
        for name in ["a".repeat(81), format!("{}😀", "a".repeat(79))] {
            assert!(matches!(
                state.confirm_pairing(preview.id, false, Some(name)).await,
                Err(AppError::Validation(_))
            ));
            assert_eq!(state.pending_pairing().unwrap().id, preview.id);
        }
        state.cancel_pairing(uuid::Uuid::now_v7());
        assert_eq!(state.pending_pairing().unwrap().id, preview.id);
        state.cancel_pairing(preview.id);
        // Dropping the request also drops its Zeroizing<String> code.
        assert!(state.pending_pairing().is_none());
        assert!(matches!(
            state
                .confirm_pairing(preview.id, false, Some("a".repeat(80)))
                .await,
            Err(AppError::Validation(_))
        ));
    }

    #[tokio::test]
    async fn configuring_the_same_normalized_origin_preserves_bound_identity_and_consent() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("config");
        let state = DesktopState::new(root.clone(), temp.path().join("data")).unwrap();
        let saved = DesktopConfig {
            server: "http://192.168.1.10:18760/".into(),
            user_id: "owner".into(),
            display_name: "LocalOwner".into(),
            instance_id: "bound-instance".into(),
            private_http_origin: Some("http://192.168.1.10:18760".into()),
            device_revoked: true,
        };
        config::save(&root, &saved).unwrap();
        state.set_server("http://192.168.1.10:18760").await.unwrap();
        let loaded = config::load(&root).unwrap();
        assert_eq!(loaded.user_id, saved.user_id);
        assert_eq!(loaded.instance_id, saved.instance_id);
        assert_eq!(loaded.private_http_origin, saved.private_http_origin);
        assert!(loaded.device_revoked);
    }

    #[tokio::test]
    async fn server_switch_persists_and_validates() {
        let dir = tempfile::tempdir().unwrap();
        let state = DesktopState::new(dir.path().join("config"), dir.path().join("data")).unwrap();
        state.set_server("https://work.example.com").await.unwrap();
        assert_eq!(
            state.server().unwrap().as_str(),
            "https://work.example.com/"
        );
        let saved = config::load(&dir.path().join("config")).unwrap();
        assert_eq!(saved.server, "https://work.example.com/");
        assert!(state.set_server("http://work.example.com").await.is_err());
    }

    #[tokio::test]
    async fn server_argument_never_clears_saved_identity() {
        let dir = tempfile::tempdir().unwrap();
        let config_root = dir.path().join("config");
        let state = DesktopState::new(config_root.clone(), dir.path().join("data")).unwrap();
        // 首次启动：写入配置，供后续部署脚本复用。
        assert!(state
            .apply_server_argument("https://work.example.com")
            .await
            .unwrap());
        config::save(
            &config_root,
            &DesktopConfig {
                server: "https://work.example.com/".into(),
                user_id: "u1".into(),
                display_name: "测试".into(),
                ..Default::default()
            },
        )
        .unwrap();
        // 以不同地址启动：忽略参数，且不清空上次登录用户与缓存归属。
        assert!(!state
            .apply_server_argument("https://evil.example.com")
            .await
            .unwrap());
        let saved = config::load(&config_root).unwrap();
        assert_eq!(saved.server, "https://work.example.com/");
        assert_eq!(saved.user_id, "u1");
        assert_eq!(saved.display_name, "测试");
        // 相同地址幂等，只恢复内存中的服务器。
        assert!(state
            .apply_server_argument("https://work.example.com")
            .await
            .unwrap());
        assert_eq!(
            state.server().unwrap().as_str(),
            "https://work.example.com/"
        );
    }

    #[tokio::test]
    async fn logout_closes_sqlite_handles_before_deleting_user_dir_and_enforces_summary_version() {
        let dir = tempfile::tempdir().unwrap();
        let config_root = dir.path().join("config");
        let data_root = dir.path().join("data");
        let state = DesktopState::new(config_root, data_root.clone()).unwrap();
        state.set_server("https://work.example.com").await.unwrap();

        let origin = "https://work.example.com".to_string();
        let user_dir = config::data_dir(&data_root, &origin, "u1");
        std::fs::create_dir_all(&user_dir).unwrap();
        let connection = db::open(&user_dir.join("knowledge.db")).unwrap();
        connection
            .execute(
                "INSERT INTO workspaces (id, name, kind, role, sync_mode, last_verified_at)
                 VALUES ('ws-1','个人',0,3,'full','1')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
                 VALUES ('n1','ws-1','a.md','','[]','secret body')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO outbox (op_id,seq,workspace_id,op_type,node_id,state,created_at,updated_at)
                 VALUES ('o1',1,'ws-1','create_file','n1','pending','1','1')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO conflicts (id,workspace_id,node_id,kind,created_at)
                 VALUES ('c1','ws-1','n1','content','1')",
                [],
            )
            .unwrap();
        let store = BlobStore::new(user_dir.join("blobs"), None).unwrap();
        *state.session_lock().await = Some(Session {
            user_id: "u1".into(),
            display_name: "U1".into(),
            connection,
            store,
        });

        assert!(user_dir.exists());
        // 1. Unconfirmed logout must be rejected cleanly and preserve DB + data directory.
        assert!(matches!(
            state.logout_confirmed(None).await,
            Err(AppError::Conflict(_))
        ));
        assert!(user_dir.exists());

        // 2. Stale summary_version after another local write must be rejected atomically.
        let summary_v1 = state.unsynced_summary().await.unwrap();
        assert_eq!(summary_v1.pending_ops, 1);
        assert_eq!(summary_v1.conflicts, 1);
        assert!(summary_v1.has_unsynced);
        state.bump_summary_version();
        assert!(matches!(
            state
                .logout_confirmed(Some(summary_v1.summary_version))
                .await,
            Err(AppError::Conflict(_))
        ));
        assert!(user_dir.exists());

        // 3. Matching summary_version closes SQLite/WAL handles first and deletes user_dir on Windows.
        let summary_v2 = state.unsynced_summary().await.unwrap();
        state
            .logout_confirmed(Some(summary_v2.summary_version))
            .await
            .unwrap();
        assert!(!state.status().await.unwrap().signed_in);
        assert!(
            !user_dir.exists(),
            "关闭句柄后用户数据目录必须彻底删除: {}",
            user_dir.display()
        );
    }

    #[tokio::test]
    async fn logout_retries_directory_cleanup_after_previous_removal_failure() {
        let dir = tempfile::tempdir().unwrap();
        let config_root = dir.path().join("config");
        let data_root = dir.path().join("data");
        let state = DesktopState::new(config_root, data_root.clone()).unwrap();
        let server = MockServer::spawn(|_| (204, String::new(), vec![]));
        let server_url = Url::parse(&server.origin).unwrap();
        *state.server.write().unwrap() = Some(server_url.clone());
        let user_dir = config::data_dir(&data_root, &config::origin(&server_url), "u1");
        std::fs::create_dir_all(&user_dir).unwrap();
        std::fs::write(user_dir.join("leftover.bin"), b"locked").unwrap();
        *state.auth.write().await = Some(Arc::new(AuthManager::new(
            server_url,
            config::http_client(None).unwrap(),
            state.credentials.clone(),
            "u1",
        )));

        // 未通过摘要校验时仍必须保留无法读取的本地数据。
        assert!(matches!(
            state.logout_confirmed(None).await,
            Err(AppError::Storage(_))
        ));
        assert!(user_dir.exists());

        // 模拟上次已通过摘要校验、仅目录删除失败（Windows 文件锁）：再次退出必须允许重试。
        *state.pending_cleanup.lock().unwrap() = Some(user_dir.clone());
        state.logout_confirmed(None).await.unwrap();
        assert!(
            !user_dir.exists(),
            "已校验的失败清理必须可在下次退出时重试成功"
        );
    }

    #[tokio::test]
    async fn server_switch_with_unsynced_drafts_requires_confirmed_version_and_deletes_old_dir() {
        let dir = tempfile::tempdir().unwrap();
        let data_root = dir.path().join("data");
        let state = DesktopState::new(dir.path().join("config"), data_root.clone()).unwrap();
        state.set_server("https://one.example.com").await.unwrap();

        let old_dir = config::data_dir(&data_root, "https://one.example.com", "u1");
        std::fs::create_dir_all(&old_dir).unwrap();
        let connection = db::open(&old_dir.join("knowledge.db")).unwrap();
        connection
            .execute(
                "INSERT INTO workspaces (id, name, kind, role, sync_mode, last_verified_at)
                 VALUES ('ws-1','个人',0,3,'full','1')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO outbox (op_id,seq,workspace_id,op_type,node_id,state,created_at,updated_at)
                 VALUES ('o1',1,'ws-1','create_file','n1','pending','1','1')",
                [],
            )
            .unwrap();
        *state.session_lock().await = Some(Session {
            user_id: "u1".into(),
            display_name: "U1".into(),
            connection,
            store: BlobStore::new(old_dir.join("blobs"), None).unwrap(),
        });

        assert!(matches!(
            state
                .set_server_confirmed("https://two.example.com", None)
                .await,
            Err(AppError::Conflict(_))
        ));
        assert_eq!(state.server().unwrap().as_str(), "https://one.example.com/");
        assert!(old_dir.exists());

        let summary = state.unsynced_summary().await.unwrap();
        state
            .set_server_confirmed("https://two.example.com", Some(summary.summary_version))
            .await
            .unwrap();
        assert_eq!(state.server().unwrap().as_str(), "https://two.example.com/");
        assert!(!old_dir.exists());
    }

    #[tokio::test]
    async fn persisted_policy_survives_restart_and_500_retains_snapshot() {
        let dir = tempfile::tempdir().unwrap();
        let config_root = dir.path().join("config");
        let data_root = dir.path().join("data");
        let credentials = crate::auth::MemoryCredentials::default();

        let status_code = std::sync::Arc::new(std::sync::atomic::AtomicU16::new(200));
        let status_flag = status_code.clone();
        let server = MockServer::spawn(move |request| {
            if request.contains("/v1/sync/desktop-policy") {
                let code = status_flag.load(std::sync::atomic::Ordering::SeqCst);
                if code == 200 {
                    return (
                        200,
                        r#"{"offlineLeaseDays":1,"cacheLimitBytes":2048,"allowSiteOffline":false,"requireEncryption":false,"manifestMaxNodes":100,"manifestMaxBytes":65536,"defaultOfflinePersonalWorkspace":false}"#.into(),
                        vec![],
                    );
                }
                return (code, "{}".into(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let server_url = Url::parse(&server.origin).unwrap();
        let origin = config::origin(&server_url);
        let account = format!("{origin}|u1");

        // 1. Fresh DesktopState starts fail-closed until verified policy loads.
        let state1 = DesktopState::new(config_root.clone(), data_root.clone()).unwrap();
        assert_eq!(state1.policy().offline_lease_days, 0);
        state1
            .open_session_with_credentials(&server_url, &account, "u1", "测试", &credentials)
            .await
            .unwrap();
        let db_path = config::data_dir(&data_root, &origin, "u1").join("knowledge.db");
        assert!(db::is_encrypted_sqlite(&db_path).unwrap());
        let api_client = ApiClient::new(
            server_url.clone(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        let refreshed = state1.refresh_policy(&api_client, "token").await.unwrap();
        assert_eq!(refreshed.offline_lease_days, 1);
        assert!(db::is_encrypted_sqlite(&db_path).unwrap());

        // Drop state1 to simulate process shutdown, then boot fresh DesktopState offline.
        drop(state1);
        let state2 = DesktopState::new(config_root, data_root).unwrap();
        assert_eq!(state2.policy().offline_lease_days, 0);
        state2
            .open_session_with_credentials(&server_url, &account, "u1", "测试", &credentials)
            .await
            .unwrap();
        assert_eq!(
            state2.policy().offline_lease_days,
            1,
            "重启后应恢复已持久化的 1 天租约"
        );
        assert!(db::is_encrypted_sqlite(&db_path).unwrap());

        // 3. Server 500 on policy fetch must retain the persisted 1-day policy, NEVER reset to 7.
        status_code.store(500, std::sync::atomic::Ordering::SeqCst);
        assert!(state2.refresh_policy(&api_client, "token").await.is_err());
        assert_eq!(state2.policy().offline_lease_days, 1);
    }

    #[tokio::test]
    async fn legacy_install_without_policy_snapshot_is_fail_closed_for_reads_but_allows_draft_export(
    ) {
        let dir = tempfile::tempdir().unwrap();
        let config_root = dir.path().join("config");
        let data_root = dir.path().join("data");
        let credentials = crate::auth::MemoryCredentials::default();
        let server_url = Url::parse("https://work.example.com").unwrap();
        let origin = config::origin(&server_url);
        let account = format!("{origin}|u1");
        let user_dir = config::data_dir(&data_root, &origin, "u1");
        std::fs::create_dir_all(&user_dir).unwrap();

        let data_key =
            security::load_or_create_data_key(&credentials, &account, &user_dir).unwrap();
        let store = BlobStore::new(user_dir.join("blobs"), Some(data_key)).unwrap();
        let synced_meta = store.put(b"# synced secret body", true).unwrap();
        let draft_meta = store.put(b"unsynced local draft body", true).unwrap();
        {
            let connection = db::open(&user_dir.join("knowledge.db")).unwrap();
            let now = crate::sync::now_seconds_public();
            connection
                .execute(
                    "INSERT INTO workspaces (id, name, kind, role, sync_mode, local_state, last_verified_at)
                     VALUES ('ws-1', '个人', 0, 3, 'full', 'synced', ?1)",
                    rusqlite::params![now],
                )
                .unwrap();
            connection
                .execute(
                    "INSERT INTO nodes (id, server_id, workspace_id, parent_id, name, normalized_name, kind, current_revision_id)
                     VALUES ('root', 'root', 'ws-1', NULL, '', '', 0, NULL),
                            ('doc', 'doc', 'ws-1', 'root', 'secret.md', 'SECRET.MD', 1, 'rev-1'),
                            ('img', 'img', 'ws-1', 'root', 'a.png', 'A.PNG', 3, 'rev-img')",
                    [],
                )
                .unwrap();
            let img_meta = store.put(b"\x89PNG fake", false).unwrap();
            connection
                .execute(
                    "INSERT INTO revisions (id, node_id, workspace_id, sha256, length, content_type, created_at)
                     VALUES ('rev-1', 'doc', 'ws-1', ?1, 20, 'text/markdown', '1'),
                            ('rev-img', 'img', 'ws-1', ?2, 9, 'image/png', '1')",
                    rusqlite::params![synced_meta.sha256, img_meta.sha256],
                )
                .unwrap();
            connection
                .execute(
                    "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
                     VALUES ('doc', 'ws-1', 'secret.md', '', '[]', 'synced secret body')",
                    [],
                )
                .unwrap();
            connection
                .execute(
                    "INSERT INTO outbox (op_id, seq, workspace_id, op_type, node_id, base_revision_id, payload_sha256, payload_json, state, created_at, updated_at)
                     VALUES ('op-1', 1, 'ws-1', 'update_file', 'doc', 'rev-1', ?1, '{\"contentType\":\"text/markdown\"}', 'pending', '1', '1')",
                    rusqlite::params![draft_meta.sha256],
                )
                .unwrap();
        }
        // Intentionally NO policy.bin on disk (simulates legacy desktop upgrade).
        let state = DesktopState::new(config_root, data_root).unwrap();
        state
            .open_session_with_credentials(&server_url, &account, "u1", "测试", &credentials)
            .await
            .unwrap();
        assert_eq!(
            state.policy().offline_lease_days,
            0,
            "历史无策略快照库必须默认 fail-closed"
        );
        assert!(db::is_encrypted_sqlite(&user_dir.join("knowledge.db")).unwrap());

        let lease_days = state.policy().offline_lease_days;
        {
            let guard = state.session_lock().await;
            let session = guard.as_ref().unwrap();
            let user = crate::cache::CacheUser {
                id: &session.user_id,
                display_name: &session.display_name,
            };
            assert!(
                crate::cache::read(
                    &session.connection,
                    &session.store,
                    "/v1/workspaces/ws-1/files/secret.md",
                    &user,
                    lease_days
                )
                .unwrap()
                .is_none(),
                "Fail-Closed 态必须阻断离线读取缓存正文"
            );
            assert!(
                crate::search::search(&session.connection, "secret", 10, lease_days)
                    .unwrap()
                    .is_empty(),
                "Fail-Closed 态必须阻断本地搜索"
            );
            // 草稿导出必须在 Fail-Closed 态下依然可用！
            let drafts = crate::commands::gather_drafts(session, "ws-1").unwrap();
            assert_eq!(drafts.len(), 1);
            assert_eq!(drafts[0].bytes, b"unsynced local draft body");
        }
        let asset_resp = crate::protocol::serve(&state, "cairn-asset://ws/ws-1/node/img").await;
        assert_eq!(
            asset_resp.status, 403,
            "Fail-Closed 态必须拒绝离线协议资源读取"
        );
    }

    #[tokio::test]
    async fn startup_keyring_failure_does_not_appear_unpaired_or_bypass_binding() {
        struct FailingCredentials;
        impl CredentialStore for FailingCredentials {
            fn get(&self, _account: &str) -> Result<Option<String>> {
                Err(AppError::Api("keyring locked".into()))
            }
            fn set(&self, _account: &str, _value: &str) -> Result<()> {
                Err(AppError::Api("keyring locked".into()))
            }
            fn delete(&self, _account: &str) -> Result<()> {
                Err(AppError::Api("keyring locked".into()))
            }
        }

        let dir = tempfile::tempdir().unwrap();
        let config_root = dir.path().join("config");
        let data_root = dir.path().join("data");
        let server_url = Url::parse("https://one.example.com/").unwrap();
        config::save(
            &config_root,
            &DesktopConfig {
                server: server_url.to_string(),
                instance_id: "inst-1".into(),
                user_id: "u1".into(),
                display_name: "Owner".into(),
                ..DesktopConfig::default()
            },
        )
        .unwrap();
        let user_dir = config::data_dir(
            &data_root,
            &config::instance_origin(&server_url, "inst-1"),
            "u1",
        );
        std::fs::create_dir_all(&user_dir).unwrap();
        std::fs::write(user_dir.join("knowledge.db"), b"placeholder").unwrap();

        let state = DesktopState::with_credentials(
            config_root.clone(),
            data_root,
            Arc::new(FailingCredentials),
        )
        .unwrap();
        assert!(state.initialize().await.is_err());
        assert_eq!(
            state.desktop_access_status().await,
            DesktopAccessStatus::LeaseExpired,
            "keyring 故障绝不能伪装成 Unpaired"
        );
        assert!(matches!(
            state
                .set_server_confirmed("https://other.example.com/", None)
                .await,
            Err(AppError::Storage(_))
        ));
        assert_eq!(
            config::load(&config_root).unwrap().server,
            "https://one.example.com/"
        );
    }

    #[tokio::test]
    async fn verify_online_access_reopens_session_and_preserves_refreshed_policy() {
        const INSTANCE_ID: &str = "01234567-89ab-cdef-0123-456789abcdef";
        const OWNER_ID: &str = "11111111-2222-3333-4444-555555555555";
        let dir = tempfile::tempdir().unwrap();
        let config_root = dir.path().join("config");
        let data_root = dir.path().join("data");
        let credentials: Arc<dyn CredentialStore> =
            Arc::new(crate::auth::MemoryCredentials::default());
        let server = MockServer::spawn(|request| {
            let line = request.lines().next().unwrap_or_default();
            if line.starts_with("GET /v1/auth/config ") {
                (200, format!(r#"{{"instanceId":"{INSTANCE_ID}"}}"#), vec![])
            } else if line.starts_with("GET /v1/sync/desktop-policy ") {
                (
                    200,
                    format!(
                        r#"{{"instanceId":"{INSTANCE_ID}","ownerId":"{OWNER_ID}","offlineLeaseDays":5,"cacheLimitBytes":2048,"allowSiteOffline":false,"requireEncryption":true,"manifestMaxNodes":100,"manifestMaxBytes":65536,"defaultOfflinePersonalWorkspace":false}}"#
                    ),
                    vec![],
                )
            } else {
                (404, "{}".into(), vec![])
            }
        });
        let server_url = Url::parse(&server.origin).unwrap();
        config::save(
            &config_root,
            &DesktopConfig {
                server: server_url.to_string(),
                instance_id: INSTANCE_ID.into(),
                user_id: OWNER_ID.into(),
                display_name: "Owner".into(),
                ..DesktopConfig::default()
            },
        )
        .unwrap();
        let http = config::http_client(Some(&server_url)).unwrap();
        let auth = Arc::new(AuthManager::new_bound(
            server_url.clone(),
            http,
            credentials.clone(),
            INSTANCE_ID,
            OWNER_ID,
        ));
        auth.store(&crate::auth::StoredToken {
            access_token: "access-ok".into(),
            refresh_token: "refresh-ok".into(),
            expires_at: now_unix() + 3600,
        })
        .unwrap();

        let state = DesktopState::with_credentials(
            config_root.clone(),
            data_root.clone(),
            credentials.clone(),
        )
        .unwrap();
        *state.server.write().unwrap() = Some(server_url);
        *state.instance_id.write().unwrap() = INSTANCE_ID.into();
        *state.auth.write().await = Some(auth);
        assert!(state.session.lock().await.is_none());

        state.verify_online_access().await.unwrap();
        assert!(state.session.lock().await.is_some());
        assert_eq!(state.policy().offline_lease_days, 5);
        assert_eq!(
            state.desktop_access_status().await,
            DesktopAccessStatus::Online
        );
        drop(state);

        // Fresh restart must load the persisted 5-day policy snapshot written by verify_online_access.
        let restarted =
            DesktopState::with_credentials(config_root, data_root, credentials).unwrap();
        restarted.initialize().await.unwrap();
        assert_eq!(restarted.policy().offline_lease_days, 5);
    }
}
