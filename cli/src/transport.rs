use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr, ToSocketAddrs};

use reqwest::{Client, ClientBuilder, Url, redirect::Policy};

use crate::{Result, failure};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Transport {
    Https,
    LoopbackHttp,
    PrivateHttp,
}

pub(crate) fn origin(value: &str) -> Result<(Url, Transport)> {
    let trimmed = value.trim();
    if trimmed.chars().any(char::is_control) {
        return Err(failure("服务端地址无效").into());
    }
    let url = Url::parse(trimmed).map_err(|_| failure("服务端地址无效"))?;
    let root = trimmed
        .split_once("://")
        .map(|(_, rest)| rest)
        .unwrap_or_default();
    let (authority, path) = root.split_once('/').unwrap_or((root, ""));
    if authority.contains('@')
        || !path.is_empty()
        || trimmed.contains('\\')
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
        || url.path() != "/"
    {
        return Err(failure("服务端地址必须是站点根地址，不能包含凭据、路径或参数").into());
    }
    let kind = match (url.scheme(), url.host_str()) {
        ("https", Some(_)) => Transport::Https,
        ("http", Some(host @ ("localhost" | "127.0.0.1" | "[::1]")))
            if authority.eq_ignore_ascii_case(host)
                || authority.rsplit_once(':').is_some_and(|(raw, port)| {
                    !port.is_empty()
                        && port.bytes().all(|byte| byte.is_ascii_digit())
                        && raw.eq_ignore_ascii_case(host)
                }) =>
        {
            Transport::LoopbackHttp
        }
        ("http", Some(host))
            if host.parse::<IpAddr>().is_ok_and(private_ip) || host.ends_with(".local") =>
        {
            Transport::PrivateHttp
        }
        _ => return Err(failure("公网服务端必须使用 HTTPS").into()),
    };
    Ok((url, kind))
}

fn private_ip(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(ip) => {
            let [first, second, ..] = ip.octets();
            ip.is_private() || (first == 100 && (64..=127).contains(&second))
        }
        IpAddr::V6(_) => false,
    }
}

pub(crate) fn pinned_addresses(server: &Url, kind: Transport) -> Result<Vec<SocketAddr>> {
    let Some(host) = server.host_str() else {
        return Err(failure("服务端地址缺少主机名").into());
    };
    if kind == Transport::LoopbackHttp && host == "localhost" {
        return Ok(vec![
            SocketAddr::from((Ipv6Addr::LOCALHOST, 0)),
            SocketAddr::from((Ipv4Addr::LOCALHOST, 0)),
        ]);
    }
    if kind != Transport::PrivateHttp || !host.ends_with(".local") {
        return Ok(Vec::new());
    }
    let addrs = (host, 0)
        .to_socket_addrs()
        .map_err(|_| failure("无法解析 .local 服务端地址"))?
        .collect::<Vec<_>>();
    require_private_addresses(&addrs)?;
    Ok(addrs)
}

fn require_private_addresses(addrs: &[SocketAddr]) -> Result<()> {
    if addrs.is_empty()
        || !addrs.iter().all(|address| {
            private_ip(address.ip())
                || matches!(address.ip(), IpAddr::V4(ip) if ip == Ipv4Addr::LOCALHOST)
                || address.ip() == IpAddr::V6(Ipv6Addr::LOCALHOST)
        })
    {
        return Err(failure(".local 服务端必须解析到私网或回环地址").into());
    }
    Ok(())
}

tokio::task_local! {
    pub(crate) static HTTP_ORIGIN: (Url, Vec<SocketAddr>);
}

pub(crate) fn client_builder() -> ClientBuilder {
    let client = Client::builder().redirect(Policy::custom(|attempt| {
        if attempt
            .previous()
            .last()
            .is_some_and(|from| downgrade(from, attempt.url()))
        {
            return attempt.error("拒绝跨源 HTTPS 到 HTTP 降级重定向");
        }
        // Keep pairing forms and management requests at the configured endpoint.
        attempt.stop()
    }));
    let Ok((server, addresses)) = HTTP_ORIGIN.try_with(Clone::clone) else {
        return client;
    };
    let client = client.no_proxy();
    match server.host_str() {
        Some(host) if !addresses.is_empty() => client.resolve_to_addrs(host, &addresses),
        _ => client,
    }
}

fn downgrade(from: &Url, to: &Url) -> bool {
    from.scheme() == "https" && to.scheme() == "http" && from.origin() != to.origin()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shared_origin_vectors() {
        for row in include_str!("../../tests/fixtures/server-url-transport.tsv")
            .lines()
            .filter(|row| !row.starts_with('#'))
        {
            let (url, expected) = row.split_once('\t').unwrap();
            let actual = match origin(url).map(|(_, kind)| kind) {
                Ok(Transport::Https) => "https",
                Ok(Transport::LoopbackHttp) => "loopback",
                Ok(Transport::PrivateHttp) => "consent",
                Err(_) => "reject",
            };
            assert_eq!(actual, expected, "{url}");
        }
    }

    #[test]
    fn dot_local_resolution_must_be_nonempty_and_entirely_private() {
        let private = "192.168.1.5:0".parse().unwrap();
        let public = "8.8.8.8:0".parse().unwrap();
        let tailnet = "100.127.255.254:0".parse().unwrap();
        let loopback_v4 = "127.0.0.1:0".parse().unwrap();
        let loopback_v6 = "[::1]:0".parse().unwrap();
        assert!(require_private_addresses(&[]).is_err());
        assert!(require_private_addresses(&[private, public]).is_err());
        assert!(require_private_addresses(&[private, tailnet]).is_ok());
        assert!(require_private_addresses(&[loopback_v4, loopback_v6]).is_ok());
        assert!(origin("http://127.1:18760").is_err());
        assert!(origin("http://localhost:18760/..").is_err());
        assert!(origin("https://cairn.example/.").is_err());
    }

    #[test]
    fn rejects_cross_origin_https_to_http_downgrade() {
        let https = Url::parse("https://cairn.example/").unwrap();
        assert!(downgrade(
            &https,
            &Url::parse("http://192.168.1.5/").unwrap()
        ));
        assert!(downgrade(
            &https,
            &Url::parse("http://cairn.example/").unwrap()
        ));
        assert!(!downgrade(
            &https,
            &Url::parse("https://other.example/").unwrap()
        ));
    }
}
