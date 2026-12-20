use crate::error::{AppError, Result};
use reqwest::{Client, Method, RequestBuilder};
use std::collections::HashMap;
use url::Url;

/// IPC 到服务端的响应（§9.1）。正文走原始字节，不经过 Base64 JSON。
#[derive(Debug, Clone)]
pub struct ApiResponse {
    pub status: u16,
    pub headers: HashMap<String, String>,
    pub body: Vec<u8>,
}

impl ApiResponse {
    pub fn header(&self, name: &str) -> Option<&str> {
        self.headers
            .get(&name.to_ascii_lowercase())
            .map(String::as_str)
    }
}

/// 所有请求都只发往已配置服务器的 `/v1/` 路径；`/connect/*` 设备端点
/// 只由 `auth` 模块直接调用，不开放给 WebView（§9.1、§10.1）。
pub fn validate_api_path(server: &Url, path: &str) -> Result<Url> {
    let route = path.split('?').next().unwrap_or_default();
    if !route.starts_with("/v1/")
        || route
            .split('/')
            .any(|segment| segment == "." || segment == "..")
        || path.contains('#')
        || path.contains('\\')
        || path.contains("//")
    {
        return Err(AppError::Validation(
            "API 路径必须是本站 /v1/ 下的相对路径。".into(),
        ));
    }
    let url = server.join(path)?;
    if url.origin() != server.origin() || !url.path().starts_with("/v1/") {
        return Err(AppError::Validation(
            "API 路径不能离开本站 /v1/ 接口。".into(),
        ));
    }
    Ok(url)
}

pub struct ApiClient {
    server: Url,
    http: Client,
    access_epoch: Option<(tokio::sync::watch::Receiver<u64>, u64)>,
}

impl ApiClient {
    pub fn new(server: Url, http: Client) -> Self {
        Self {
            server,
            http,
            access_epoch: None,
        }
    }

    pub(crate) fn with_access_epoch(
        mut self,
        current: tokio::sync::watch::Receiver<u64>,
        epoch: u64,
    ) -> Self {
        self.access_epoch = Some((current, epoch));
        self
    }

    pub fn server(&self) -> &Url {
        &self.server
    }

    pub fn http(&self) -> &Client {
        &self.http
    }

    pub fn url_for(&self, path: &str) -> Result<Url> {
        validate_api_path(&self.server, path)
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn request(
        &self,
        method: Method,
        path: &str,
        token: Option<&str>,
        headers: &[(String, String)],
        body: Vec<u8>,
    ) -> Result<ApiResponse> {
        let url = self.url_for(path)?;
        let mut builder = self.http.request(method, url);
        if let Some(value) = token {
            builder = builder.bearer_auth(value);
        }
        for (name, value) in headers {
            builder = builder.header(name, value);
        }
        if !body.is_empty() {
            builder = builder.body(body);
        }
        let Some((current, epoch)) = &self.access_epoch else {
            return read_response(builder).await;
        };
        let mut changed = current.clone();
        if *changed.borrow() != *epoch {
            return Err(AppError::DesktopAccessUnavailable);
        }
        tokio::select! {
            response = async {
                let mut response = read_response(builder).await?;
                if response.status == 403 {
                    if let Some(token) = token {
                        match crate::state::check_desktop_token(&self.http, &self.server, token).await? {
                            reqwest::StatusCode::OK => (),
                            reqwest::StatusCode::UNAUTHORIZED | reqwest::StatusCode::FORBIDDEN => {
                                // Device revocation must not be interpreted as workspace permission loss.
                                response.status = 401;
                                response.body.clear();
                            }
                            _ => return Err(AppError::DesktopAccessUnavailable),
                        }
                    }
                }
                Ok(response)
            } => response,
            _ = changed.wait_for(|current| current != epoch) => Err(AppError::DesktopAccessUnavailable),
        }
    }
}

/// Management requests use a fixed origin and never follow redirects.
pub(crate) fn reject_redirect(response: &reqwest::Response) -> Result<()> {
    if response.status().is_redirection() && response.status() != reqwest::StatusCode::NOT_MODIFIED
    {
        return Err(AppError::Validation(
            "拒绝管理接口重定向或传输降级。".into(),
        ));
    }
    Ok(())
}

async fn read_response(builder: RequestBuilder) -> Result<ApiResponse> {
    let response = builder.send().await?;
    reject_redirect(&response)?;
    let status = response.status().as_u16();
    let mut response_headers = HashMap::new();
    for (name, value) in response.headers() {
        if let Ok(text) = value.to_str() {
            response_headers.insert(name.as_str().to_ascii_lowercase(), text.to_string());
        }
    }
    let bytes = response.bytes().await?.to_vec();
    Ok(ApiResponse {
        status,
        headers: response_headers,
        body: bytes,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn server() -> Url {
        Url::parse("https://work.example.com/").unwrap()
    }

    #[test]
    fn only_same_origin_v1_paths_are_allowed() {
        let server = server();
        assert_eq!(
            validate_api_path(&server, "/v1/workspaces?page=1")
                .unwrap()
                .as_str(),
            "https://work.example.com/v1/workspaces?page=1"
        );
        for bad in [
            "/connect/token",
            "/v1/../connect/token",
            "https://evil.example/v1/auth/me",
            "//evil.example/v1/auth/me",
            "/v1/auth/me#fragment",
            "/v1\\auth/me",
            "/v1//auth/me",
            "/v2/auth/me",
        ] {
            assert!(validate_api_path(&server, bad).is_err(), "{bad}");
        }
    }

    #[tokio::test]
    async fn configured_client_refuses_redirects_before_forwarding_credentials() {
        let target = crate::test_support::MockServer::spawn(|_| (200, "ok".into(), vec![]));
        let redirected = format!("{}v1/workspaces", target.origin);
        let source = crate::test_support::MockServer::spawn(move |_| {
            (
                307,
                String::new(),
                vec![("Location".into(), redirected.clone())],
            )
        });
        let server = Url::parse(&source.origin).unwrap();
        let client = ApiClient::new(
            server.clone(),
            crate::config::http_client(Some(&server)).unwrap(),
        );
        assert!(matches!(
            client
                .request(Method::GET, "/v1/workspaces", Some("fixture"), &[], vec![])
                .await,
            Err(AppError::Validation(_))
        ));
        assert!(target.all().is_empty());
    }

    #[tokio::test]
    async fn device_revocation_does_not_look_like_resource_permission_loss() {
        use std::sync::{
            atomic::{AtomicBool, Ordering},
            Arc,
        };

        let allowed = Arc::new(AtomicBool::new(true));
        let policy = Arc::clone(&allowed);
        let server = crate::test_support::MockServer::spawn(move |request| {
            if request.starts_with("GET /v1/sync/desktop-policy ") && policy.load(Ordering::SeqCst)
            {
                (200, String::new(), vec![])
            } else {
                (403, "{}".into(), vec![])
            }
        });
        let (current, receiver) = tokio::sync::watch::channel(1);
        let client = ApiClient::new(
            Url::parse(&server.origin).unwrap(),
            Client::builder().no_proxy().build().unwrap(),
        )
        .with_access_epoch(receiver, 1);
        let get_resource = || {
            client.request(
                Method::GET,
                "/v1/workspaces/synthetic",
                Some("desktop-fixture"),
                &[],
                Vec::new(),
            )
        };

        assert_eq!(get_resource().await.unwrap().status, 403);
        allowed.store(false, Ordering::SeqCst);
        assert_eq!(get_resource().await.unwrap().status, 401);
        current.send(2).unwrap();
        assert!(matches!(
            get_resource().await,
            Err(AppError::DesktopAccessUnavailable)
        ));
        assert_eq!(server.count("GET /v1/workspaces/synthetic "), 2);
    }
}
