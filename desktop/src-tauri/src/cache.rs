use crate::{
    api::ApiResponse,
    blob_store::BlobStore,
    error::Result,
    protocol::{percent_decode, resolve_by_path},
    sync,
};
use rusqlite::{params, Connection, OptionalExtension};
use serde_json::{json, Value};
use std::collections::HashMap;

/// 离线读取（§4.2、§7.1）：网络不可用时，用本地 SQLite 与 Blob 仓回答同一批
/// `GET /v1/...` 请求，界面无需感知差异。只做只读，写入仍必须联网。
pub struct CacheUser<'a> {
    pub id: &'a str,
    pub display_name: &'a str,
}

fn headers(content_type: &str) -> HashMap<String, String> {
    HashMap::from([
        ("content-type".to_string(), content_type.to_string()),
        ("cache-control".to_string(), "no-store".to_string()),
    ])
}

fn json_response(value: &Value) -> Result<ApiResponse> {
    let body = serde_json::to_vec(value)?;
    let mut map = headers("application/json; charset=utf-8");
    map.insert("content-length".into(), body.len().to_string());
    Ok(ApiResponse {
        status: 200,
        headers: map,
        body,
    })
}

fn content_response(content_type: &str, etag: String, body: Vec<u8>, node_id: &str) -> ApiResponse {
    let mut map = headers(content_type);
    map.insert("etag".into(), etag);
    map.insert("content-length".into(), body.len().to_string());
    map.insert("x-content-type-options".into(), "nosniff".into());
    // 与服务端一致：缓存响应也要绑定节点的真实身份（本地新节点没有 server_id 时用本地 id），
    // 否则路径被复用后前端无法察觉正文/ETag 属于另一个节点（SOL-R3-04）。
    map.insert("x-cairn-node-id".into(), node_id.to_string());
    ApiResponse {
        status: 200,
        headers: map,
        body,
    }
}

/// 缓存响应的节点身份：优先服务端 ID，未同步的本地节点退回本地 ID。
fn node_identity(connection: &Connection, node_id: &str) -> Result<String> {
    let identity: Option<String> = connection
        .query_row(
            "SELECT COALESCE(server_id, id) FROM nodes WHERE id=?1",
            params![node_id],
            |row| row.get(0),
        )
        .optional()?;
    Ok(identity.unwrap_or_else(|| node_id.to_string()))
}

fn tags(raw: &str) -> Vec<String> {
    serde_json::from_str::<Vec<String>>(raw).unwrap_or_default()
}

fn query_value<'a>(query: &'a str, name: &str) -> Option<&'a str> {
    query.split('&').find_map(|pair| {
        let (key, value) = pair.split_once('=')?;
        (key == name).then_some(value)
    })
}

fn root_node(connection: &Connection, workspace_id: &str) -> Result<Option<String>> {
    connection
        .query_row(
            "SELECT id FROM nodes WHERE workspace_id=?1 AND parent_id IS NULL
                 AND name='' AND deleted_at IS NULL",
            params![workspace_id],
            |row| row.get(0),
        )
        .optional()
        .map_err(Into::into)
}

fn workspaces(connection: &Connection, lease_days: u64) -> Result<Value> {
    let mut statement = connection.prepare(
        "SELECT id, name, description, tags, kind, role, is_public, metadata_version
         FROM workspaces ORDER BY name",
    )?;
    let rows = statement.query_map([], |row| {
        Ok((
            row.get::<_, String>(0)?,
            json!({
                "id": row.get::<_, String>(0)?,
                "name": row.get::<_, String>(1)?,
                "description": row.get::<_, String>(2)?,
                "tags": tags(&row.get::<_, String>(3)?),
                "kind": row.get::<_, i64>(4)?,
                "role": row.get::<_, i64>(5)?,
                "isPublic": row.get::<_, i64>(6)? == 1,
                "metadataVersion": row.get::<_, i64>(7)?,
            }),
        ))
    })?;
    let all = rows.collect::<std::result::Result<Vec<_>, _>>()?;
    // 租约过期或权限已撤销的空间不出现在离线列表里（§7.5）。
    let readable = sync::offline_readable(connection, lease_days)?;
    let items = all
        .into_iter()
        .filter(|(id, _)| readable.contains(id))
        .map(|(_, value)| value)
        .collect::<Vec<_>>();
    Ok(Value::Array(items))
}

pub fn workspaces_response(
    connection: &Connection,
    user: &CacheUser<'_>,
    default_id: &str,
    lease_days: u64,
) -> Result<Option<ApiResponse>> {
    let mut list = workspaces(connection, lease_days)?;
    let entries = list.as_array_mut().expect("workspace list");
    if entries.is_empty() {
        return Ok(None);
    }
    let default = entries
        .iter()
        .find(|workspace| workspace["id"] == default_id)
        .unwrap_or(&entries[0])["id"]
        .clone();
    for item in entries {
        item["ownerUserId"] = json!(user.id);
    }
    Ok(Some(json_response(
        &json!({ "workspaces": list, "defaultWorkspaceId": default }),
    )?))
}

fn me(connection: &Connection, user: &CacheUser<'_>) -> Result<Value> {
    let personal: Option<String> = connection
        .query_row(
            "SELECT id FROM workspaces WHERE kind=0 LIMIT 1",
            [],
            |row| row.get(0),
        )
        .optional()?;
    Ok(json!({
        "id": user.id,
        "email": "",
        "displayName": user.display_name,
        // 离线不缓存管理身份与邮箱：宁可少显示管理入口，也不能凭空提权。
        "isPlatformAdmin": false,
        "personalWorkspaceId": personal.unwrap_or_default(),
    }))
}

fn tree(
    connection: &Connection,
    workspace_id: &str,
    parent_id: Option<&str>,
) -> Result<Option<Value>> {
    let parent = match parent_id {
        Some(value) => connection
            .query_row(
                "SELECT id FROM nodes WHERE id=?1 AND workspace_id=?2 AND kind <> 3
                     AND deleted_at IS NULL",
                params![value, workspace_id],
                |row| row.get::<_, String>(0),
            )
            .optional()?,
        None => root_node(connection, workspace_id)?,
    };
    let Some(parent) = parent else {
        return Ok(None);
    };
    let mut statement = connection.prepare(
        "SELECT id, name, kind, description, tags, tree_version, current_revision_id,
                EXISTS (SELECT 1 FROM nodes child WHERE child.parent_id = nodes.id
                        AND child.deleted_at IS NULL) AS has_children
         FROM nodes WHERE workspace_id=?1 AND parent_id=?2 AND deleted_at IS NULL
         ORDER BY sort_order, name",
    )?;
    let rows = statement.query_map(params![workspace_id, parent], |row| {
        Ok(json!({
            "id": row.get::<_, String>(0)?,
            "name": row.get::<_, String>(1)?,
            "kind": row.get::<_, i64>(2)?,
            "description": row.get::<_, String>(3)?,
            "tags": tags(&row.get::<_, String>(4)?),
            "treeVersion": row.get::<_, i64>(5)?,
            "currentRevisionId": row.get::<_, Option<String>>(6)?,
            "hasChildren": row.get::<_, i64>(7)? == 1,
        }))
    })?;
    let nodes = rows.collect::<std::result::Result<Vec<_>, _>>()?;
    Ok(Some(json!({ "parentId": parent, "nodes": nodes })))
}

fn node(connection: &Connection, workspace_id: &str, node_id: &str) -> Result<Option<Value>> {
    let mut statement = connection.prepare(
        "SELECT id, parent_id, name, kind, description, tags, tree_version, current_revision_id
         FROM nodes WHERE id=?1 AND workspace_id=?2 AND parent_id IS NOT NULL AND deleted_at IS NULL",
    )?;
    let row = statement
        .query_row(params![node_id, workspace_id], |row| {
            Ok(json!({
                "id": row.get::<_, String>(0)?,
                "parentId": row.get::<_, String>(1)?,
                "name": row.get::<_, String>(2)?,
                "kind": row.get::<_, i64>(3)?,
                "description": row.get::<_, String>(4)?,
                "tags": tags(&row.get::<_, String>(5)?),
                "treeVersion": row.get::<_, i64>(6)?,
                "currentRevisionId": row.get::<_, Option<String>>(7)?,
            }))
        })
        .optional()?;
    let mut row = row;
    if let Some(ref mut value) = row {
        value["path"] = json!(crate::outbox::node_path(connection, node_id)?.join("/"));
    }
    Ok(row)
}

fn content(
    connection: &Connection,
    store: &BlobStore,
    workspace_id: &str,
    segments: &[String],
) -> Result<Option<ApiResponse>> {
    let Some(node_id) = resolve_by_path(connection, workspace_id, segments)? else {
        return Ok(None);
    };
    content_by_node(connection, store, workspace_id, &node_id)
}

fn content_by_node(
    connection: &Connection,
    store: &BlobStore,
    workspace: &str,
    node_id: &str,
) -> Result<Option<ApiResponse>> {
    let row: Option<(i64, Option<String>)> = connection
        .query_row(
            "SELECT kind, current_revision_id FROM nodes WHERE id=?1 AND workspace_id=?2 AND deleted_at IS NULL",
            params![node_id, workspace],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()?;
    let Some((kind, Some(revision_id))) = row else {
        return Ok(None);
    };
    if kind == 0 {
        return Ok(None);
    }
    let revision: Option<(String, String)> = connection
        .query_row(
            "SELECT sha256, content_type FROM revisions WHERE id=?1",
            params![revision_id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()?;
    let Some((sha, stored_type)) = revision else {
        return Ok(None);
    };
    let Ok(body) = store.get(&sha) else {
        return Ok(None);
    };
    let _ = connection.execute(
        "UPDATE blobs SET last_access_at=?2 WHERE sha256=?1",
        params![sha, sync::now_seconds_public()],
    );
    // 与服务端一致：文本一律按 text/plain 返回，图片保留原始类型。
    let content_type = if kind >= 3 {
        stored_type
    } else {
        "text/plain; charset=utf-8".to_string()
    };
    Ok(Some(content_response(
        &content_type,
        format!("\"{}\"", revision_id.replace('-', "").to_ascii_lowercase()),
        body,
        &node_identity(connection, node_id)?,
    )))
}

/// 命中返回本地响应，未命中返回 `None` 交由网络请求处理。
/// `lease_days` 来自服务端下发的离线策略：超出租约或已撤销的空间一律不返回
/// 本地内容，避免离线窗口无限延长（§7.5、§10.1）。
pub fn read(
    connection: &Connection,
    store: &BlobStore,
    path: &str,
    user: &CacheUser<'_>,
    lease_days: u64,
) -> Result<Option<ApiResponse>> {
    let (route, query) = path.split_once('?').unwrap_or((path, ""));
    let raw: Vec<&str> = route.split('/').filter(|value| !value.is_empty()).collect();
    let mut segments = Vec::with_capacity(raw.len());
    for value in &raw {
        match percent_decode(value) {
            Some(decoded) => segments.push(decoded),
            None => return Ok(None),
        }
    }
    if segments.first().map(String::as_str) != Some("v1") {
        return Ok(None);
    }
    let parts: Vec<&str> = segments.iter().map(String::as_str).collect();
    // 工作空间级请求先过租约与撤销状态；`/v1/auth/me` 只是身份信息，不涉内容。
    if parts.get(1) == Some(&"workspaces") {
        if let Some(workspace) = parts.get(2) {
            if !sync::offline_readable_workspace(connection, workspace, lease_days)? {
                return Ok(None);
            }
        }
    }
    match parts.as_slice() {
        ["v1", "auth", "me"] => Ok(Some(json_response(&me(connection, user)?)?)),
        ["v1", "workspaces"] => Ok(Some(json_response(&workspaces(connection, lease_days)?)?)),
        ["v1", "workspaces", workspace, "files", "tree"] => {
            let parent = query_value(query, "parentId").filter(|value| !value.is_empty());
            match tree(connection, workspace, parent)? {
                Some(value) => Ok(Some(json_response(&value)?)),
                None => Ok(None),
            }
        }
        ["v1", "workspaces", workspace, "files", "nodes", node_id, "content"] => {
            content_by_node(connection, store, workspace, node_id)
        }
        ["v1", "workspaces", workspace, "revisions", revision_id, "content"] => {
            let meta = connection.query_row(
                "SELECT sha256, content_type, node_id FROM revisions WHERE id=?1 AND workspace_id=?2",
                params![revision_id, workspace], |row| Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?, row.get::<_, String>(2)?)),
            ).optional()?;
            let Some((sha, content_type, node)) = meta else {
                return Ok(None);
            };
            let Ok(bytes) = store.get(&sha) else {
                return Ok(None);
            };
            Ok(Some(content_response(
                &content_type,
                format!("\"{}\"", revision_id.replace('-', "")),
                bytes,
                &node_identity(connection, &node)?,
            )))
        }
        ["v1", "workspaces", workspace, "files", "nodes", node_id] => {
            match node(connection, workspace, node_id)? {
                Some(value) => {
                    let mut response = json_response(&value)?;
                    response.headers.insert(
                        "x-cairn-node-id".into(),
                        node_identity(connection, node_id)?,
                    );
                    Ok(Some(response))
                }
                None => Ok(None),
            }
        }
        ["v1", "workspaces", workspace, "files", rest @ ..] if !rest.is_empty() => {
            let path_segments: Vec<String> =
                rest.iter().map(|value| (*value).to_string()).collect();
            content(connection, store, workspace, &path_segments)
        }
        _ => Ok(None),
    }
}

/// 供离线写入复用：把路径段解析成节点 ID（从工作空间隐式根节点开始）。
pub fn resolve_path_node(
    connection: &Connection,
    workspace_id: &str,
    segments: &[String],
) -> Result<Option<String>> {
    resolve_by_path(connection, workspace_id, segments)
}

pub(crate) fn record_document_write(
    connection: &mut Connection,
    store: &BlobStore,
    workspace: &str,
    segments: &[String],
    response: &ApiResponse,
    bytes: &[u8],
    lease_days: u64,
) -> Result<()> {
    let Some((name, ancestors)) = segments.split_last() else {
        return Ok(());
    };
    let (kind, mime) = match name
        .rsplit_once('.')
        .map(|(_, ext)| ext.to_ascii_lowercase())
        .as_deref()
    {
        Some("md") => (1, "text/markdown"),
        Some("html") => (2, "text/html"),
        _ => return Ok(()),
    };
    if !sync::offline_readable_workspace(connection, workspace, lease_days)? {
        return Ok(());
    }
    let result: Value = serde_json::from_slice(&response.body)?;
    // An idempotent create may return a newer revision whose bytes differ from this request.
    if result["modifiedSinceCreation"].as_bool() == Some(true) {
        return Ok(());
    }
    let (Some(node), Some(revision)) = (result["id"].as_str(), result["revisionId"].as_str())
    else {
        return Err(crate::error::AppError::Api(
            "服务器未返回保存后的文档标识。".into(),
        ));
    };
    if sync::has_pending_ops(connection, node)? {
        return Ok(());
    }
    let Some(parent) = resolve_by_path(connection, workspace, ancestors)? else {
        return Ok(());
    };
    if result["parentId"].as_str().is_some_and(|id| id != parent) {
        return Ok(());
    }
    if let Some(path_node) = resolve_by_path(connection, workspace, segments)? {
        if path_node != node {
            return Ok(());
        }
    }
    let tx = connection.transaction()?;
    store_document_revision(&tx, store, workspace, node, revision, mime, bytes)?;
    tx.execute(
        "INSERT INTO nodes (id,server_id,workspace_id,parent_id,name,normalized_name,kind,
             tree_version,sort_order,server_revision_id,current_revision_id)
         VALUES (?1,?1,?2,?3,?4,?5,?6,COALESCE(?7,0),COALESCE(?8,0),?9,?9)
         ON CONFLICT(id) DO UPDATE SET server_id=excluded.server_id,
             server_revision_id=excluded.server_revision_id, current_revision_id=excluded.current_revision_id,
             tree_version=COALESCE(?7,nodes.tree_version), sort_order=COALESCE(?8,nodes.sort_order)
         WHERE nodes.workspace_id=excluded.workspace_id AND nodes.deleted_at IS NULL",
        params![node, workspace, parent, name, crate::path_rules::normalize_name(name), kind,
            result["treeVersion"].as_i64(), result["sortOrder"].as_i64(), revision],
    )?;
    sync::reindex_node(&tx, store, node)?;
    tx.commit()?;
    Ok(())
}

pub(crate) fn store_document_revision(
    tx: &rusqlite::Transaction<'_>,
    store: &BlobStore,
    workspace: &str,
    node: &str,
    revision: &str,
    mime: &str,
    bytes: &[u8],
) -> Result<()> {
    let meta = store.put(bytes, true)?;
    let now = sync::now_seconds_public();
    tx.execute(
        "INSERT INTO blobs (sha256,size,compression,encryption,created_at)
         VALUES (?1,?2,?3,?4,?5)
         ON CONFLICT(sha256) DO UPDATE SET size=excluded.size,
            compression=excluded.compression, encryption=excluded.encryption",
        params![
            meta.sha256,
            meta.size,
            meta.compression,
            meta.encryption,
            now
        ],
    )?;
    tx.execute(
        "INSERT INTO revisions (id,node_id,workspace_id,sha256,length,content_type,created_at,source)
         VALUES (?1,?2,?3,?4,?5,?6,?7,'server')
         ON CONFLICT(id) DO NOTHING",
        params![revision, node, workspace, meta.sha256, meta.size, mime, now],
    )?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::db;
    use sha2::{Digest, Sha256};

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|b| format!("{b:02x}")).collect()
    }

    struct Fixture {
        _dir: tempfile::TempDir,
        connection: Connection,
        store: BlobStore,
    }

    fn fixture() -> Fixture {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        connection
            .execute(
                "INSERT INTO workspaces (id,name,kind,role,sync_mode,local_state,metadata_version,
                     last_verified_at)
                 VALUES ('w1','个人空间',0,3,'full','synced',4,?1)",
                params![crate::sync::now_seconds_public()],
            )
            .unwrap();
        for (id, parent, name, kind) in [
            ("root", None::<&str>, "", 0),
            ("folder", Some("root"), "docs", 0),
            ("doc", Some("folder"), "a.md", 1),
        ] {
            connection
                .execute(
                    "INSERT INTO nodes (id,workspace_id,parent_id,name,normalized_name,kind,tree_version)
                     VALUES (?1,'w1',?2,?3,?4,?5,2)",
                    params![id, parent, name, crate::path_rules::normalize_name(name), kind],
                )
                .unwrap();
        }
        let body = b"# \xe7\xa6\xbb\xe7\xba\xbf";
        let hash = hex(&Sha256::digest(body));
        store.put(body, true).unwrap();
        connection
            .execute(
                "INSERT INTO revisions (id,node_id,workspace_id,sha256,length,content_type,created_at)
                 VALUES ('11111111-2222-3333-4444-555555555555','doc','w1',?1,5,'text/markdown','1')",
                params![hash],
            )
            .unwrap();
        connection
            .execute("UPDATE nodes SET current_revision_id='11111111-2222-3333-4444-555555555555' WHERE id='doc'", [])
            .unwrap();
        Fixture {
            _dir: dir,
            connection,
            store,
        }
    }

    fn user() -> CacheUser<'static> {
        CacheUser {
            id: "u1",
            display_name: "测试用户",
        }
    }

    /// 离线策略默认 7 天租约（§14）。
    const LEASE_DAYS: u64 = 7;

    #[test]
    fn recording_online_success_preserves_an_unacknowledged_local_revision() {
        let mut fixture = fixture();
        let draft = b"Pending local draft";
        crate::outbox::OutboxEngine::new(&mut fixture.connection, &fixture.store)
            .save_file("w1", Some("doc"), None, "a.md", 1, draft)
            .unwrap();
        let response = ApiResponse {
            status: 200,
            headers: HashMap::new(),
            body: br#"{"id":"doc","revisionId":"online"}"#.to_vec(),
        };
        record_document_write(
            &mut fixture.connection,
            &fixture.store,
            "w1",
            &["docs".into(), "a.md".into()],
            &response,
            b"Different online bytes",
            LEASE_DAYS,
        )
        .unwrap();
        let (source, hash): (String, String) = fixture.connection.query_row(
            "SELECT r.source,r.sha256 FROM nodes n JOIN revisions r ON n.current_revision_id=r.id WHERE n.id='doc'",
            [], |row| Ok((row.get(0)?, row.get(1)?)),
        ).unwrap();
        assert_eq!(source, "local");
        assert_eq!(fixture.store.get(&hash).unwrap(), draft);
        assert_eq!(
            crate::outbox::OutboxEngine::new(&mut fixture.connection, &fixture.store)
                .pending("w1")
                .unwrap()
                .len(),
            1
        );
    }

    #[test]
    fn lists_workspaces_and_root_children() {
        let fixture = fixture();
        let result = read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .unwrap();
        let value: Value = serde_json::from_slice(&result.body).unwrap();
        assert_eq!(value[0]["name"], "个人空间");
        assert_eq!(value[0]["isPublic"], false);

        let tree = read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces/w1/files/tree",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .unwrap();
        let value: Value = serde_json::from_slice(&tree.body).unwrap();
        assert_eq!(value["parentId"], "root");
        assert_eq!(value["nodes"][0]["name"], "docs");
        assert_eq!(value["nodes"][0]["hasChildren"], true);
    }

    #[test]
    fn expired_lease_hides_cached_content() {
        let fixture = fixture();
        // 租约过期（last_verified_at 早于 TTL）后，缓存内容不得再离线可读（§7.5）。
        fixture
            .connection
            .execute("UPDATE workspaces SET last_verified_at='1'", [])
            .unwrap();
        for path in [
            "/v1/workspaces/w1/files/tree",
            "/v1/workspaces/w1/files/docs/a.md",
            "/v1/workspaces/w1/files/nodes/doc",
        ] {
            assert!(
                read(
                    &fixture.connection,
                    &fixture.store,
                    path,
                    &user(),
                    LEASE_DAYS
                )
                .unwrap()
                .is_none(),
                "{path}"
            );
        }
        // 空间列表仍然返回 200，但不再列出不可离线读的空间。
        let list = read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .unwrap();
        let value: Value = serde_json::from_slice(&list.body).unwrap();
        assert_eq!(value, serde_json::json!([]));
        // 身份信息与内容无关，仍可离线读取。
        assert!(read(
            &fixture.connection,
            &fixture.store,
            "/v1/auth/me",
            &user(),
            LEASE_DAYS
        )
        .unwrap()
        .is_some());
        // 租约 0 表示禁止离线读取。
        assert!(read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces/w1/files/docs/a.md",
            &user(),
            0
        )
        .unwrap()
        .is_none());
    }

    #[test]
    fn revoked_workspace_is_hidden_even_within_lease() {
        let fixture = fixture();
        fixture
            .connection
            .execute("UPDATE workspaces SET local_state='revoked'", [])
            .unwrap();
        assert!(read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces/w1/files/docs/a.md",
            &user(),
            LEASE_DAYS
        )
        .unwrap()
        .is_none());
    }

    #[test]
    fn serves_node_detail_and_content() {
        let fixture = fixture();
        let detail = read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces/w1/files/nodes/doc",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .unwrap();
        let value: Value = serde_json::from_slice(&detail.body).unwrap();
        assert_eq!(value["name"], "a.md");
        assert_eq!(value["parentId"], "folder");
        assert_eq!(
            detail.header("x-cairn-node-id"),
            Some("doc"),
            "缓存的节点详情必须带上解析后的节点身份"
        );

        let content = read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces/w1/files/docs/a.md",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .unwrap();
        assert_eq!(content.status, 200);
        assert_eq!(
            content.header("content-type"),
            Some("text/plain; charset=utf-8")
        );
        assert_eq!(
            content.header("etag"),
            Some("\"11111111222233334444555555555555\"")
        );
        assert_eq!(
            content.header("x-cairn-node-id"),
            Some("doc"),
            "缓存的正文响应必须绑定节点身份（GET/HEAD 共用同一读取路径）"
        );
        assert_eq!(content.body, b"# \xe7\xa6\xbb\xe7\xba\xbf");
    }

    #[test]
    fn cached_content_stamps_server_identity_and_pending_local_revision() {
        let fixture = fixture();
        // 同步过的节点带 server_id：响应头必须用服务端身份，前端才能与深链 Node ID 对齐。
        fixture
            .connection
            .execute("UPDATE nodes SET server_id='server-doc' WHERE id='doc'", [])
            .unwrap();
        let content = read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces/w1/files/docs/a.md",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .unwrap();
        assert_eq!(content.header("x-cairn-node-id"), Some("server-doc"));
        assert_eq!(
            content.header("etag"),
            Some("\"11111111222233334444555555555555\""),
            "本地 pending revision 的 ETag 仍然保留"
        );

        // 未同步的本地新节点没有 server_id：退回本地 ID，但绝不省略身份。
        fixture
            .connection
            .execute(
                "INSERT INTO nodes (id,workspace_id,parent_id,name,normalized_name,kind)
                 VALUES ('local-new','w1','folder','b.md','B.MD',1)",
                [],
            )
            .unwrap();
        let revision = "22222222-3333-4444-5555-666666666666";
        let body = b"# local";
        let hash = hex(&Sha256::digest(body));
        fixture.store.put(body, true).unwrap();
        fixture
            .connection
            .execute(
                "INSERT INTO revisions (id,node_id,workspace_id,sha256,length,content_type,created_at,source)
                 VALUES (?1,'local-new','w1',?2,7,'text/markdown','2','local')",
                params![revision, hash],
            )
            .unwrap();
        fixture
            .connection
            .execute(
                "UPDATE nodes SET current_revision_id=?1 WHERE id='local-new'",
                params![revision],
            )
            .unwrap();
        let local = read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces/w1/files/docs/b.md",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .unwrap();
        assert_eq!(local.header("x-cairn-node-id"), Some("local-new"));
        assert_eq!(
            local.header("etag"),
            Some("\"22222222333344445555666666666666\"")
        );
    }

    #[test]
    fn unknown_or_root_nodes_are_not_served() {
        let fixture = fixture();
        assert!(read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces/w1/files/nodes/root",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .is_none());
        assert!(read(
            &fixture.connection,
            &fixture.store,
            "/v1/workspaces/w2/files/docs/a.md",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .is_none());
        assert!(read(
            &fixture.connection,
            &fixture.store,
            "/connect/token",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .is_none());
    }

    #[test]
    fn me_reports_local_identity_without_admin_claims() {
        let fixture = fixture();
        let result = read(
            &fixture.connection,
            &fixture.store,
            "/v1/auth/me",
            &user(),
            LEASE_DAYS,
        )
        .unwrap()
        .unwrap();
        let value: Value = serde_json::from_slice(&result.body).unwrap();
        assert_eq!(value["displayName"], "测试用户");
        assert_eq!(value["isPlatformAdmin"], false);
        assert_eq!(value["personalWorkspaceId"], "w1");
    }
}
