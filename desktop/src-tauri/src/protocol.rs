use crate::{
    error::{AppError, Result},
    outbox::node_path,
    path_rules,
    state::{DesktopState, Session},
};
use rusqlite::{params, Connection, OptionalExtension};

/// 自定义协议只读提供已缓存正文与图片（§4.1、§10.1）。
/// 目标形式：`cairn-asset://localhost/ws/<workspaceId>/node/<nodeId>[/<相对路径>]`。
/// Windows 下 WebView2 会把它改写成 `http://cairn-asset.localhost/ws/...`，
/// 因此解析时统一丢弃 scheme 主机段。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AssetTarget {
    pub workspace_id: String,
    pub node_id: String,
    pub relative: Vec<String>,
}

const PROTOCOL_CSP: &str = "sandbox; default-src 'none'; img-src 'self'; style-src 'none'; script-src 'none'; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'";

#[derive(Debug)]
pub struct AssetResponse {
    pub status: u16,
    pub content_type: String,
    pub body: Vec<u8>,
    pub cache_control: String,
    pub csp: String,
    pub headers: Vec<(String, String)>,
}

impl AssetResponse {
    pub fn into_http(self) -> tauri::http::Response<Vec<u8>> {
        let mut builder = tauri::http::Response::builder()
            .status(self.status)
            .header("Content-Type", self.content_type)
            .header("Cache-Control", self.cache_control)
            .header("Content-Security-Policy", self.csp)
            .header("X-Content-Type-Options", "nosniff");
        for (name, value) in self.headers {
            builder = builder.header(name, value);
        }
        builder.body(self.body).unwrap_or_else(|_| {
            let mut response = tauri::http::Response::new(Vec::new());
            *response.status_mut() = tauri::http::StatusCode::INTERNAL_SERVER_ERROR;
            response
        })
    }

    fn error(status: u16, message: &str) -> Self {
        Self {
            status,
            content_type: "text/plain; charset=utf-8".into(),
            body: message.as_bytes().to_vec(),
            cache_control: "no-store".into(),
            csp: PROTOCOL_CSP.into(),
            headers: Vec::new(),
        }
    }
}

fn is_safe_raster_image_type(content_type: &str) -> bool {
    let media_type = content_type
        .split(';')
        .next()
        .unwrap_or("")
        .trim()
        .to_ascii_lowercase();
    matches!(
        media_type.as_str(),
        "image/png"
            | "image/jpeg"
            | "image/gif"
            | "image/webp"
            | "image/bmp"
            | "image/x-icon"
            | "image/vnd.microsoft.icon"
            | "image/avif"
    )
}

pub(crate) fn percent_decode(value: &str) -> Option<String> {
    let bytes = value.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while index < bytes.len() {
        match bytes[index] {
            b'%' => {
                let high = *bytes.get(index + 1)?;
                let low = *bytes.get(index + 2)?;
                let high = (high as char).to_digit(16)?;
                let low = (low as char).to_digit(16)?;
                out.push(((high << 4) | low) as u8);
                index += 3;
            }
            byte => {
                out.push(byte);
                index += 1;
            }
        }
    }
    String::from_utf8(out).ok()
}

/// 把协议 URI 拆成解码后的路径段，并拒绝控制字符与反斜杠。
pub fn parse_asset_uri(uri: &str) -> Option<AssetTarget> {
    // On Linux the protocol adapter can pass an absolute path for the registered scheme.
    let path = uri.split(['?', '#']).next()?;
    let path = if let Some(rest) = path.strip_prefix("cairn-asset://localhost/") {
        rest
    } else if let Some(rest) = path.strip_prefix("cairn-asset://") {
        rest
    } else if let Some(rest) = path.strip_prefix("http://cairn-asset.localhost/") {
        rest
    } else {
        path.strip_prefix('/')?
    };
    let mut segments = Vec::new();
    for raw in path.split('/') {
        if raw.is_empty() {
            continue;
        }
        let decoded = percent_decode(raw)?;
        if decoded.contains('\\') || decoded.chars().any(|value| value.is_control()) {
            return None;
        }
        segments.push(decoded);
    }
    if segments.len() < 4 || segments[0] != "ws" || segments[2] != "node" {
        return None;
    }
    let workspace_id = segments[1].clone();
    let node_id = segments[3].clone();
    if !valid_id(&workspace_id) || !valid_id(&node_id) {
        return None;
    }
    let mut relative = Vec::new();
    for segment in segments.into_iter().skip(4) {
        if !valid_segment(&segment) {
            return None;
        }
        relative.push(segment);
    }
    Some(AssetTarget {
        workspace_id,
        node_id,
        relative,
    })
}

fn valid_id(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 64
        && value != "."
        && value != ".."
        && value
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '-' | '_'))
}

fn valid_segment(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 255
        && value != "."
        && value != ".."
        && !value.contains('\\')
        && !value.chars().any(|c| c.is_control())
}

pub(crate) fn resolve_by_path(
    connection: &Connection,
    workspace_id: &str,
    segments: &[String],
) -> Result<Option<String>> {
    // 服务端的隐式根节点（ParentId 为空、名称为空）是路径解析起点（FileTreeService）。
    let mut parent: Option<String> = connection
        .query_row(
            "SELECT id FROM nodes WHERE workspace_id=?1 AND parent_id IS NULL
                 AND name='' AND deleted_at IS NULL",
            params![workspace_id],
            |row| row.get(0),
        )
        .optional()?;
    for segment in segments {
        let normalized = path_rules::normalize_name(segment);
        let found: Option<String> = connection
            .query_row(
                "SELECT id FROM nodes WHERE workspace_id=?1 AND parent_id IS ?2
                     AND normalized_name=?3 AND deleted_at IS NULL",
                params![workspace_id, parent, normalized],
                |row| row.get(0),
            )
            .optional()?;
        let Some(id) = found else { return Ok(None) };
        parent = Some(id);
    }
    Ok(parent)
}

/// 解析目标节点当前 revision 的 `(content_type, sha256)`。
pub fn resolve_asset(
    connection: &Connection,
    target: &AssetTarget,
) -> Result<Option<(String, String)>> {
    let node: Option<(i64, Option<String>)> = connection
        .query_row(
            "SELECT kind, current_revision_id FROM nodes
             WHERE id=?1 AND workspace_id=?2 AND deleted_at IS NULL",
            params![target.node_id, target.workspace_id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()?;
    let Some((kind, revision_id)) = node else {
        return Ok(None);
    };
    let revision_id = if target.relative.is_empty() {
        revision_id
    } else {
        // 相对图片引用只从文档/文件夹节点解析；图片本身不能再有子路径。
        if kind == 3 {
            return Ok(None);
        }
        let mut base = node_path(connection, &target.node_id)?;
        base.pop();
        let mut wanted = base;
        wanted.extend(target.relative.iter().cloned());
        let Some(resolved) = resolve_by_path(connection, &target.workspace_id, &wanted)? else {
            return Ok(None);
        };
        connection
            .query_row(
                "SELECT current_revision_id FROM nodes
                 WHERE id=?1 AND kind=3 AND deleted_at IS NULL",
                params![resolved],
                |row| row.get(0),
            )
            .optional()?
            .flatten()
    };
    let Some(revision_id) = revision_id else {
        return Ok(None);
    };
    connection
        .query_row(
            "SELECT content_type, sha256 FROM revisions WHERE id=?1",
            params![revision_id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()
        .map_err(Into::into)
}

fn respond(session: &Session, target: &AssetTarget, lease_days: u64) -> AssetResponse {
    // 本地不认识的空间按「不在缓存中」处理；认识但已撤销或租约过期则拒绝（§7.5、§10.1）。
    let state = match crate::sync::workspace_state(&session.connection, &target.workspace_id) {
        Ok(value) => value,
        Err(error) => {
            tracing::warn!("lease check failed: {error}");
            return AssetResponse::error(500, "资源读取失败。");
        }
    };
    if state.is_none() {
        return AssetResponse::error(404, "资源不在本地缓存中。");
    }
    match crate::sync::offline_readable_workspace(
        &session.connection,
        &target.workspace_id,
        lease_days,
    ) {
        Ok(true) => {}
        Ok(false) => return AssetResponse::error(403, "离线副本已过期，请联网后重新校验。"),
        Err(error) => {
            tracing::warn!("lease check failed: {error}");
            return AssetResponse::error(500, "资源读取失败。");
        }
    }
    let resolved = match resolve_asset(&session.connection, target) {
        Ok(value) => value,
        Err(error) => {
            tracing::warn!("asset resolve failed: {error}");
            return AssetResponse::error(500, "资源读取失败。");
        }
    };
    let Some((content_type, sha)) = resolved else {
        return AssetResponse::error(404, "资源不在本地缓存中。");
    };
    if !is_safe_raster_image_type(&content_type) {
        return AssetResponse::error(415, "不支持直接展示此类型资源。");
    }
    match session.store.get(&sha) {
        Ok(body) => AssetResponse {
            status: 200,
            content_type,
            body,
            // 权限随时可能被撤销：本地协议一律不缓存（§10.1）。
            cache_control: "no-store".into(),
            csp: PROTOCOL_CSP.into(),
            headers: Vec::new(),
        },
        Err(AppError::Storage(_)) => AssetResponse::error(404, "资源需要重新同步。"),
        Err(error) => {
            tracing::warn!("asset read failed: {error}");
            AssetResponse::error(500, "资源读取失败。")
        }
    }
}

pub async fn serve(state: &DesktopState, uri: &str) -> AssetResponse {
    let Some(target) = parse_asset_uri(uri) else {
        return AssetResponse::error(400, "资源请求不合法。");
    };
    let lease_days = state.policy().offline_lease_days;
    let Ok((mut guard, _)) = state.authorized_session_lock().await else {
        return AssetResponse::error(403, "本地资源已锁定，请联机确认桌面访问权限。");
    };
    match guard.as_mut() {
        Some(session) => respond(session, &target, lease_days),
        None => AssetResponse::error(401, "尚未登录。"),
    }
}

// The protocol can reach only these file-content endpoints on the configured server.
fn media_path(uri: &str) -> Option<(String, Option<String>)> {
    let (uri, query) = uri.split_once('?').unwrap_or((uri, ""));
    let route = uri
        .strip_prefix("cairn-asset://localhost/")
        .or_else(|| uri.strip_prefix("http://cairn-asset.localhost/"))
        .or_else(|| uri.strip_prefix('/'))?;
    let parts: Vec<_> = route.split('/').collect();
    let ["media", workspace, kind, id] = parts.as_slice() else {
        return None;
    };
    let workspace = uuid::Uuid::parse_str(workspace).ok()?;
    let id = uuid::Uuid::parse_str(id).ok()?;
    let prefix = format!("/v1/workspaces/{workspace}");
    let mut query = url::form_urlencoded::parse(query.as_bytes());
    match *kind {
        "current" => {
            let tag = match query.next() {
                None => None,
                Some((key, value)) if key == "tag" && query.next().is_none() => {
                    let revision = uuid::Uuid::parse_str(value.trim_matches('"')).ok()?;
                    Some(format!("\"{}\"", revision.simple()))
                }
                _ => return None,
            };
            Some((format!("{prefix}/files/nodes/{id}/content"), tag))
        }
        "preview" => {
            let suffix = match query.next() {
                None => String::new(),
                Some((key, value)) if key == "revisionId" && query.next().is_none() => {
                    format!("?revisionId={}", uuid::Uuid::parse_str(&value).ok()?)
                }
                _ => return None,
            };
            Some((
                format!("{prefix}/files/nodes/{id}/preview-media{suffix}"),
                None,
            ))
        }
        "revision" if query.next().is_none() => {
            Some((format!("{prefix}/revisions/{id}/content"), None))
        }
        _ => None,
    }
}

pub async fn serve_request(
    state: &DesktopState,
    uri: &str,
    method: reqwest::Method,
    range: Option<&str>,
) -> AssetResponse {
    if !matches!(method, reqwest::Method::GET | reqwest::Method::HEAD) {
        return AssetResponse::error(405, "不支持此请求方法。");
    }
    let head = method == reqwest::Method::HEAD;
    let mut response = if let Some((path, tag)) = media_path(uri) {
        let mut headers = Vec::new();
        if let Some(range) = range {
            if !range.starts_with("bytes=") || range.contains(',') {
                return AssetResponse::error(416, "资源范围无效。");
            }
            headers.push(("range".into(), range.to_owned()));
            if let Some(tag) = tag {
                headers.push(("if-match".into(), tag));
            }
        }
        match crate::commands::fetch_authenticated_asset(state, method, &path, &headers).await {
            Ok(response) => media_response(response),
            Err(_) => AssetResponse::error(403, "无法读取媒体资源。"),
        }
    } else {
        serve(state, uri).await
    };
    if head {
        response.body.clear();
    }
    response
}

fn media_response(response: crate::api::ApiResponse) -> AssetResponse {
    if response.status == 416 {
        let mut error = AssetResponse::error(416, "资源范围无效。");
        if let Some(range) = response.header("content-range") {
            error.headers.push(("content-range".into(), range.into()));
        }
        return error;
    }
    if !matches!(response.status, 200 | 206) {
        return AssetResponse::error(response.status, "无法读取媒体资源。");
    }
    let content_type = response
        .header("content-type")
        .unwrap_or_default()
        .to_owned();
    if !matches!(
        content_type.split(';').next(),
        Some("video/mp4" | "audio/mpeg" | "audio/mp4")
    ) {
        return AssetResponse::error(415, "不支持直接展示此类型资源。");
    }
    let mut headers = vec![("accept-ranges".into(), "bytes".into())];
    for name in ["content-range", "content-length", "etag"] {
        if let Some(value) = response.header(name) {
            headers.push((name.into(), value.into()));
        }
    }
    AssetResponse {
        status: response.status,
        content_type,
        body: response.body,
        cache_control: "no-store".into(),
        csp: PROTOCOL_CSP.into(),
        headers,
    }
}

fn range_bounds(range: &str, length: usize) -> Option<(usize, usize)> {
    let (start, end) = range.strip_prefix("bytes=")?.split_once('-')?;
    let last = length.checked_sub(1)?;
    if start.is_empty() {
        let suffix: usize = end.parse().ok()?;
        return (suffix > 0).then_some((length.saturating_sub(suffix), last));
    }
    let start: usize = start.parse().ok()?;
    let end = if end.is_empty() {
        last
    } else {
        last.min(end.parse().ok()?)
    };
    (start <= end).then_some((start, end))
}

pub(crate) fn apply_cached_range(
    response: &mut crate::api::ApiResponse,
    headers: &[(String, String)],
) {
    let Some((_, range)) = headers.iter().find(|(name, _)| name == "range") else {
        return;
    };
    let length = response.body.len();
    if headers
        .iter()
        .any(|(name, tag)| name == "if-match" && response.header("etag") != Some(tag))
    {
        response.status = 412;
        response.body.clear();
    } else if let Some((start, end)) = range_bounds(range, length) {
        response.status = 206;
        response.body.truncate(end + 1);
        response.body.drain(..start);
        response.headers.insert(
            "content-range".into(),
            format!("bytes {start}-{end}/{length}"),
        );
    } else {
        response.status = 416;
        response.body.clear();
        response
            .headers
            .insert("content-range".into(), format!("bytes */{length}"));
    }
    response
        .headers
        .insert("accept-ranges".into(), "bytes".into());
    response
        .headers
        .insert("content-length".into(), response.body.len().to_string());
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{blob_store::BlobStore, db};
    use sha2::{Digest, Sha256};

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|b| format!("{b:02x}")).collect()
    }

    fn session_with_nodes() -> (tempfile::TempDir, Session) {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        connection
            .execute(
                "INSERT INTO workspaces (id,name,kind,role,sync_mode,local_state,last_verified_at)
                 VALUES ('w1','个人空间',0,3,'full','synced',?1)",
                params![crate::sync::now_seconds_public()],
            )
            .unwrap();
        for (id, parent, name, kind) in [
            ("root", None::<&str>, "", 0),
            ("folder", Some("root"), "docs", 0),
            ("doc", Some("folder"), "a.md", 1),
            ("img", Some("folder"), "a.png", 3),
        ] {
            connection
                .execute(
                    "INSERT INTO nodes (id,workspace_id,parent_id,name,normalized_name,kind)
                     VALUES (?1,'w1',?2,?3,?4,?5)",
                    params![id, parent, name, path_rules::normalize_name(name), kind],
                )
                .unwrap();
        }
        let image = b"\x89PNG fake";
        let image_hash = hex(&Sha256::digest(image));
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        store.put(image, false).unwrap();
        connection
            .execute(
                "INSERT INTO revisions (id,node_id,workspace_id,sha256,length,content_type,created_at)
                 VALUES ('rimg','img','w1',?1,9,'image/png','1')",
                params![image_hash],
            )
            .unwrap();
        connection
            .execute(
                "UPDATE nodes SET current_revision_id='rimg' WHERE id='img'",
                [],
            )
            .unwrap();
        let session = Session {
            user_id: "u1".into(),
            display_name: "测试".into(),
            connection,
            store,
        };
        (dir, session)
    }

    #[test]
    fn media_routes_only_map_uuid_content_and_preserve_safe_range_headers() {
        let id = "00000000-0000-4000-8000-000000000001";
        let path = format!("cairn-asset://localhost/media/{id}/current/{id}");
        assert_eq!(
            media_path(&path).unwrap().0,
            format!("/v1/workspaces/{id}/files/nodes/{id}/content")
        );
        for attack in [
            format!("https://example.test/media/{id}/current/{id}"),
            format!("cairn-asset://localhost/media/{id}/current/%2e%2e"),
            format!("cairn-asset://localhost/media/{id}/connect/{id}"),
            format!("{path}?url=https://example.test"),
        ] {
            assert!(media_path(&attack).is_none());
        }
        let mut response = crate::api::ApiResponse {
            status: 200,
            headers: std::collections::HashMap::from([(
                "content-type".into(),
                "audio/mpeg".into(),
            )]),
            body: vec![1; 256],
        };
        apply_cached_range(&mut response, &[("range".into(), "bytes=0-127".into())]);
        let part = media_response(response).into_http();
        assert_eq!(part.status(), 206);
        assert_eq!(part.body().len(), 128);
        assert_eq!(part.headers()["content-range"], "bytes 0-127/256");
        assert_eq!(part.headers()["accept-ranges"], "bytes");
        assert_eq!(part.headers()["content-type"], "audio/mpeg");
        assert_eq!(part.headers()["x-content-type-options"], "nosniff");
        assert!(part.headers()["content-security-policy"]
            .to_str()
            .unwrap()
            .contains("sandbox"));
    }

    #[test]
    fn parses_both_platform_forms() {
        let mac = parse_asset_uri("cairn-asset://ws/w1/node/img").unwrap();
        assert_eq!(mac.workspace_id, "w1");
        assert_eq!(mac.node_id, "img");
        assert!(mac.relative.is_empty());

        let windows =
            parse_asset_uri("http://cairn-asset.localhost/ws/w1/node/doc/images/a.png?v=1")
                .unwrap();
        assert_eq!(windows.relative, vec!["images", "a.png"]);

        let localhost = parse_asset_uri("cairn-asset://localhost/ws/w1/node/doc/x.png").unwrap();
        assert_eq!(localhost.relative, vec!["x.png"]);
    }

    #[test]
    fn rejects_traversal_and_malformed_requests() {
        for bad in [
            "cairn-asset://ws/w1/node/doc/../secret",
            "cairn-asset://ws/w1/node/doc/%2e%2e/secret",
            "cairn-asset://ws/w1/node/doc/a%5c..%5csecret",
            "cairn-asset://ws/w1/node/doc/a%2",
            "cairn-asset://ws/../node/doc",
            "cairn-asset://ws/w1/file/doc",
            "cairn-asset://ws/w1/node/",
            "cairn-asset://evil/w1/node/doc",
        ] {
            assert!(parse_asset_uri(bad).is_none(), "{bad}");
        }
    }

    #[test]
    fn serves_node_and_relative_image() {
        let (_dir, session) = session_with_nodes();
        let img = parse_asset_uri("cairn-asset://ws/w1/node/img").unwrap();
        let response = respond(&session, &img, 7);
        assert_eq!(response.status, 200);
        assert_eq!(response.content_type, "image/png");
        assert_eq!(response.body, b"\x89PNG fake");
        assert_eq!(response.cache_control, "no-store");
        assert!(response.csp.contains("sandbox"));
        assert!(response.csp.contains("script-src 'none'"));

        let relative = parse_asset_uri("cairn-asset://ws/w1/node/doc/a.png").unwrap();
        let response = respond(&session, &relative, 7);
        assert_eq!(response.status, 200);
        assert_eq!(response.body, b"\x89PNG fake");
    }

    #[test]
    fn expired_lease_blocks_cached_assets() {
        let (_dir, session) = session_with_nodes();
        session
            .connection
            .execute("UPDATE workspaces SET last_verified_at='1'", [])
            .unwrap();
        let img = parse_asset_uri("cairn-asset://ws/w1/node/img").unwrap();
        assert_eq!(respond(&session, &img, 7).status, 403);
        assert_eq!(respond(&session, &img, 0).status, 403);
    }

    #[test]
    fn unknown_or_uncached_assets_are_not_found() {
        let (_dir, session) = session_with_nodes();
        let missing = parse_asset_uri("cairn-asset://ws/w1/node/doc/missing.png").unwrap();
        assert_eq!(respond(&session, &missing, 7).status, 404);
        let other_workspace = parse_asset_uri("cairn-asset://ws/w2/node/img").unwrap();
        assert_eq!(respond(&session, &other_workspace, 7).status, 404);
        // 文档本身没有 revision 时不能冒充资源。
        let doc = parse_asset_uri("cairn-asset://ws/w1/node/doc").unwrap();
        assert_eq!(respond(&session, &doc, 7).status, 404);
    }

    #[test]
    fn blocks_active_html_and_svg_content_types() {
        let (_dir, session) = session_with_nodes();
        session
            .connection
            .execute(
                "UPDATE revisions SET content_type='text/html' WHERE id='rimg'",
                [],
            )
            .unwrap();
        let img = parse_asset_uri("cairn-asset://ws/w1/node/img").unwrap();
        assert_eq!(respond(&session, &img, 7).status, 415);

        session
            .connection
            .execute(
                "UPDATE revisions SET content_type='image/svg+xml' WHERE id='rimg'",
                [],
            )
            .unwrap();
        assert_eq!(respond(&session, &img, 7).status, 415);
    }
}
