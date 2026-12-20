use thiserror::Error;

/// 桌面客户端内部错误。所有对外（Tauri IPC）错误都只经 `to_string()` 传递，
/// 不把令牌、正文或绝对路径写入日志（§10.1）。
#[derive(Debug, Error)]
pub enum AppError {
    #[error("配置错误：{0}")]
    Config(String),
    #[error("数据库错误：{0}")]
    Database(String),
    #[error("本地存储错误：{0}")]
    Storage(String),
    #[error("接口请求错误：{0}")]
    Api(String),
    #[error("读取暂时受限，将在 {0} 秒后继续同步。")]
    ReadRateLimited(u64),
    #[error("当前站点已不允许离线访问。")]
    SiteCacheRevoked,
    #[error("校验失败：{0}")]
    Validation(String),
    #[error("冲突：{0}")]
    Conflict(String),
    #[error("本地数据已损坏或缺失：{0}")]
    CorruptBlob(String),
    #[error("凭据已失效，需要重新授权")]
    AuthRequired,
    #[error("无法联机确认桌面访问权限，本地资料已锁定。")]
    DesktopAccessUnavailable,
    #[error("服务器实例已变更，已保留本地数据。请核对服务器地址。")]
    InstanceMismatch,
    #[error("离线租约已到期，请重新连接服务器。")]
    LeaseExpired,
    #[error("网络连接暂不可用。")]
    NetworkOffline,
    #[error("数据库版本 {found} 高于本客户端支持的 {supported}，请升级客户端")]
    Downgrade { found: i64, supported: i64 },
}

pub type Result<T> = std::result::Result<T, AppError>;

impl From<rusqlite::Error> for AppError {
    fn from(error: rusqlite::Error) -> Self {
        AppError::Database(error.to_string())
    }
}

impl From<std::io::Error> for AppError {
    fn from(error: std::io::Error) -> Self {
        AppError::Storage(error.to_string())
    }
}

impl From<serde_json::Error> for AppError {
    fn from(error: serde_json::Error) -> Self {
        AppError::Storage(error.to_string())
    }
}

impl From<url::ParseError> for AppError {
    fn from(error: url::ParseError) -> Self {
        AppError::Validation(error.to_string())
    }
}

impl From<reqwest::Error> for AppError {
    fn from(error: reqwest::Error) -> Self {
        // An established pooled connection can disappear during send or body transfer.
        // Reqwest reports that interruption separately from a failed connect or timeout.
        let mut source: Option<&(dyn std::error::Error + 'static)> = Some(&error);
        while let Some(cause) = source {
            if cause
                .downcast_ref::<reqwest::Error>()
                .is_some_and(|error| error.is_request() || error.is_body() || error.is_timeout())
            {
                return AppError::NetworkOffline;
            }
            source = cause.source();
        }
        if error.is_connect() {
            AppError::NetworkOffline
        } else {
            AppError::Api(error.without_url().to_string())
        }
    }
}
