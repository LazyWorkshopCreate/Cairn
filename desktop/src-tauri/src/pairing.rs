use crate::{
    config,
    error::{AppError, Result},
};
use serde::Serialize;
use url::Url;
use zeroize::{Zeroize, Zeroizing};

pub struct PairingRequest {
    pub id: uuid::Uuid,
    pub server: Url,
    pub code: Zeroizing<String>,
    pub fingerprint: Option<String>,
    pub private_http: bool,
}

#[derive(Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PairingPreview {
    pub id: uuid::Uuid,
    pub server: String,
    pub fingerprint: Option<String>,
    pub private_http: bool,
}

fn invalid() -> AppError {
    AppError::Validation("无效的 Cairn 桌面配对链接或一次性配对码。".into())
}

impl PairingRequest {
    pub fn manual(server: &str, mut code: Zeroizing<String>) -> Result<Self> {
        let trimmed = code.trim();
        if trimmed.len() != 43
            || !trimmed
                .bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_'))
        {
            return Err(invalid());
        }
        if trimmed.len() != code.len() {
            let value = Zeroizing::new(trimmed.to_owned());
            code.zeroize();
            code = value;
        }
        let (server, transport) = config::normalize_server(server)?;
        Ok(Self {
            id: uuid::Uuid::now_v7(),
            server,
            code,
            fingerprint: None,
            private_http: transport == config::Transport::Consent,
        })
    }

    pub fn parse(link: &str) -> Result<Self> {
        let query = link
            .trim()
            .strip_prefix("cairn://pair?")
            .ok_or_else(invalid)?;
        if query.len() > 4096 || query.contains('#') {
            return Err(invalid());
        }
        let (mut server, mut code, mut fingerprint) = (None, None, None);
        for param in query.split('&') {
            let (key, value) = param.split_once('=').ok_or_else(invalid)?;
            match key {
                "s" if server.is_none() => {
                    server = Some(crate::protocol::percent_decode(value).ok_or_else(invalid)?)
                }
                "k" if code.is_none() => code = Some(Zeroizing::new(value.to_owned())),
                "fp" if fingerprint.is_none()
                    && value.len() == 64
                    && value.bytes().all(|byte| byte.is_ascii_hexdigit()) =>
                {
                    fingerprint = Some(value.to_ascii_lowercase())
                }
                _ => return Err(invalid()),
            }
        }
        let mut request = Self::manual(&server.ok_or_else(invalid)?, code.ok_or_else(invalid)?)?;
        if fingerprint.is_some() && request.server.scheme() != "https" {
            return Err(invalid());
        }
        request.fingerprint = fingerprint;
        Ok(request)
    }

    pub fn preview(&self) -> PairingPreview {
        PairingPreview {
            id: self.id,
            server: self.server.to_string(),
            fingerprint: self.fingerprint.clone(),
            private_http: self.private_http,
        }
    }
}

/// Consume all argument strings and wipe each pairing URI immediately after parsing.
pub fn capture(args: impl IntoIterator<Item = String>) -> Option<PairingRequest> {
    launch_arguments(args).0
}

pub fn launch_arguments(
    args: impl IntoIterator<Item = String>,
) -> (Option<PairingRequest>, Option<String>) {
    let mut pending = None;
    let mut server = None;
    for mut arg in args {
        if arg.starts_with("cairn:") {
            if let Ok(request) = PairingRequest::parse(&arg) {
                pending = Some(request);
            }
        } else if let Some(value) = arg.strip_prefix("--server=") {
            if let Ok(url) = config::consented_server(value, None) {
                server = Some(url.to_string());
            }
        }
        arg.zeroize();
    }
    (pending, server)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cold_and_hot_arguments_use_same_secret_free_preview() {
        let code = "a".repeat(43);
        let cold = capture([
            "cairn-desktop".into(),
            format!("cairn://pair?s=https%3A%2F%2Fexample.org&k={code}"),
        ])
        .unwrap();
        assert_eq!(cold.server.as_str(), "https://example.org/");
        let hot = capture([
            "cairn-desktop".into(),
            format!("cairn://pair?s=http%3A%2F%2F192.168.0.2&k={code}"),
        ])
        .unwrap();
        assert!(hot.private_http);
        assert!(!serde_json::to_string(&hot.preview())
            .unwrap()
            .contains(&code));
        let mut secret = hot.code;
        secret.zeroize();
        assert!(secret.is_empty());
    }

    #[test]
    fn validates_fingerprint_transport_and_duplicate_parameters() {
        let code = "a".repeat(43);
        let fp = "F".repeat(64);
        let link = |server| format!("cairn://pair?s={server}&k={code}&fp={fp}");
        assert_eq!(
            PairingRequest::parse(&link("https://example.org"))
                .unwrap()
                .fingerprint
                .unwrap(),
            fp.to_lowercase()
        );
        assert!(PairingRequest::parse(&link("http://localhost")).is_err());
        assert!(
            PairingRequest::parse(&format!("{}&k={code}", link("https://example.org"))).is_err()
        );
        assert!(PairingRequest::parse(&link("http://example.org")).is_err());
    }
}
