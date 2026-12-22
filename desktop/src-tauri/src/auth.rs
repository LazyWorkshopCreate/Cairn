use crate::{
    api::validate_api_path,
    config,
    error::{AppError, Result},
};
use reqwest::{header::HeaderMap, Client, StatusCode};
use serde::{Deserialize, Serialize};
use std::{
    collections::HashMap,
    sync::Mutex,
    time::{Duration, SystemTime, UNIX_EPOCH},
};
use tokio::sync::Mutex as AsyncMutex;
use url::Url;

/// 与 CLI 的 `cairn-cli` 区分：设备管理与审计可分辨两种客户端（§5.2）。
pub const DESKTOP_CLIENT_ID: &str = "cairn-desktop";
/// 独立凭据条目，避免与 CLI 互相覆盖令牌或触发 refresh 重放撤销（§5.1、§13.2 场景 12）。
const KEYRING_SERVICE: &str = "cairn-desktop";

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct StoredToken {
    pub access_token: String,
    pub refresh_token: String,
    pub expires_at: u64,
}

#[derive(Debug, Deserialize)]
struct TokenReply {
    access_token: String,
    refresh_token: String,
    expires_in: u64,
}

pub trait CredentialStore: Send + Sync {
    fn get(&self, account: &str) -> Result<Option<String>>;
    fn set(&self, account: &str, value: &str) -> Result<()>;
    fn delete(&self, account: &str) -> Result<()>;
}

pub struct SystemKeyring;

impl CredentialStore for std::sync::Arc<dyn CredentialStore> {
    fn get(&self, account: &str) -> Result<Option<String>> {
        (**self).get(account)
    }
    fn set(&self, account: &str, value: &str) -> Result<()> {
        (**self).set(account, value)
    }
    fn delete(&self, account: &str) -> Result<()> {
        (**self).delete(account)
    }
}

impl CredentialStore for SystemKeyring {
    fn get(&self, account: &str) -> Result<Option<String>> {
        let entry = keyring::Entry::new(KEYRING_SERVICE, account)
            .map_err(|error| AppError::Api(error.to_string()))?;
        match entry.get_password() {
            Ok(value) => Ok(Some(value)),
            Err(keyring::Error::NoEntry) => Ok(None),
            Err(error) => Err(AppError::Api(error.to_string())),
        }
    }

    fn set(&self, account: &str, value: &str) -> Result<()> {
        let entry = keyring::Entry::new(KEYRING_SERVICE, account)
            .map_err(|error| AppError::Api(error.to_string()))?;
        entry
            .set_password(value)
            .map_err(|error| AppError::Api(error.to_string()))
    }

    fn delete(&self, account: &str) -> Result<()> {
        let entry = keyring::Entry::new(KEYRING_SERVICE, account)
            .map_err(|error| AppError::Api(error.to_string()))?;
        match entry.delete_credential() {
            Ok(()) => Ok(()),
            Err(keyring::Error::NoEntry) => Ok(()),
            Err(error) => Err(AppError::Api(error.to_string())),
        }
    }
}

/// 内存凭据库，用于测试与无系统凭据库平台的降级。令牌绝不写入 SQLite 或日志。
#[derive(Default)]
pub struct MemoryCredentials {
    values: Mutex<HashMap<String, String>>,
}

impl CredentialStore for MemoryCredentials {
    fn get(&self, account: &str) -> Result<Option<String>> {
        Ok(self.values.lock().unwrap().get(account).cloned())
    }
    fn set(&self, account: &str, value: &str) -> Result<()> {
        self.values
            .lock()
            .unwrap()
            .insert(account.to_string(), value.to_string());
        Ok(())
    }
    fn delete(&self, account: &str) -> Result<()> {
        self.values.lock().unwrap().remove(account);
        Ok(())
    }
}

pub struct AuthManager<C: CredentialStore> {
    server: Url,
    http: Client,
    credentials: C,
    account: String,
    /// 单飞刷新：OpenIddict 轮换 refresh token，并发刷新同一 token 会被判为重放
    /// 并吊销整条授权链（§5.1）。
    refresh_lock: AsyncMutex<()>,
}

impl<C: CredentialStore> AuthManager<C> {
    pub fn new(server: Url, http: Client, credentials: C, user_id: &str) -> Self {
        Self::new_bound(server, http, credentials, "", user_id)
    }

    pub fn new_bound(
        server: Url,
        http: Client,
        credentials: C,
        instance: &str,
        user_id: &str,
    ) -> Self {
        let account = account_for(&server, instance, user_id);
        Self {
            server,
            http,
            credentials,
            account,
            refresh_lock: AsyncMutex::new(()),
        }
    }

    pub fn account(&self) -> &str {
        &self.account
    }

    pub fn server(&self) -> &Url {
        &self.server
    }

    pub fn http(&self) -> &Client {
        &self.http
    }

    pub fn store(&self, token: &StoredToken) -> Result<()> {
        let raw = serde_json::to_string(token)?;
        self.credentials.set(&self.account, &raw)
    }

    pub fn load(&self) -> Result<Option<StoredToken>> {
        match self.credentials.get(&self.account)? {
            Some(raw) => Ok(Some(serde_json::from_str(&raw)?)),
            None => Ok(None),
        }
    }

    /// 请求前提前 60 秒刷新；并发请求共享一次刷新结果。刷新失效时返回
    /// `AuthRequired`，由上层发 `auth:required` 并保留 outbox 草稿（§5.1）。
    pub async fn access_token(&self) -> Result<String> {
        if let Some(token) = self.load()? {
            if now().saturating_add(60) < token.expires_at {
                return Ok(token.access_token);
            }
        } else {
            return Err(AppError::AuthRequired);
        }
        let _guard = self.refresh_lock.lock().await;
        // 等待锁期间可能已有其它请求完成刷新，必须重读一次。
        let saved = self.load()?.ok_or(AppError::AuthRequired)?;
        if now().saturating_add(60) < saved.expires_at {
            return Ok(saved.access_token);
        }
        self.refresh_and_store(&saved.refresh_token).await
    }

    /// 服务端返回 401 时强制刷新令牌；多路并发共享一次刷新，避免旧 refresh_token 撞车（§5.1）。
    pub async fn force_refresh(&self, rejected_token: &str) -> Result<String> {
        let _guard = self.refresh_lock.lock().await;
        let saved = self.load()?.ok_or(AppError::AuthRequired)?;
        if !rejected_token.is_empty() && saved.access_token != rejected_token {
            return Ok(saved.access_token);
        }
        self.refresh_and_store(&saved.refresh_token).await
    }

    async fn refresh_and_store(&self, refresh_token: &str) -> Result<String> {
        match self.request_refresh(refresh_token).await {
            Ok(reply) => {
                let token = token_from_reply(reply);
                self.store(&token)?;
                Ok(token.access_token)
            }
            Err(AppError::AuthRequired) => {
                let _ = self.clear();
                Err(AppError::AuthRequired)
            }
            Err(other) => Err(other),
        }
    }

    async fn request_refresh(&self, refresh_token: &str) -> Result<TokenReply> {
        for attempt in 0..2 {
            let response = self
                .http
                .post(self.server.join("connect/token")?)
                .form(&[
                    ("client_id", DESKTOP_CLIENT_ID),
                    ("grant_type", "refresh_token"),
                    ("refresh_token", refresh_token),
                ])
                .timeout(Duration::from_secs(12))
                .send()
                .await?;
            crate::api::reject_redirect(&response)?;
            let status = response.status();
            if status == StatusCode::TOO_MANY_REQUESTS && attempt == 0 {
                let delay = retry_after_seconds(response.headers(), 1);
                tokio::time::sleep(Duration::from_secs(delay.min(30))).await;
                continue;
            }
            if status.is_success() {
                return Ok(response.json::<TokenReply>().await?);
            }
            if matches!(
                status,
                StatusCode::BAD_REQUEST | StatusCode::UNAUTHORIZED | StatusCode::FORBIDDEN
            ) {
                return Err(AppError::AuthRequired);
            }
            return Err(AppError::Api(format!(
                "刷新登录态暂时失败（HTTP {}）。",
                status.as_u16()
            )));
        }
        Err(AppError::Api("刷新令牌被限流。".into()))
    }

    /// 桌面端退出登录：撤销当前设备授权 + 删除凭据；绝不调用 Cookie 版
    /// `/v1/auth/logout`（设备令牌无 session_id，会返回 500，§5.4）。
    /// 撤销请求失败（离线、限流、服务端错误）不影响本地凭据删除，否则会留下
    /// 仍然有效的 refresh token（§10.1）。
    pub async fn logout(&self) -> Result<()> {
        if let Ok(token) = self.access_token().await {
            if let Err(error) = revoke(&self.server, &self.http, &token).await {
                tracing::warn!("device revocation failed: {error}");
            }
        }
        self.credentials.delete(&self.account)
    }

    pub fn clear(&self) -> Result<()> {
        self.credentials.delete(&self.account)
    }
}

pub fn account_for(server: &Url, instance: &str, user_id: &str) -> String {
    format!("{}|{user_id}", config::instance_origin(server, instance))
}

pub fn validate_device_name(device_name: Option<&str>) -> Result<&str> {
    let name = device_name
        .map(str::trim)
        .filter(|name| !name.is_empty())
        .unwrap_or("Cairn Desktop");
    if name.encode_utf16().count() > 80 || name.chars().any(char::is_control) {
        return Err(AppError::Validation(
            "设备名称最多 80 个 UTF-16 代码单元且不能包含控制字符。".into(),
        ));
    }
    Ok(name)
}

/// The request body owns its zeroizing allocation until the HTTP stack releases it.
pub async fn redeem(
    server: &Url,
    http: &Client,
    mut code: zeroize::Zeroizing<String>,
    device_name: Option<&str>,
) -> Result<StoredToken> {
    use zeroize::{Zeroize, Zeroizing};
    let name = validate_device_name(device_name)?;
    struct PairingForm(Zeroizing<Vec<u8>>);
    impl AsRef<[u8]> for PairingForm {
        fn as_ref(&self) -> &[u8] {
            &self.0
        }
    }
    let mut form = Zeroizing::new(b"grant_type=urn%3Acairn%3Aparams%3Aoauth%3Agrant-type%3Apairing_code&client_id=cairn-desktop&scope=cairn.read+cairn.write+offline_access&pairing_code=".to_vec());
    form.extend_from_slice(code.as_bytes());
    code.zeroize();
    let label = url::form_urlencoded::Serializer::new(String::new())
        .append_pair("device_name", name)
        .finish();
    form.push(b'&');
    form.extend_from_slice(label.as_bytes());
    let response = http
        .post(server.join("connect/token")?)
        .header(
            reqwest::header::CONTENT_TYPE,
            "application/x-www-form-urlencoded",
        )
        .body(bytes::Bytes::from_owner(PairingForm(form)))
        .send()
        .await?;
    crate::api::reject_redirect(&response)?;
    if !response.status().is_success() {
        return Err(AppError::Api(format!(
            "配对码兑换失败（HTTP {}）。请生成新的配对码。",
            response.status()
        )));
    }
    Ok(token_from_reply(response.json().await?))
}

pub async fn exchange_external_browser_login(
    server: &Url,
    http: &Client,
    mut code: zeroize::Zeroizing<String>,
    mut code_verifier: zeroize::Zeroizing<String>,
) -> Result<StoredToken> {
    use zeroize::{Zeroize, Zeroizing};
    struct ExternalLoginForm(Zeroizing<Vec<u8>>);
    impl AsRef<[u8]> for ExternalLoginForm {
        fn as_ref(&self) -> &[u8] {
            &self.0
        }
    }
    let encoded = url::form_urlencoded::Serializer::new(String::new())
        .append_pair(
            "grant_type",
            "urn:cairn:params:oauth:grant-type:external_browser_login",
        )
        .append_pair("client_id", DESKTOP_CLIENT_ID)
        .append_pair("code", &code)
        .append_pair("code_verifier", &code_verifier)
        .append_pair("scope", "cairn.read cairn.write offline_access")
        .finish();
    code.zeroize();
    code_verifier.zeroize();
    let form = Zeroizing::new(encoded.into_bytes());
    let response = http
        .post(server.join("connect/token")?)
        .header(
            reqwest::header::CONTENT_TYPE,
            "application/x-www-form-urlencoded",
        )
        .body(bytes::Bytes::from_owner(ExternalLoginForm(form)))
        .send()
        .await?;
    crate::api::reject_redirect(&response)?;
    if !response.status().is_success() {
        return Err(AppError::Api(format!(
            "浏览器授权兑换失败（HTTP {}）。请重新发起登录。",
            response.status()
        )));
    }
    Ok(token_from_reply(response.json().await?))
}

pub async fn revoke(server: &Url, http: &Client, access_token: &str) -> Result<()> {
    let response = http
        .delete(validate_api_path(server, "/v1/auth/devices/current")?)
        .bearer_auth(access_token)
        .send()
        .await?;
    crate::api::reject_redirect(&response)?;
    if !matches!(
        response.status(),
        StatusCode::NO_CONTENT | StatusCode::UNAUTHORIZED
    ) {
        return Err(AppError::Api(format!(
            "撤销设备失败（HTTP {}）。",
            response.status()
        )));
    }
    Ok(())
}

fn token_from_reply(reply: TokenReply) -> StoredToken {
    StoredToken {
        access_token: reply.access_token,
        refresh_token: reply.refresh_token,
        expires_at: now().saturating_add(reply.expires_in),
    }
}

fn now() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}

fn retry_after_seconds(headers: &HeaderMap, fallback: u64) -> u64 {
    headers
        .get("retry-after")
        .and_then(|value| value.to_str().ok())
        .and_then(|value| value.trim().parse::<u64>().ok())
        .unwrap_or(fallback)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::test_support::MockServer;
    use std::sync::{
        atomic::{AtomicUsize, Ordering},
        Arc,
    };

    fn client() -> Client {
        Client::builder().no_proxy().build().unwrap()
    }

    fn token_reply(access: &str, refresh: &str) -> String {
        format!(r#"{{"access_token":"{access}","refresh_token":"{refresh}","expires_in":3600}}"#)
    }

    #[tokio::test]
    async fn pairing_posts_once_with_cairn_scopes() {
        let server = MockServer::spawn(|request| {
            assert!(request.starts_with("POST /connect/token "));
            assert!(request
                .contains("grant_type=urn%3Acairn%3Aparams%3Aoauth%3Agrant-type%3Apairing_code"));
            assert!(request.contains("scope=cairn.read+cairn.write+offline_access"));
            assert!(request.contains("client_id=cairn-desktop"));
            assert!(request.contains("device_name=Cairn+%26+Test"));
            (200, token_reply("access", "refresh"), vec![])
        });
        let url = Url::parse(&server.origin).unwrap();
        let token = redeem(
            &url,
            &client(),
            zeroize::Zeroizing::new("a".repeat(43)),
            Some("Cairn & Test"),
        )
        .await
        .unwrap();
        assert_eq!(token.refresh_token, "refresh");
        assert_eq!(server.count("POST /connect/token "), 1);
    }

    #[test]
    fn credential_account_is_scoped_by_origin_and_user() {
        let production = Url::parse("https://work.example.com/").unwrap();
        let staging = Url::parse("https://staging.example.com/").unwrap();
        assert_ne!(
            account_for(&production, "instance", "u1"),
            account_for(&staging, "instance", "u1")
        );
        assert_ne!(
            account_for(&production, "instance", "u1"),
            account_for(&production, "instance", "u2")
        );
        // CLI 与桌面端使用不同 service，互不覆盖（§5.1）。
        assert_ne!(KEYRING_SERVICE, "cairn-cli");
    }

    #[tokio::test]
    async fn concurrent_refresh_is_single_flight() {
        let refreshes = Arc::new(AtomicUsize::new(0));
        let counter = Arc::clone(&refreshes);
        let server = MockServer::spawn(move |request| {
            if request.starts_with("POST /connect/token")
                && request.contains("grant_type=refresh_token")
            {
                counter.fetch_add(1, Ordering::SeqCst);
                return (200, token_reply("access-new", "refresh-new"), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = Url::parse(&server.origin).unwrap();
        let manager = Arc::new(AuthManager::new(
            url,
            client(),
            MemoryCredentials::default(),
            "user-1",
        ));
        manager
            .store(&StoredToken {
                access_token: "access-old".into(),
                refresh_token: "refresh-old".into(),
                expires_at: now().saturating_add(10),
            })
            .unwrap();
        let mut tasks = Vec::new();
        for _ in 0..4 {
            let manager = Arc::clone(&manager);
            tasks.push(tokio::spawn(async move { manager.access_token().await }));
        }
        for task in tasks {
            assert_eq!(task.await.unwrap().unwrap(), "access-new");
        }
        assert_eq!(
            refreshes.load(Ordering::SeqCst),
            1,
            "并发刷新必须只发一次 /connect/token"
        );
    }

    #[tokio::test]
    async fn invalid_refresh_requires_reauthorization() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("POST /connect/token") {
                return (400, r#"{"error":"invalid_grant"}"#.into(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = Url::parse(&server.origin).unwrap();
        let manager = AuthManager::new(url, client(), MemoryCredentials::default(), "user-1");
        manager
            .store(&StoredToken {
                access_token: "old".into(),
                refresh_token: "revoked".into(),
                expires_at: now().saturating_add(1),
            })
            .unwrap();
        assert!(matches!(
            manager.access_token().await,
            Err(AppError::AuthRequired)
        ));
        assert!(
            manager.load().unwrap().is_none(),
            "无效或已吊销的刷新密钥必须清除本地凭据"
        );
    }

    #[tokio::test]
    async fn transient_503_on_refresh_preserves_stored_credentials() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("POST /connect/token") {
                return (503, r#"{"error":"temporarily_unavailable"}"#.into(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = Url::parse(&server.origin).unwrap();
        let manager = AuthManager::new(url, client(), MemoryCredentials::default(), "user-1");
        manager
            .store(&StoredToken {
                access_token: "old-access".into(),
                refresh_token: "still-valid-90d-refresh".into(),
                expires_at: now().saturating_add(1),
            })
            .unwrap();

        let err = manager.access_token().await.unwrap_err();
        assert!(
            matches!(err, AppError::Api(_)),
            "503 应返回 Api 错误而非 AuthRequired，实际为 {err:?}"
        );
        let kept = manager
            .load()
            .unwrap()
            .expect("503 临时失败不得清除 90 天刷新密钥");
        assert_eq!(kept.refresh_token, "still-valid-90d-refresh");
    }

    #[tokio::test]
    async fn force_refresh_503_preserves_credentials_while_401_clears_them() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("POST /connect/token") && request.contains("keep-90d") {
                return (503, r#"{"error":"temporarily_unavailable"}"#.into(), vec![]);
            }
            if request.starts_with("POST /connect/token") && request.contains("revoked-90d") {
                return (400, r#"{"error":"invalid_grant"}"#.into(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = Url::parse(&server.origin).unwrap();
        let manager = AuthManager::new(url, client(), MemoryCredentials::default(), "user-1");
        manager
            .store(&StoredToken {
                access_token: "rejected-access".into(),
                refresh_token: "keep-90d".into(),
                expires_at: now().saturating_add(3600),
            })
            .unwrap();

        let err = manager.force_refresh("rejected-access").await.unwrap_err();
        assert!(matches!(err, AppError::Api(_)));
        assert_eq!(manager.load().unwrap().unwrap().refresh_token, "keep-90d");

        manager
            .store(&StoredToken {
                access_token: "rejected-access".into(),
                refresh_token: "revoked-90d".into(),
                expires_at: now().saturating_add(3600),
            })
            .unwrap();
        let err = manager.force_refresh("rejected-access").await.unwrap_err();
        assert!(matches!(err, AppError::AuthRequired));
        assert!(manager.load().unwrap().is_none());
    }

    #[tokio::test]
    async fn logout_revokes_current_device_and_clears_credentials() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("DELETE /v1/auth/devices/current") {
                return (204, String::new(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = Url::parse(&server.origin).unwrap();
        let manager = AuthManager::new(url, client(), MemoryCredentials::default(), "user-1");
        manager
            .store(&StoredToken {
                access_token: "valid".into(),
                refresh_token: "refresh".into(),
                expires_at: now().saturating_add(3600),
            })
            .unwrap();
        manager.logout().await.unwrap();
        assert!(manager.load().unwrap().is_none());
        assert_eq!(server.count("DELETE /v1/auth/devices/current"), 1);
        assert_eq!(server.count("/v1/auth/logout"), 0);
    }
}
