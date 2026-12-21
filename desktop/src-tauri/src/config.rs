use crate::error::{AppError, Result};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::Write,
    net::{IpAddr, SocketAddr},
    path::{Path, PathBuf},
};
use url::Url;

/// 沿用现有 `desktop.json`（§6.1）：升级后首次启动仍保留用户已填的服务器地址。
/// `user_id` / `display_name` 只是定位凭据库条目与显示所需，不含任何密钥（§5.1）。
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct DesktopConfig {
    #[serde(default)]
    pub server: String,
    #[serde(default)]
    pub user_id: String,
    #[serde(default)]
    pub display_name: String,
    #[serde(default)]
    pub instance_id: String,
    #[serde(default)]
    pub private_http_origin: Option<String>,
    #[serde(default)]
    pub device_revoked: bool,
}

pub fn config_path(root: &Path) -> PathBuf {
    root.join("desktop.json")
}

pub fn load(root: &Path) -> Result<DesktopConfig> {
    match fs::read_to_string(config_path(root)) {
        Ok(contents) => {
            Ok(serde_json::from_str(&contents)
                .map_err(|error| AppError::Config(error.to_string()))?)
        }
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(DesktopConfig::default()),
        Err(error) => Err(AppError::Config(error.to_string())),
    }
}

pub fn save(root: &Path, config: &DesktopConfig) -> Result<()> {
    fs::create_dir_all(root)?;
    let body = serde_json::to_vec_pretty(config)?;
    atomic_write(&config_path(root), &body)
}

/// 临时文件 -> 写盘 -> fsync -> 原子 rename。崩溃时不会留下半截配置或 Blob。
pub fn atomic_write(path: &Path, bytes: &[u8]) -> Result<()> {
    let parent = path
        .parent()
        .ok_or_else(|| AppError::Config("缺少配置目录。".into()))?;
    let mut temporary = tempfile::NamedTempFile::new_in(parent)?;
    temporary.write_all(bytes)?;
    temporary.as_file().sync_all()?;
    temporary.persist(path).map_err(|error| error.error)?;
    Ok(())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Transport {
    Https,
    Loopback,
    Consent,
}

/// 管理地址只能是 HTTP(S) 根地址。私网 HTTP 连接还需要单独验证用户同意和 DNS。
pub fn normalize_server(input: &str) -> Result<(Url, Transport)> {
    let input = input.trim();
    if input.chars().any(char::is_control) {
        return Err(AppError::Validation("无效的管理站点地址。".into()));
    }
    let url =
        Url::parse(input).map_err(|_| AppError::Validation("请输入完整的管理站点地址。".into()))?;
    let root = input
        .split_once("://")
        .map(|(_, value)| value)
        .unwrap_or_default();
    let (authority, path) = root.split_once('/').unwrap_or((root, ""));
    if authority.contains('@')
        || !path.is_empty()
        || input.contains('\\')
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
        || url.path() != "/"
    {
        return Err(AppError::Validation("请只填写站点根地址。".into()));
    }
    let transport = match (url.scheme(), url.host_str()) {
        ("https", Some(_)) => Transport::Https,
        ("http", Some(host @ ("localhost" | "127.0.0.1" | "[::1]")))
            if authority.eq_ignore_ascii_case(host)
                || authority.rsplit_once(':').is_some_and(|(raw, port)| {
                    !port.is_empty()
                        && port.bytes().all(|byte| byte.is_ascii_digit())
                        && raw.eq_ignore_ascii_case(host)
                }) =>
        {
            Transport::Loopback
        }
        ("http", Some(host)) if host.ends_with(".local") || host.parse().is_ok_and(private_ip) => {
            Transport::Consent
        }
        _ => return Err(AppError::Validation("公网管理地址必须使用 HTTPS。".into())),
    };
    Ok((url, transport))
}

pub fn consented_server(input: &str, consent: Option<&str>) -> Result<Url> {
    let (url, transport) = normalize_server(input)?;
    if transport == Transport::Consent && consent != Some(origin(&url).as_str()) {
        return Err(AppError::Validation(
            "请先确认允许连接此局域网 HTTP 地址。".into(),
        ));
    }
    Ok(url)
}

fn private_ip(ip: IpAddr) -> bool {
    matches!(ip, IpAddr::V4(ip) if ip.is_private() || (ip.octets()[0] == 100 && (64..=127).contains(&ip.octets()[1])))
}

fn private_addresses(addresses: &[SocketAddr]) -> bool {
    !addresses.is_empty()
        && addresses.iter().all(|addr| {
            private_ip(addr.ip())
                || matches!(addr.ip(), IpAddr::V4(ip) if ip == std::net::Ipv4Addr::LOCALHOST)
                || addr.ip() == IpAddr::V6(std::net::Ipv6Addr::LOCALHOST)
        })
}

struct PrivateDns;

impl reqwest::dns::Resolve for PrivateDns {
    fn resolve(&self, name: reqwest::dns::Name) -> reqwest::dns::Resolving {
        Box::pin(async move {
            let addresses: Vec<_> = tokio::net::lookup_host((name.as_str(), 0)).await?.collect();
            if !private_addresses(&addresses) {
                return Err(std::io::Error::other(".local 必须仅解析到私网或回环地址。").into());
            }
            Ok(Box::new(addresses.into_iter()) as reqwest::dns::Addrs)
        })
    }
}

fn build_http_client(
    server: Option<&Url>,
    builder: reqwest::ClientBuilder,
) -> Result<reqwest::Client> {
    use std::sync::Arc;
    let mut builder = builder
        .user_agent(concat!("cairn-desktop/", env!("CARGO_PKG_VERSION")))
        .redirect(reqwest::redirect::Policy::none())
        .no_proxy();
    if let Some(url) = server.filter(|url| url.scheme() == "http") {
        match url.host_str() {
            Some("localhost") => {
                builder = builder.resolve_to_addrs(
                    "localhost",
                    &["[::1]:0".parse().unwrap(), "127.0.0.1:0".parse().unwrap()],
                )
            }
            Some(host) if host.ends_with(".local") => {
                builder = builder.dns_resolver(Arc::new(PrivateDns))
            }
            _ => {}
        }
    }
    builder.build().map_err(Into::into)
}

pub fn http_client(server: Option<&Url>) -> Result<reqwest::Client> {
    use std::time::Duration;
    build_http_client(
        server,
        reqwest::Client::builder()
            .connect_timeout(Duration::from_secs(3))
            .timeout(Duration::from_secs(30)),
    )
}

pub fn download_http_client(server: Option<&Url>) -> Result<reqwest::Client> {
    use std::time::Duration;
    build_http_client(
        server,
        reqwest::Client::builder()
            .connect_timeout(Duration::from_secs(10))
            .read_timeout(Duration::from_secs(60)),
    )
}

pub fn instance_origin(server: &Url, instance_id: &str) -> String {
    format!("{}|{instance_id}", origin(server))
}

pub fn origin(server: &Url) -> String {
    server.origin().ascii_serialization()
}

pub fn to_hex(bytes: &[u8]) -> String {
    let mut result = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        result.push(char::from_digit((byte >> 4) as u32, 16).unwrap());
        result.push(char::from_digit((byte & 0x0f) as u32, 16).unwrap());
    }
    result
}

/// 按「服务器 Origin + 用户」分库：用哈希而不是原始 userId 作为目录名，
/// 既避免路径穿越，也保证切换 --server= 时缓存互不可见（§6.1、§13.2 场景 14）。
pub fn origin_key(server_origin: &str) -> String {
    to_hex(&Sha256::digest(server_origin.as_bytes()))[..16].to_string()
}

pub fn user_key(user_id: &str) -> String {
    to_hex(&Sha256::digest(user_id.as_bytes()))[..24].to_string()
}

pub fn data_dir(app_data: &Path, server_origin: &str, user_id: &str) -> PathBuf {
    app_data
        .join("servers")
        .join(origin_key(server_origin))
        .join("users")
        .join(user_key(user_id))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shared_transport_fixture_and_per_origin_consent() {
        for row in include_str!("../../../tests/fixtures/server-url-transport.tsv")
            .lines()
            .filter(|line| !line.starts_with('#'))
        {
            let (url, expected) = row.split_once('\t').unwrap();
            let actual = match normalize_server(url) {
                Ok((_, Transport::Https)) => "https",
                Ok((_, Transport::Loopback)) => "loopback",
                Ok((url, Transport::Consent)) => {
                    assert!(consented_server(url.as_str(), None).is_err());
                    assert!(consented_server(url.as_str(), Some("http://10.255.1.2")).is_err());
                    assert!(consented_server(url.as_str(), Some(&origin(&url))).is_ok());
                    "consent"
                }
                Err(_) => "reject",
            };
            assert_eq!(actual, expected, "{url}");
        }
    }

    #[test]
    fn local_dns_cannot_mix_public_or_unsupported_addresses() {
        let addresses = |values: &[&str]| {
            values
                .iter()
                .map(|value| value.parse().unwrap())
                .collect::<Vec<SocketAddr>>()
        };
        assert!(private_addresses(&addresses(&[
            "10.0.0.1:0",
            "[::1]:0",
            "100.64.0.1:0"
        ])));
        for bad in [
            "8.8.8.8:0",
            "[fc00::1]:0",
            "127.0.0.2:0",
            "[::ffff:127.0.0.1]:0",
        ] {
            assert!(!private_addresses(&addresses(&["10.0.0.1:0", bad])));
        }
        assert!(!private_addresses(&[]));
    }

    #[test]
    fn server_normalization_rejects_non_root_and_insecure() {
        assert!(normalize_server("https://work.example.com/").is_ok());
        assert!(normalize_server("http://localhost:18761/").is_ok());
        assert!(normalize_server("http://work.example.com/").is_err());
        assert!(normalize_server("https://work.example.com/v1").is_err());
        assert!(normalize_server("https://user:pw@work.example.com/").is_err());
        assert!(normalize_server("https://work.example.com/?a=1").is_err());
        assert!(normalize_server("https://work.example.com/#x").is_err());
    }

    #[test]
    fn directories_are_isolated_and_stable() {
        let root = Path::new("C:/appdata/knowledge");
        let production = data_dir(root, "https://work.example.com", "user-a");
        let staging = data_dir(root, "https://staging.example.com", "user-a");
        let other_user = data_dir(root, "https://work.example.com", "user-b");
        assert_ne!(production, staging);
        assert_ne!(production, other_user);
        assert_eq!(
            production,
            data_dir(root, "https://work.example.com", "user-a")
        );
        assert!(!production.to_string_lossy().contains(".."));
    }

    #[test]
    fn config_round_trip_and_atomic_write() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("nested");
        save(
            &path,
            &DesktopConfig {
                server: "https://work.example.com/".into(),
                ..Default::default()
            },
        )
        .unwrap();
        assert_eq!(load(&path).unwrap().server, "https://work.example.com/");
        let target = path.join("raw.bin");
        atomic_write(&target, b"first").unwrap();
        atomic_write(&target, b"second").unwrap();
        assert_eq!(fs::read(&target).unwrap(), b"second");
        assert!(!path.join("raw.tmp").exists());
    }
}
