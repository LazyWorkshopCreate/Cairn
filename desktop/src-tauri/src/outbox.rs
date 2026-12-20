use crate::{
    api::ApiClient,
    blob_store::BlobStore,
    config::to_hex,
    error::{AppError, Result},
    index_text, path_rules,
};
use reqwest::Method;
use rusqlite::{params, Connection, OptionalExtension};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::collections::HashSet;

const MAX_TEXT_BYTES: usize = 2 * 1024 * 1024;
const MAX_IMAGE_BYTES: usize = 10 * 1024 * 1024;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OutboxOp {
    pub op_id: String,
    pub seq: i64,
    pub workspace_id: String,
    pub op_type: String,
    pub node_id: Option<String>,
    pub base_revision_id: Option<String>,
    pub base_tree_version: Option<i64>,
    pub payload_sha256: Option<String>,
    pub payload_json: String,
    pub depends_on: Option<String>,
    pub state: String,
    pub attempts: i64,
    pub last_status: Option<i64>,
    pub last_error: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ConflictRecord {
    pub id: String,
    pub workspace_id: String,
    pub node_id: String,
    pub kind: String,
    pub base_revision_id: Option<String>,
    pub local_sha256: Option<String>,
    pub server_revision_id: Option<String>,
    pub resolution: Option<String>,
    /// 冲突节点的当前文件名，供界面生成类型正确、可编辑的副本/改名默认值。
    pub file_name: String,
}

pub(crate) struct SaveConflict {
    pub id: String,
    op_id: String,
    local_revision_id: String,
    pub server_revision_id: Option<String>,
}

pub(crate) fn save_conflict(
    connection: &Connection,
    workspace: &str,
    node: &str,
) -> Result<Option<SaveConflict>> {
    connection.query_row(
        "SELECT c.id, o.op_id, COALESCE(json_extract(o.payload_json,'$.localRevisionId'),
             (SELECT r.id FROM revisions r WHERE r.node_id=n.id AND r.workspace_id=n.workspace_id
                AND r.source='local' AND r.sha256=o.payload_sha256
              ORDER BY r.id=n.current_revision_id DESC, r.created_at DESC, r.id DESC LIMIT 1)),
             c.server_revision_id
           FROM conflicts c
           JOIN outbox o ON o.op_id=c.op_id AND o.node_id=c.node_id AND o.workspace_id=c.workspace_id
           JOIN nodes n ON n.id=c.node_id AND n.workspace_id=c.workspace_id
          WHERE c.workspace_id=?1 AND c.node_id=?2 AND c.kind='content' AND c.resolved_at IS NULL
            AND o.state='conflict' AND o.op_type IN ('update_file','create_file')
            AND n.deleted_at IS NULL AND n.local_state<>'restricted'
          ORDER BY o.seq LIMIT 1",
        params![workspace, node], |row| Ok(SaveConflict {
            id: row.get(0)?,
            op_id: row.get(1)?,
            local_revision_id: row.get(2)?,
            server_revision_id: row.get(3)?,
        }),
    ).optional().map_err(Into::into)
}

impl SaveConflict {
    pub(crate) fn settle(
        &self,
        tx: &rusqlite::Transaction<'_>,
        workspace: &str,
        node: &str,
        revision: &str,
        etag: &str,
        overwrite: bool,
    ) -> Result<()> {
        let now = timestamp();
        tx.execute(
            "UPDATE outbox SET state='done', last_status=200, updated_at=?2 WHERE op_id=?1",
            params![self.op_id, now],
        )?;
        tx.execute(
            "UPDATE conflicts SET resolved_at=?2, resolution=?3 WHERE id=?1",
            params![
                self.id,
                now,
                if overwrite {
                    "keep_local"
                } else {
                    "keep_server"
                }
            ],
        )?;
        tx.execute(
            "INSERT OR REPLACE INTO revision_acknowledgements VALUES (?1,?2,?3,?4,?5)",
            params![workspace, node, self.local_revision_id, revision, etag],
        )?;
        // Later edits keep their bytes and inherit the accepted revision as their replay baseline.
        tx.execute(
            "UPDATE outbox SET base_revision_id=?3, updated_at=?4
              WHERE workspace_id=?1 AND node_id=?2 AND op_type='update_file'
                AND state IN ('pending','retry','auth_required')
                AND seq>(SELECT seq FROM outbox WHERE op_id=?5)",
            params![workspace, node, revision, now, self.op_id],
        )?;
        Ok(())
    }
}

#[derive(Debug, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DrainSummary {
    pub revisions: Vec<crate::events::RevisionSynced>,
    pub succeeded: usize,
    pub conflicts: usize,
    pub retried: usize,
    pub failed: usize,
    pub auth_required: bool,
    /// 因同节点前项未确认或 `depends_on` 未完成而整体推迟的操作数（状态保持不变）。
    pub deferred: usize,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum LocalSaveOutcome {
    Saved { node_id: String },
    CasConflict { current_revision_id: Option<String> },
}

pub fn requeue_auth_required(connection: &Connection) -> Result<usize> {
    let changed = connection.execute(
        "UPDATE outbox SET state='pending', updated_at=?1 WHERE state='auth_required'",
        params![timestamp()],
    )?;
    Ok(changed)
}

fn normalize_revision_token(raw: &str) -> String {
    let trimmed = raw.trim();
    let no_weak = trimmed
        .strip_prefix("W/")
        .or_else(|| trimmed.strip_prefix("w/"))
        .unwrap_or(trimmed)
        .trim();
    no_weak
        .trim_matches('"')
        .replace('-', "")
        .to_ascii_lowercase()
}

pub fn etags_match(expected_header: &str, current_revision_id: Option<&str>) -> bool {
    let Some(current) = current_revision_id
        .map(normalize_revision_token)
        .filter(|value| !value.is_empty())
    else {
        return false;
    };
    expected_header
        .split(',')
        .map(normalize_revision_token)
        .any(|candidate| !candidate.is_empty() && candidate == current)
}

pub fn infer_image_content_type(name: &str, bytes: &[u8]) -> &'static str {
    if bytes.starts_with(b"\x89PNG\r\n\x1a\n") {
        return "image/png";
    }
    if bytes.len() >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF {
        return "image/jpeg";
    }
    if bytes.starts_with(b"GIF87a") || bytes.starts_with(b"GIF89a") {
        return "image/gif";
    }
    if bytes.len() >= 12 && &bytes[..4] == b"RIFF" && &bytes[8..12] == b"WEBP" {
        return "image/webp";
    }
    let ext = name
        .rsplit('.')
        .next()
        .map(|s| s.to_ascii_lowercase())
        .unwrap_or_default();
    match ext.as_str() {
        "png" => "image/png",
        "jpg" | "jpeg" => "image/jpeg",
        "gif" => "image/gif",
        "webp" => "image/webp",
        _ => "application/octet-stream",
    }
}

fn content_type_for_upload(kind: i64, name: &str, bytes: &[u8]) -> String {
    match kind {
        1 => "text/markdown".to_string(),
        2 => "text/html".to_string(),
        3 => infer_image_content_type(name, bytes).to_string(),
        _ => "application/octet-stream".to_string(),
    }
}

fn timestamp() -> String {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
        .to_string()
}

/// 本地写队列与冲突中心（§7.2、§7.3）。所有写操作都在一个 SQLite 事务里
/// 完成「本地 revision + outbox + FTS」，崩溃后 WAL 保证不丢队列。
pub struct OutboxEngine<'a> {
    connection: &'a mut Connection,
    store: &'a BlobStore,
}

impl<'a> OutboxEngine<'a> {
    pub fn new(connection: &'a mut Connection, store: &'a BlobStore) -> Self {
        Self { connection, store }
    }

    pub fn connection(&self) -> &Connection {
        &*self.connection
    }

    fn ensure_writable(&self, workspace_id: &str) -> Result<()> {
        let role: Option<i64> = self
            .connection
            .query_row(
                "SELECT role FROM workspaces WHERE id=?1",
                params![workspace_id],
                |row| row.get(0),
            )
            .optional()?;
        if role.unwrap_or(0) < 2 {
            return Err(AppError::Validation(
                "当前工作空间不可写或尚未同步。".into(),
            ));
        }
        Ok(())
    }

    /// 新建或替换正文。`node_id` 为空表示新建；本地立即生效，联网后由 outbox 写回。
    pub fn save_file(
        &mut self,
        workspace_id: &str,
        node_id: Option<&str>,
        parent_id: Option<&str>,
        name: &str,
        kind: i64,
        bytes: &[u8],
    ) -> Result<String> {
        match self.save_file_with_cas(workspace_id, node_id, parent_id, name, kind, bytes, None)? {
            LocalSaveOutcome::Saved { node_id } => Ok(node_id),
            LocalSaveOutcome::CasConflict { .. } => {
                Err(AppError::Conflict("文件版本冲突。".into()))
            }
        }
    }

    #[expect(
        clippy::too_many_arguments,
        reason = "preserve the public offline file-save API"
    )]
    pub fn save_file_with_cas(
        &mut self,
        workspace_id: &str,
        node_id: Option<&str>,
        parent_id: Option<&str>,
        name: &str,
        kind: i64,
        bytes: &[u8],
        expected_if_match: Option<&str>,
    ) -> Result<LocalSaveOutcome> {
        self.save_file_operation(
            workspace_id,
            node_id,
            parent_id,
            name,
            kind,
            bytes,
            expected_if_match,
            None,
        )
    }

    pub fn create_file_with_id(
        &mut self,
        workspace_id: &str,
        parent_id: &str,
        name: &str,
        kind: i64,
        bytes: &[u8],
        id: uuid::Uuid,
    ) -> Result<String> {
        match self.save_file_operation(
            workspace_id,
            None,
            Some(parent_id),
            name,
            kind,
            bytes,
            None,
            Some(id),
        )? {
            LocalSaveOutcome::Saved { node_id } => Ok(node_id),
            LocalSaveOutcome::CasConflict { .. } => {
                Err(AppError::Conflict("文件版本冲突。".into()))
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn save_file_operation(
        &mut self,
        workspace_id: &str,
        node_id: Option<&str>,
        parent_id: Option<&str>,
        name: &str,
        kind: i64,
        bytes: &[u8],
        expected_if_match: Option<&str>,
        new_id: Option<uuid::Uuid>,
    ) -> Result<LocalSaveOutcome> {
        self.ensure_writable(workspace_id)?;
        if !path_rules::valid_name(name) || !path_rules::valid_name_for_kind(name, kind) {
            return Err(AppError::Validation("文件名或类型不合法。".into()));
        }
        if matches!(kind, 1 | 2) {
            if bytes.len() > MAX_TEXT_BYTES || std::str::from_utf8(bytes).is_err() {
                return Err(AppError::Validation(
                    "文本内容必须为严格 UTF-8 且不超过 2 MB。".into(),
                ));
            }
        } else if kind == 3 {
            if bytes.len() > MAX_IMAGE_BYTES {
                return Err(AppError::Validation("图片不能超过 10 MB。".into()));
            }
        } else {
            return Err(AppError::Validation("不支持的文件类型。".into()));
        }
        if let Some(parent) = parent_id {
            let parent_kind: Option<i64> = self
                .connection
                .query_row(
                    "SELECT kind FROM nodes WHERE id=?1 AND deleted_at IS NULL",
                    params![parent],
                    |row| row.get(0),
                )
                .optional()?;
            if parent_kind.is_some_and(|kind| kind >= 3) {
                return Err(AppError::Validation("父节点不能是图片或附件。".into()));
            }
        }
        let normalized = path_rules::normalize_name(name);
        let id = node_id
            .map(str::to_string)
            .unwrap_or_else(|| new_id.unwrap_or_else(uuid::Uuid::now_v7).to_string());
        let transaction = self
            .connection
            .transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let existing = transaction
            .query_row(
                "SELECT current_revision_id, server_revision_id, tree_version, parent_id, local_state FROM nodes WHERE id=?1 AND deleted_at IS NULL",
                params![id],
                |row| Ok((
                    row.get::<_, Option<String>>(0)?,
                    row.get::<_, Option<String>>(1)?,
                    row.get::<_, Option<i64>>(2)?,
                    row.get::<_, Option<String>>(3)?,
                    row.get::<_, String>(4)?,
                )),
            )
            .optional()?;
        if node_id.is_none() && existing.is_some() {
            return Err(AppError::Conflict("指定文件标识已存在。".into()));
        }
        if node_id.is_some() && existing.is_none() {
            return Err(AppError::Conflict(
                "本地找不到目标文件，请重新同步。".into(),
            ));
        }
        let is_update = existing.is_some();
        let (
            current_revision,
            node_server_revision,
            node_tree_version,
            existing_parent,
            local_state,
        ) = existing.unwrap_or((None, None, None, None, "queued".to_string()));
        if let Some(expected_etag) = expected_if_match {
            if local_state == "conflict" {
                return Ok(LocalSaveOutcome::CasConflict {
                    current_revision_id: current_revision,
                });
            }
            if !etags_match(expected_etag, current_revision.as_deref()) {
                return Ok(LocalSaveOutcome::CasConflict {
                    current_revision_id: current_revision,
                });
            }
        }
        let effective_parent: Option<String> = parent_id.map(str::to_string).or(existing_parent);
        let duplicate: i64 = transaction.query_row(
            "SELECT COUNT(*) FROM nodes WHERE workspace_id=?1 AND parent_id IS ?2
                 AND normalized_name=?3 AND deleted_at IS NULL AND id IS NOT ?4",
            params![workspace_id, effective_parent, normalized, id],
            |row| row.get(0),
        )?;
        if duplicate > 0 {
            return Err(AppError::Conflict("同级已存在同名节点。".into()));
        }
        let hash = to_hex(&Sha256::digest(bytes));
        let meta = self.store.put(bytes, matches!(kind, 1 | 2))?;
        let now = timestamp();
        let revision_id = uuid::Uuid::now_v7().to_string();
        let content_type = content_type_for_upload(kind, name, bytes);
        transaction.execute(
            "INSERT OR REPLACE INTO revisions (id, node_id, workspace_id, sha256, length,
                 content_type, created_at, source) VALUES (?1,?2,?3,?4,?5,?6,?7,'local')",
            params![
                revision_id,
                id,
                workspace_id,
                meta.sha256,
                meta.size,
                content_type,
                now
            ],
        )?;
        transaction.execute(
            "INSERT INTO blobs (sha256, size, compression, encryption, created_at)
             VALUES (?1,?2,?3,?4,?5)
             ON CONFLICT(sha256) DO UPDATE SET size=excluded.size",
            params![
                meta.sha256,
                meta.size,
                meta.compression,
                meta.encryption,
                now
            ],
        )?;
        // 连续离线编辑必须保留最初入队时的基线（包括 auth_required 暂留与清单刷新后），
        // 不能在第二次编辑时读取被服务端新清单覆写过的 nodes.server_revision_id。
        let pending_base: Option<(Option<String>, Option<i64>)> = transaction
            .query_row(
                "SELECT base_revision_id, base_tree_version FROM outbox
                 WHERE workspace_id=?1 AND node_id=?2 AND state IN ('pending','retry','auth_required')
                 ORDER BY seq ASC LIMIT 1",
                params![workspace_id, id],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()?;
        let (base_revision, tree_version) = match pending_base {
            Some(base) => base,
            None => (node_server_revision, node_tree_version),
        };
        let op_type = if is_update {
            "update_file"
        } else {
            "create_file"
        };
        if is_update {
            transaction.execute(
                "UPDATE nodes SET current_revision_id=?2, local_state='queued' WHERE id=?1",
                params![id, revision_id],
            )?;
        } else {
            transaction.execute(
                "INSERT INTO nodes (id, server_id, workspace_id, parent_id, name, normalized_name,
                     kind, description, tags, tree_version, sort_order, server_revision_id,
                     current_revision_id, deleted_at, local_state)
                 VALUES (?1, NULL, ?2, ?3, ?4, ?5, ?6, '', '[]', 0, 0, NULL, ?7, NULL, 'queued')",
                params![
                    id,
                    workspace_id,
                    effective_parent,
                    name,
                    normalized,
                    kind,
                    revision_id
                ],
            )?;
        }
        let payload = json!({
            "name": name,
            "parentId": effective_parent,
            "kind": kind,
            "bodySha256": hash,
            "localRevisionId": revision_id,
            "contentType": content_type,
        });
        enqueue(
            &transaction,
            workspace_id,
            op_type,
            Some(&id),
            base_revision.as_deref(),
            tree_version,
            Some(&meta.sha256),
            &payload.to_string(),
            &now,
        )?;
        let body = index_text::extract_body(bytes, kind, &content_type);
        transaction.execute("DELETE FROM search_fts WHERE node_id=?1", params![id])?;
        transaction.execute(
            "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
             VALUES (?1,?2,?3,'','[]',?4)",
            params![id, workspace_id, name, body],
        )?;
        transaction.commit()?;
        Ok(LocalSaveOutcome::Saved { node_id: id })
    }

    pub fn create_folder(
        &mut self,
        workspace_id: &str,
        parent_id: &str,
        name: &str,
    ) -> Result<String> {
        self.ensure_writable(workspace_id)?;
        if !path_rules::valid_name(name) {
            return Err(AppError::Validation("文件夹名不合法。".into()));
        }
        let id = uuid::Uuid::now_v7().to_string();
        let normalized = path_rules::normalize_name(name);
        let now = timestamp();
        let transaction = self.connection.transaction()?;
        transaction.execute(
            "INSERT INTO nodes (id, server_id, workspace_id, parent_id, name, normalized_name,
                 kind, description, tags, tree_version, sort_order, server_revision_id,
                 current_revision_id, deleted_at, local_state)
             VALUES (?1, NULL, ?2, ?3, ?4, ?5, 0, '', '[]', 0, 0, NULL, NULL, NULL, 'queued')",
            params![id, workspace_id, parent_id, name, normalized],
        )?;
        enqueue(
            &transaction,
            workspace_id,
            "create_folder",
            Some(&id),
            None,
            None,
            None,
            &json!({ "name": name, "parentId": parent_id }).to_string(),
            &now,
        )?;
        transaction.commit()?;
        Ok(id)
    }

    /// 离线删除：先用最后一次清单确认服务端正文未变，否则生成
    /// `local_delete_remote_edit` 冲突（§7.2、§13.2 场景 9）。
    pub fn delete_node(&mut self, workspace_id: &str, node_id: &str) -> Result<()> {
        self.ensure_writable(workspace_id)?;
        let row: Option<(Option<String>, Option<String>, Option<i64>)> = self.connection.query_row(
            "SELECT server_revision_id, current_revision_id, tree_version FROM nodes WHERE id=?1",
            params![node_id],
            |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
        ).optional()?;
        let Some((server_revision, current_revision, tree_version)) = row else {
            return Err(AppError::Validation("节点不存在。".into()));
        };
        if let Some(server) = &server_revision {
            if current_revision.as_deref() != Some(server.as_str()) {
                // 本地已有未同步草稿时不能直接删除，交给冲突中心。
                return Err(AppError::Conflict(
                    "本地存在未同步修改，需先解决冲突。".into(),
                ));
            }
        }
        let now = timestamp();
        let transaction = self.connection.transaction()?;
        transaction.execute(
            "UPDATE nodes SET local_state='queued' WHERE id=?1",
            params![node_id],
        )?;
        let payload = json!({ "nodeId": node_id, "treeVersion": tree_version.unwrap_or(0) });
        enqueue(
            &transaction,
            workspace_id,
            "delete_node",
            Some(node_id),
            server_revision.as_deref(),
            tree_version,
            None,
            &payload.to_string(),
            &now,
        )?;
        transaction.commit()?;
        Ok(())
    }

    pub fn pending(&self, workspace_id: &str) -> Result<Vec<OutboxOp>> {
        let rows = self
            .connection
            .prepare(
                "SELECT op_id, seq, workspace_id, op_type, node_id, base_revision_id,
                          base_tree_version, payload_sha256, payload_json, depends_on, state,
                          attempts, last_status, last_error
                      FROM outbox WHERE workspace_id=?1 AND state IN ('pending','retry')
                      ORDER BY seq",
            )?
            .query_map(params![workspace_id], map_op)?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    pub fn conflicts(&self, workspace_id: &str) -> Result<Vec<ConflictRecord>> {
        let rows = self
            .connection
            .prepare(
                "SELECT c.id, c.workspace_id, c.node_id, c.kind, c.base_revision_id, c.local_sha256,
                          c.server_revision_id, c.resolution, COALESCE(node.name, '')
                      FROM conflicts c LEFT JOIN nodes node ON node.id = c.node_id
                      WHERE c.workspace_id=?1 AND c.resolved_at IS NULL
                        AND NOT EXISTS(SELECT 1 FROM nodes n WHERE n.id=c.node_id AND n.local_state='restricted')
                      ORDER BY c.created_at",
            )?
            .query_map(params![workspace_id], |row| {
                Ok(ConflictRecord {
                    id: row.get(0)?,
                    workspace_id: row.get(1)?,
                    node_id: row.get(2)?,
                    kind: row.get(3)?,
                    base_revision_id: row.get(4)?,
                    local_sha256: row.get(5)?,
                    server_revision_id: row.get(6)?,
                    resolution: row.get(7)?,
                    file_name: row.get(8)?,
                })
            })?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    /// 单工作空间串行重放（§7.2）。401 立即停并上报 `auth:required`；
    /// 412/409 记录冲突；428/413/415/422 标记不可重试失败；429/5xx 退避重试。
    pub async fn drain(
        &mut self,
        client: &ApiClient,
        workspace_id: &str,
        token: &str,
    ) -> Result<DrainSummary> {
        let ops = self.pending(workspace_id)?;
        self.drain_operations(client, workspace_id, token, ops)
            .await
    }

    pub(crate) async fn drain_node(
        &mut self,
        client: &ApiClient,
        workspace_id: &str,
        node_id: &str,
        token: &str,
    ) -> Result<DrainSummary> {
        let mut ops = self.pending(workspace_id)?;
        ops.retain(|op| op.node_id.as_deref() == Some(node_id));
        self.drain_operations(client, workspace_id, token, ops)
            .await
    }

    async fn drain_operations(
        &mut self,
        client: &ApiClient,
        workspace_id: &str,
        token: &str,
        mut ops: Vec<OutboxOp>,
    ) -> Result<DrainSummary> {
        let mut summary = DrainSummary::default();
        // 每节点队头阻塞（SOL-R2-08）：后续操作不得越过同节点仍在重试/冲突/失败/鉴权阻塞的前项。
        // `blocked_nodes` 同时覆盖「本次 drain 里前项刚刚返回非成功」与「库里已有更低 seq 的阻塞行」。
        let mut blocked_nodes: HashSet<String> = HashSet::new();
        let mut blocked_ops: HashSet<String> = HashSet::new();
        for index in 0..ops.len() {
            let op = ops[index].clone();
            if let Some(node_id) = op.node_id.as_deref() {
                if blocked_nodes.contains(node_id) || self.has_blocked_predecessor(&op)? {
                    summary.deferred += 1;
                    continue;
                }
            }
            if let Some(depends_on) = op.depends_on.as_deref() {
                if blocked_ops.contains(depends_on) || !self.op_succeeded(depends_on)? {
                    // 依赖未完成的节点本身要当作队列头阻塞：同节点后续操作（即便没有
                    // 显式依赖）不得越过它（SOL-R3-11）。
                    if let Some(node_id) = op.node_id.as_deref() {
                        blocked_nodes.insert(node_id.to_string());
                    }
                    summary.deferred += 1;
                    continue;
                }
            }
            let outcome = self.send_one(client, workspace_id, token, &op).await;
            match outcome {
                SendOutcome::Success(result) => {
                    summary.revisions.extend(self.apply_success(&op, &result)?);
                    // 内存中的待发列表也要继承已确认前项的基线，否则同一次 drain
                    // 里后续操作仍会拿旧的 If-Match 发送。
                    propagate_success_baseline(&mut ops, index, &result);
                    summary.succeeded += 1;
                }
                SendOutcome::Conflict(kind, server_revision, server_hash) => {
                    self.record_conflict(
                        &op,
                        &kind,
                        server_revision.as_deref(),
                        server_hash.as_deref(),
                    )?;
                    summary.conflicts += 1;
                    block_operation(&mut blocked_nodes, &mut blocked_ops, &op);
                }
                SendOutcome::Retry(status, interruption) => {
                    self.connection.execute(
                        "UPDATE outbox SET state='retry', attempts=attempts+1, last_status=?2,
                             updated_at=?3 WHERE op_id=?1",
                        params![op.op_id, status, timestamp()],
                    )?;
                    summary.retried += 1;
                    block_operation(&mut blocked_nodes, &mut blocked_ops, &op);
                    if let Some(error) = interruption {
                        return Err(error);
                    }
                }
                SendOutcome::Failed(status) => {
                    self.connection.execute(
                        "UPDATE outbox SET state='failed', last_status=?2, updated_at=?3 WHERE op_id=?1",
                        params![op.op_id, status, timestamp()],
                    )?;
                    summary.failed += 1;
                    block_operation(&mut blocked_nodes, &mut blocked_ops, &op);
                }
                SendOutcome::AuthRequired => {
                    self.connection.execute(
                        "UPDATE outbox SET state='auth_required', updated_at=?2 WHERE op_id=?1",
                        params![op.op_id, timestamp()],
                    )?;
                    summary.auth_required = true;
                    block_operation(&mut blocked_nodes, &mut blocked_ops, &op);
                    break;
                }
                SendOutcome::CorruptBlob(reason) => {
                    let now = timestamp();
                    self.connection.execute(
                        "UPDATE outbox SET state='corrupt_blob', last_error=?2, updated_at=?3 WHERE op_id=?1",
                        params![op.op_id, reason, now],
                    )?;
                    if let Some(ref node_id) = op.node_id {
                        let server_rev: Option<String> = self
                            .connection
                            .query_row(
                                "SELECT server_revision_id FROM nodes WHERE id=?1",
                                params![node_id],
                                |row| row.get(0),
                            )
                            .ok()
                            .flatten();
                        let existing_conflict: i64 = self
                            .connection
                            .query_row(
                                "SELECT COUNT(*) FROM conflicts WHERE node_id=?1 AND resolved_at IS NULL",
                                params![node_id],
                                |row| row.get(0),
                            )
                            .unwrap_or(0);
                        if existing_conflict == 0 {
                            let _ = self.connection.execute(
                                "INSERT INTO conflicts (id, workspace_id, node_id, op_id, kind, base_revision_id,
                                     local_sha256, server_revision_id, server_sha256, created_at)
                                 VALUES (?1,?2,?3,?4,'corrupt_blob',?5,?6,?7,NULL,?8)",
                                params![
                                    uuid::Uuid::now_v7().to_string(),
                                    op.workspace_id,
                                    node_id,
                                    op.op_id,
                                    op.base_revision_id,
                                    op.payload_sha256,
                                    server_rev,
                                    now
                                ],
                            );
                        }
                        let _ = self.connection.execute(
                            "UPDATE nodes SET local_state='conflict' WHERE id=?1",
                            params![node_id],
                        );
                    }
                    summary.failed += 1;
                    block_operation(&mut blocked_nodes, &mut blocked_ops, &op);
                }
            }
        }
        Ok(summary)
    }

    /// 库里是否存在同节点、更低 seq 且尚未确认（`state <> 'done'`）的前项。
    /// 除了明确的冲突/失败/鉴权阻塞，因依赖被跳过而仍是 `pending`/`retry` 的前项
    /// 同样必须阻塞同节点后继，重开数据库后依旧生效（SOL-R3-11）。
    fn has_blocked_predecessor(&self, op: &OutboxOp) -> Result<bool> {
        let Some(node_id) = op.node_id.as_deref() else {
            return Ok(false);
        };
        let exists: i64 = self.connection.query_row(
            "SELECT EXISTS(SELECT 1 FROM outbox prior
                WHERE prior.workspace_id=?1 AND prior.node_id=?2 AND prior.seq<?3
                  AND prior.state <> 'done')",
            params![op.workspace_id, node_id, op.seq],
            |row| row.get(0),
        )?;
        Ok(exists != 0)
    }

    /// `depends_on` 只指向已确认（done）的前项；未确认前项一律推迟，不得越过。
    fn op_succeeded(&self, op_id: &str) -> Result<bool> {
        let state: Option<String> = self
            .connection
            .query_row(
                "SELECT state FROM outbox WHERE op_id=?1",
                params![op_id],
                |row| row.get(0),
            )
            .optional()?;
        Ok(state.as_deref() == Some("done"))
    }

    /// 取 `&mut self`：`rusqlite::Connection` 不是 `Sync`，只有独占借用才能让
    /// 这个 future 满足 `Send`（Tauri 后台任务要求）。
    async fn send_one(
        &mut self,
        client: &ApiClient,
        workspace_id: &str,
        token: &str,
        op: &OutboxOp,
    ) -> SendOutcome {
        let payload: Value = serde_json::from_str(&op.payload_json).unwrap_or(json!({}));
        let node_id = op.node_id.clone().unwrap_or_default();
        let built = build_request(
            &*self.connection,
            self.store,
            workspace_id,
            op,
            &payload,
            &node_id,
        );
        let (method, path, headers, body) = match built {
            Ok(value) => value,
            Err(AppError::CorruptBlob(reason)) => return SendOutcome::CorruptBlob(reason),
            Err(_) => return SendOutcome::Failed(422),
        };
        let response = match client
            .request(method, &path, Some(token), &headers, body)
            .await
        {
            Ok(value) => value,
            Err(AppError::NetworkOffline) => {
                return SendOutcome::Retry(0, Some(AppError::NetworkOffline))
            }
            Err(_) => return SendOutcome::Retry(0, Some(AppError::DesktopAccessUnavailable)),
        };
        let status = i64::from(response.status);
        if status == 401 {
            return SendOutcome::AuthRequired;
        }
        if (200..300).contains(&status) {
            let value: Value = serde_json::from_slice(&response.body).unwrap_or(json!({}));
            if op.op_type == "create_file" && value["modifiedSinceCreation"].as_bool() == Some(true)
            {
                return SendOutcome::Conflict(
                    "content".into(),
                    value["revisionId"].as_str().map(str::to_owned),
                    None,
                );
            }
            return SendOutcome::Success(SuccessResult {
                etag: response.header("etag").map(str::to_owned),
                node_id: value.get("id").and_then(Value::as_str).map(str::to_string),
                revision_id: value
                    .get("revisionId")
                    .and_then(Value::as_str)
                    .map(str::to_string),
                tree_version: value.get("treeVersion").and_then(Value::as_i64),
            });
        }
        let value: Value = serde_json::from_slice(&response.body).unwrap_or(json!({}));
        let error = value.get("error").and_then(Value::as_str).unwrap_or("");
        match status {
            412 => {
                let mut server_revision = value
                    .get("currentRevisionId")
                    .and_then(Value::as_str)
                    .filter(|value| !value.is_empty())
                    .map(str::to_string);
                if server_revision.is_none() && op.op_type != "create_file" && !node_id.is_empty() {
                    if let Ok(detail) = client
                        .request(
                            Method::GET,
                            &format!("/v1/workspaces/{workspace_id}/files/nodes/{node_id}"),
                            Some(token),
                            &[],
                            Vec::new(),
                        )
                        .await
                    {
                        if (200..300).contains(&i64::from(detail.status)) {
                            if let Ok(meta) = serde_json::from_slice::<Value>(&detail.body) {
                                server_revision = meta
                                    .get("currentRevisionId")
                                    .and_then(Value::as_str)
                                    .filter(|value| !value.is_empty())
                                    .map(str::to_string);
                            }
                        }
                    }
                }
                SendOutcome::Conflict(
                    if op.op_type == "delete_node" {
                        "local_delete_remote_edit"
                    } else {
                        "content"
                    }
                    .into(),
                    server_revision,
                    None,
                )
            }
            409 => SendOutcome::Conflict(
                if error == "local_delete_remote_edit" {
                    error.into()
                } else {
                    "name_taken".into()
                },
                None,
                None,
            ),
            404 => SendOutcome::Conflict("remote_deleted".into(), None, None),
            428 | 413 | 415 | 422 => SendOutcome::Failed(status),
            429 | 500 | 502 | 503 | 504 => SendOutcome::Retry(status, None),
            _ => SendOutcome::Failed(status),
        }
    }

    fn apply_success(
        &mut self,
        op: &OutboxOp,
        result: &SuccessResult,
    ) -> Result<Option<crate::events::RevisionSynced>> {
        let transaction = self.connection.transaction()?;
        let mut acknowledged = None;
        if let Some(node_id) = &op.node_id {
            if let (Some(server_revision_id), Some(sha)) = (&result.revision_id, &op.payload_sha256)
            {
                let submitted = serde_json::from_str::<Value>(&op.payload_json)
                    .ok()
                    .and_then(|payload| {
                        payload.get("localRevisionId")?.as_str().map(str::to_owned)
                    });
                let local: Option<String> = match submitted {
                    Some(id) => Some(id),
                    None => transaction.query_row(
                        "SELECT id FROM revisions WHERE node_id=?1 AND workspace_id=?2 AND source<>'server' AND sha256=?3
                         ORDER BY id=(SELECT current_revision_id FROM nodes WHERE id=?1) DESC, created_at DESC, id DESC LIMIT 1",
                        params![node_id, op.workspace_id, sha], |row| row.get(0),
                    ).optional()?,
                };
                if let Some(local_revision_id) = local {
                    let ack = crate::events::RevisionSynced {
                        workspace_id: op.workspace_id.clone(),
                        node_id: node_id.clone(),
                        local_revision_id,
                        server_revision_id: server_revision_id.clone(),
                        server_etag: result.etag.clone().unwrap_or_else(|| {
                            format!("\"{}\"", server_revision_id.replace('-', ""))
                        }),
                    };
                    transaction.execute(
                        "INSERT OR REPLACE INTO revision_acknowledgements VALUES (?1,?2,?3,?4,?5)",
                        params![
                            ack.workspace_id,
                            ack.node_id,
                            ack.local_revision_id,
                            ack.server_revision_id,
                            ack.server_etag
                        ],
                    )?;
                    transaction.execute(
                        "INSERT OR IGNORE INTO revisions (id,node_id,workspace_id,sha256,length,content_type,created_at,source)
                         SELECT ?2,node_id,workspace_id,sha256,length,content_type,created_at,'server' FROM revisions WHERE id=?1",
                        params![ack.local_revision_id, ack.server_revision_id],
                    )?;
                    acknowledged = Some(ack);
                }
            }
            if op.op_type == "delete_node" {
                transaction.execute(
                    "UPDATE nodes SET deleted_at=?2, local_state='deleted' WHERE id=?1",
                    params![node_id, timestamp()],
                )?;
                transaction.execute("DELETE FROM search_fts WHERE node_id=?1", params![node_id])?;
            } else {
                transaction.execute(
                    "UPDATE nodes SET server_id=COALESCE(?2, server_id, id),
                         server_revision_id=COALESCE(?3, server_revision_id),
                         current_revision_id=CASE WHEN ?5 IS NULL OR current_revision_id=?5
                           THEN COALESCE(?3, current_revision_id) ELSE current_revision_id END,
                         tree_version=COALESCE(?4, tree_version),
                         local_state=CASE WHEN ?5 IS NOT NULL AND current_revision_id<>?5
                           THEN local_state ELSE 'synced' END
                     WHERE id=?1",
                    params![
                        node_id,
                        result.node_id,
                        result.revision_id,
                        result.tree_version,
                        acknowledged.as_ref().map(|ack| &ack.local_revision_id),
                    ],
                )?;
            }
            // 同一节点后续排队操作继承本次已确认的基线：改名/移动推进树版本，
            // 正文更新推进 revision。基线只来自本地前项的真实提交结果，因此若远端
            // 在此期间并行写入，后续 If-Match 仍会失败并进入冲突中心。
            if let Some(tree_version) = result.tree_version {
                transaction.execute(
                    "UPDATE outbox SET base_tree_version=?3, updated_at=?4
                     WHERE workspace_id=?1 AND node_id=?2 AND seq>?5
                       AND state IN ('pending','retry','auth_required')",
                    params![op.workspace_id, node_id, tree_version, timestamp(), op.seq],
                )?;
            }
            if op.op_type == "update_file" {
                if let Some(revision_id) = &result.revision_id {
                    transaction.execute(
                        "UPDATE outbox SET base_revision_id=?3, updated_at=?4
                         WHERE workspace_id=?1 AND node_id=?2 AND seq>?5 AND op_type='update_file'
                           AND state IN ('pending','retry','auth_required')",
                        params![op.workspace_id, node_id, revision_id, timestamp(), op.seq],
                    )?;
                }
            }
        }
        transaction.execute(
            "UPDATE outbox SET state='done', last_status=200, updated_at=?2 WHERE op_id=?1",
            params![op.op_id, timestamp()],
        )?;
        transaction.commit()?;
        Ok(acknowledged)
    }

    fn record_conflict(
        &mut self,
        op: &OutboxOp,
        kind: &str,
        server_revision: Option<&str>,
        server_hash: Option<&str>,
    ) -> Result<()> {
        let transaction = self.connection.transaction()?;
        let node_id = op.node_id.clone().unwrap_or_default();
        transaction.execute(
            "INSERT INTO conflicts (id, workspace_id, node_id, op_id, kind, base_revision_id,
                 local_sha256, server_revision_id, server_sha256, created_at)
             VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10)",
            params![
                uuid::Uuid::now_v7().to_string(),
                op.workspace_id,
                node_id,
                op.op_id,
                kind,
                op.base_revision_id,
                op.payload_sha256,
                server_revision,
                server_hash,
                timestamp()
            ],
        )?;
        transaction.execute(
            "UPDATE outbox SET state='conflict', updated_at=?2 WHERE op_id=?1",
            params![op.op_id, timestamp()],
        )?;
        transaction.execute(
            "UPDATE nodes SET local_state='conflict' WHERE id=?1",
            params![node_id],
        )?;
        transaction.commit()?;
        Ok(())
    }

    /// 冲突解决（§7.3）：保留服务器版本、保留本地版本（更新基线后重放）、另存副本。
    pub fn resolve(
        &mut self,
        conflict_id: &str,
        action: &str,
        workspace_id: &str,
        parent_id: Option<&str>,
        copy_name: Option<&str>,
    ) -> Result<()> {
        if !matches!(action, "keep_server" | "keep_local" | "save_copy") {
            return Err(AppError::Validation("未知的冲突解决方式。".into()));
        }
        let (node_id, op_id, kind, local_hash, conflict_server_revision): (
            String,
            Option<String>,
            String,
            Option<String>,
            Option<String>,
        ) = self.connection.query_row(
            "SELECT node_id, op_id, kind, local_sha256, server_revision_id FROM conflicts c
             WHERE id=?1 AND workspace_id=?2 AND resolved_at IS NULL
               AND NOT EXISTS(SELECT 1 FROM nodes n WHERE n.id=c.node_id AND n.local_state='restricted')",
            params![conflict_id, workspace_id],
            |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?, row.get(4)?)),
        )?;
        let transaction = self.connection.transaction()?;
        let now = timestamp();
        match action {
            "keep_server" => {
                let has_server_rev: Option<String> = transaction
                    .query_row(
                        "SELECT server_revision_id FROM nodes WHERE id=?1",
                        params![node_id],
                        |row| row.get(0),
                    )
                    .optional()?
                    .flatten();
                if has_server_rev.is_none() {
                    transaction
                        .execute("DELETE FROM search_fts WHERE node_id=?1", params![node_id])?;
                    transaction.execute(
                        "UPDATE nodes SET local_state='synced', current_revision_id=NULL, deleted_at=COALESCE(deleted_at, ?2)
                         WHERE id=?1",
                        params![node_id, now],
                    )?;
                } else {
                    transaction.execute(
                        "UPDATE nodes SET local_state='synced', current_revision_id=server_revision_id
                         WHERE id=?1",
                        params![node_id],
                    )?;
                }
                if let Some(op_id) = &op_id {
                    transaction.execute(
                        "UPDATE outbox SET state='done', updated_at=?2 WHERE op_id=?1",
                        params![op_id, now],
                    )?;
                }
            }
            "keep_local" => {
                if kind == "corrupt_blob" {
                    return Err(AppError::Validation(
                        "本地正文已损坏，无法保留本地覆盖，请选择保留服务器版本。".into(),
                    ));
                }
                if kind == "remote_deleted" {
                    // 远端节点已删除；重发 PUT .../content 只会反复 404，
                    // 必须引导用户另存副本（save_copy）或放弃本地覆盖。
                    return Err(AppError::Validation(
                        "远端文件已删除，无法直接保留本地覆盖，请另存副本或保留服务器版本。".into(),
                    ));
                }
                let pending_op: Option<(String, String)> = match op_id.as_deref() {
                    Some(id) => transaction
                        .query_row(
                            "SELECT op_type, payload_json FROM outbox WHERE op_id=?1",
                            params![id],
                            |row| Ok((row.get(0)?, row.get(1)?)),
                        )
                        .optional()?,
                    None => None,
                };
                if kind == "name_taken" {
                    if let (Some(id), Some((op_type, payload_json))) =
                        (op_id.as_deref(), &pending_op)
                    {
                        if matches!(
                            op_type.as_str(),
                            "create_file" | "create_folder" | "rename" | "move"
                        ) {
                            // 同名冲突重放必然再次 409：强制要求为新名字（改名）而非死循环重试。
                            let Some(new_name) = copy_name else {
                                return Err(AppError::Validation(
                                    "同级目录已存在同名文件，请为本地版本指定新的文件名，或保留服务器版本。".into(),
                                ));
                            };
                            let node_kind: i64 = transaction.query_row(
                                "SELECT kind FROM nodes WHERE id=?1",
                                params![node_id],
                                |row| row.get(0),
                            )?;
                            if !path_rules::valid_name(new_name)
                                || !path_rules::valid_name_for_kind(new_name, node_kind)
                            {
                                return Err(AppError::Validation("新的文件名不合法。".into()));
                            }
                            let mut payload: Value =
                                serde_json::from_str(payload_json).unwrap_or_else(|_| json!({}));
                            payload["name"] = json!(new_name);
                            if matches!(op_type.as_str(), "rename" | "move") {
                                // 服务端 PATCH nodes/{id} 同时校验 name 与 parentId：
                                // move 的 payload 可能只带目标父节点，必须补齐父节点，
                                // 否则改名后仍会按空父节点 404 或原名重复 409。
                                let has_parent = payload
                                    .get("parentId")
                                    .and_then(Value::as_str)
                                    .is_some_and(|value| !value.is_empty());
                                if !has_parent {
                                    let parent: Option<String> = transaction
                                        .query_row(
                                            "SELECT parent_id FROM nodes WHERE id=?1",
                                            params![node_id],
                                            |row| row.get(0),
                                        )
                                        .optional()?
                                        .flatten();
                                    if let Some(parent) = parent {
                                        payload["parentId"] = json!(parent);
                                    }
                                }
                            }
                            transaction.execute(
                                "UPDATE nodes SET name=?2, normalized_name=?3 WHERE id=?1",
                                params![node_id, new_name, path_rules::normalize_name(new_name)],
                            )?;
                            transaction.execute(
                                "UPDATE outbox SET payload_json=?2 WHERE op_id=?1",
                                params![id, payload.to_string()],
                            )?;
                        }
                    }
                }
                if let Some(ref srv) = conflict_server_revision {
                    if !srv.is_empty() {
                        transaction.execute(
                            "UPDATE nodes SET server_revision_id=?2 WHERE id=?1",
                            params![node_id, srv],
                        )?;
                    }
                }
                if let Some(op_id) = &op_id {
                    transaction.execute(
                        "UPDATE outbox SET state='pending', attempts=0,
                             base_revision_id=COALESCE(NULLIF(?4,''), (SELECT server_revision_id FROM nodes WHERE id=?2)),
                             updated_at=?3 WHERE op_id=?1",
                        params![op_id, node_id, now, conflict_server_revision],
                    )?;
                }
                transaction.execute(
                    "UPDATE nodes SET local_state='queued' WHERE id=?1",
                    params![node_id],
                )?;
            }
            _ => {
                // 另存副本：不改服务器版本，把本地正文写成一个新的待创建节点。
                let Some(hash) = local_hash.as_deref() else {
                    return Err(AppError::Validation("冲突缺少本地正文。".into()));
                };
                let bytes = self.store.get(hash)?;
                // 副本必须落在原节点所在目录，否则会跑到空间根目录，且服务端
                // 创建请求的 parent 为空会直接失败；类型与 MIME 也必须沿用原节点，
                // 否则 HTML/图片会被当成 Markdown 写回与索引（§7.3）。
                let original: Option<(Option<String>, String, i64)> = transaction
                    .query_row(
                        "SELECT parent_id, name, kind FROM nodes WHERE id=?1",
                        params![node_id],
                        |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
                    )
                    .optional()?;
                let (original_parent, original_name, kind) =
                    original.unwrap_or((None, "冲突副本.md".to_string(), 1));
                let content_type = transaction
                    .query_row(
                        "SELECT content_type FROM revisions
                         WHERE node_id=?1 AND sha256=?2 ORDER BY created_at DESC LIMIT 1",
                        params![node_id, hash],
                        |row| row.get::<_, String>(0),
                    )
                    .optional()?
                    .unwrap_or_else(|| content_type_for_kind(kind));
                let target_parent = parent_id.map(str::to_string).or(original_parent);
                // 另存副本的落点必须在本地校验：远端子树被删除后原父目录已墓碑化，
                // 继续沿用会写出「本地记录在一处、服务端重放在根目录」的分裂状态（SOL-R2-09）。
                validate_copy_destination(&transaction, workspace_id, target_parent.as_deref())?;
                let name = match copy_name {
                    Some(value) => value.to_string(),
                    None => copy_file_name(&original_name),
                };
                if !path_rules::valid_name(&name) || !path_rules::valid_name_for_kind(&name, kind) {
                    return Err(AppError::Validation("副本名称不合法。".into()));
                }
                let normalized_copy_name = path_rules::normalize_name(&name);
                let duplicate: Option<String> = transaction
                    .query_row(
                        "SELECT id FROM nodes WHERE workspace_id=?1 AND parent_id IS ?2
                           AND normalized_name=?3 AND deleted_at IS NULL AND id<>?4 LIMIT 1",
                        params![workspace_id, target_parent, normalized_copy_name, node_id],
                        |row| row.get(0),
                    )
                    .optional()?;
                if duplicate.is_some() {
                    return Err(AppError::Validation(
                        "同级目录已存在同名文件，请为副本指定其他名称。".into(),
                    ));
                }
                let copy_id = uuid::Uuid::now_v7().to_string();
                // 副本也是一个本地 revision：`current_revision_id` 必须指向 revision
                // 行，否则资产协议与离线读取拿不到内容（§7.3）。
                let revision_id = uuid::Uuid::now_v7().to_string();
                transaction.execute(
                    "INSERT INTO revisions (id, node_id, workspace_id, sha256, length,
                         content_type, created_at, source)
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, 'local')",
                    params![
                        revision_id,
                        copy_id,
                        workspace_id,
                        hash,
                        bytes.len() as i64,
                        content_type,
                        now
                    ],
                )?;
                transaction.execute(
                    "INSERT INTO nodes (id, server_id, workspace_id, parent_id, name,
                         normalized_name, kind, description, tags, tree_version,
                         sort_order, server_revision_id, current_revision_id,
                         deleted_at, local_state)
                     VALUES (?1, NULL, ?2, ?3, ?4, ?5, ?6, '', '[]', 0, 0,
                         NULL, ?7, NULL, 'queued')",
                    params![
                        copy_id,
                        workspace_id,
                        target_parent,
                        name,
                        path_rules::normalize_name(&name),
                        kind,
                        revision_id
                    ],
                )?;
                enqueue(
                    &transaction,
                    workspace_id,
                    "create_file",
                    Some(&copy_id),
                    None,
                    None,
                    Some(hash),
                    &json!({ "name": name, "parentId": target_parent, "kind": kind,
                        "bodySha256": hash, "contentType": content_type })
                    .to_string(),
                    &now,
                )?;
                let body = index_text::extract_body(&bytes, kind, &content_type);
                transaction.execute("DELETE FROM search_fts WHERE node_id=?1", params![copy_id])?;
                transaction.execute(
                    "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
                     VALUES (?1, ?2, ?3, '', '[]', ?4)",
                    params![copy_id, workspace_id, name, body],
                )?;
                // 原节点若从未在服务端创建成功（server_revision_id 为空），
                // 另存副本后必须清理该本地幽灵节点及其全文索引，避免留下无 revision 的假文件。
                let original_server_revision: Option<String> = transaction
                    .query_row(
                        "SELECT server_revision_id FROM nodes WHERE id=?1",
                        params![node_id],
                        |row| row.get(0),
                    )
                    .optional()?
                    .flatten();
                if original_server_revision.is_none() {
                    transaction
                        .execute("DELETE FROM search_fts WHERE node_id=?1", params![node_id])?;
                    transaction.execute(
                        "UPDATE nodes SET local_state='synced', current_revision_id=NULL,
                             deleted_at=COALESCE(deleted_at, ?2) WHERE id=?1",
                        params![node_id, now],
                    )?;
                } else {
                    transaction.execute(
                        "UPDATE nodes SET local_state='synced', current_revision_id=server_revision_id
                         WHERE id=?1",
                        params![node_id],
                    )?;
                }
                if let Some(op_id) = &op_id {
                    transaction.execute(
                        "UPDATE outbox SET state='done', updated_at=?2 WHERE op_id=?1",
                        params![op_id, now],
                    )?;
                }
            }
        }
        transaction.execute(
            "UPDATE conflicts SET resolved_at=?2, resolution=?3 WHERE id=?1",
            params![conflict_id, now, action],
        )?;
        transaction.commit()?;
        Ok(())
    }
}

struct SuccessResult {
    etag: Option<String>,
    node_id: Option<String>,
    revision_id: Option<String>,
    tree_version: Option<i64>,
}

/// 把已确认前项的结果写回同节点后续排队操作的内存基线（与 `apply_success`
/// 的持久化推进保持一致），避免同一次 drain 继续使用过期的 If-Match。
fn propagate_success_baseline(ops: &mut [OutboxOp], index: usize, result: &SuccessResult) {
    let Some(node_id) = ops[index].node_id.clone() else {
        return;
    };
    let update_file = ops[index].op_type == "update_file";
    for later in ops.iter_mut().skip(index + 1) {
        if later.node_id.as_deref() != Some(node_id.as_str()) {
            continue;
        }
        if let Some(tree_version) = result.tree_version {
            later.base_tree_version = Some(tree_version);
        }
        if update_file {
            if let Some(revision_id) = &result.revision_id {
                later.base_revision_id = Some(revision_id.clone());
            }
        }
    }
}

/// 记录本次 drain 中未确认的操作：同节点后续项必须等它成功或被显式解决后才能发送。
fn block_operation(
    blocked_nodes: &mut HashSet<String>,
    blocked_ops: &mut HashSet<String>,
    op: &OutboxOp,
) {
    if let Some(node_id) = op.node_id.clone() {
        blocked_nodes.insert(node_id);
    }
    blocked_ops.insert(op.op_id.clone());
}

enum SendOutcome {
    Success(SuccessResult),
    Conflict(String, Option<String>, Option<String>),
    Retry(i64, Option<AppError>),
    Failed(i64),
    AuthRequired,
    CorruptBlob(String),
}

fn map_op(row: &rusqlite::Row<'_>) -> rusqlite::Result<OutboxOp> {
    Ok(OutboxOp {
        op_id: row.get(0)?,
        seq: row.get(1)?,
        workspace_id: row.get(2)?,
        op_type: row.get(3)?,
        node_id: row.get(4)?,
        base_revision_id: row.get(5)?,
        base_tree_version: row.get(6)?,
        payload_sha256: row.get(7)?,
        payload_json: row.get(8)?,
        depends_on: row.get(9)?,
        state: row.get(10)?,
        attempts: row.get(11)?,
        last_status: row.get(12)?,
        last_error: row.get(13)?,
    })
}

/// 插入或合并队列项（§7.2 coalescing）：正在 sending 的项不合并。
#[allow(clippy::too_many_arguments)]
pub fn enqueue(
    connection: &Connection,
    workspace_id: &str,
    op_type: &str,
    node_id: Option<&str>,
    base_revision_id: Option<&str>,
    base_tree_version: Option<i64>,
    payload_sha256: Option<&str>,
    payload_json: &str,
    now: &str,
) -> Result<String> {
    if node_id.is_none() {
        return Err(AppError::Validation("队列项缺少节点。".into()));
    }
    let node = node_id.unwrap();
    if op_type == "delete_node" {
        // 创建后又删除：两条都丢弃，本地节点也不需要同步。
        let created: Option<String> = connection.query_row(
            "SELECT op_id FROM outbox WHERE node_id=?1 AND op_type IN ('create_file','create_folder')
                 AND state IN ('pending','retry','auth_required') LIMIT 1",
            params![node],
            |row| row.get(0),
        ).optional()?;
        if let Some(created) = created {
            connection.execute("DELETE FROM outbox WHERE op_id=?1", params![created])?;
            connection.execute(
                "DELETE FROM nodes WHERE id=?1 AND server_id IS NULL",
                params![node],
            )?;
            return Ok(created);
        }
    }
    if op_type == "update_file" {
        // create_file 之后的 update_file 合并进创建请求，不新增队列项（§7.2）；保留原 parentId。
        let created: Option<(String, String)> = connection.query_row(
            "SELECT op_id, payload_json FROM outbox WHERE node_id=?1 AND op_type IN ('create_file','create_folder')
                 AND state IN ('pending','retry','auth_required') LIMIT 1",
            params![node],
            |row| Ok((row.get(0)?, row.get(1)?)),
        ).optional()?;
        if let Some((existing_id, existing_json)) = created {
            let mut merged: Value =
                serde_json::from_str(payload_json).unwrap_or_else(|_| json!({}));
            if let Ok(prev) = serde_json::from_str::<Value>(&existing_json) {
                if merged.get("parentId").is_none_or(Value::is_null) {
                    if let Some(prev_parent) = prev.get("parentId").filter(|v| !v.is_null()) {
                        merged["parentId"] = prev_parent.clone();
                    }
                }
            }
            connection.execute(
                "UPDATE outbox SET payload_sha256=?2, payload_json=?3, updated_at=?4 WHERE op_id=?1",
                params![existing_id, payload_sha256, merged.to_string(), now],
            )?;
            return Ok(existing_id);
        }
    }
    let mergeable: Option<(String, String, Option<String>, Option<i64>)> = connection
        .query_row(
            "SELECT op_id, op_type, base_revision_id, base_tree_version FROM outbox WHERE node_id=?1
             AND state IN ('pending','retry','auth_required') AND op_type IN ('update_file','rename','move')
         ORDER BY seq DESC LIMIT 1",
            params![node],
            |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
        )
        .optional()?;
    if matches!(op_type, "update_file" | "rename" | "move") {
        if let Some((
            existing_id,
            existing_op_type,
            existing_base_revision,
            existing_base_tree_version,
        )) = mergeable
        {
            // 仅同类型操作可合并：update_file 与 rename/move 的 payload 语义不同，
            // 跨类型覆写会丢正文或丢目标路径，必须按独立 seq 排队顺次执行。
            if existing_op_type == op_type {
                // 合并时保留最早的基线，避免把服务端最新版本误当成本地草稿的起点。
                let earliest_base_revision =
                    existing_base_revision.or_else(|| base_revision_id.map(str::to_string));
                let earliest_base_tree_version = existing_base_tree_version.or(base_tree_version);
                connection.execute(
                    "UPDATE outbox SET op_type=?2, payload_sha256=?3, payload_json=?4,
                         base_revision_id=?5, base_tree_version=?6, updated_at=?7 WHERE op_id=?1",
                    params![
                        existing_id,
                        op_type,
                        payload_sha256,
                        payload_json,
                        earliest_base_revision,
                        earliest_base_tree_version,
                        now
                    ],
                )?;
                return Ok(existing_id);
            }
        }
    }
    let op_id = uuid::Uuid::now_v7().to_string();
    let seq: i64 =
        connection.query_row("SELECT COALESCE(MAX(seq),0)+1 FROM outbox", [], |row| {
            row.get(0)
        })?;
    connection.execute(
        "INSERT INTO outbox (op_id, seq, workspace_id, op_type, node_id, base_revision_id,
             base_tree_version, payload_sha256, payload_json, state, created_at, updated_at)
         VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,'pending',?10,?10)",
        params![
            op_id,
            seq,
            workspace_id,
            op_type,
            node,
            base_revision_id,
            base_tree_version,
            payload_sha256,
            payload_json,
            now
        ],
    )?;
    Ok(op_id)
}

/// 冲突副本的默认名：保留原扩展名，插入「（冲突副本）」后缀（§7.3）。
pub fn copy_file_name(original: &str) -> String {
    match original.rsplit_once('.') {
        Some((stem, extension)) if !stem.is_empty() && !extension.is_empty() => {
            format!("{stem}（冲突副本）.{extension}")
        }
        _ => format!("{original}（冲突副本）"),
    }
}

/// 冲突副本目标校验：`Some(parent)` 的整条祖先链都必须存在、未墓碑化、可写且为文件夹；
/// `None` 表示工作空间根目录，根节点必须已同步。拒绝不完整的路径而不是静默落到根目录。
fn validate_copy_destination(
    connection: &Connection,
    workspace_id: &str,
    parent_id: Option<&str>,
) -> Result<()> {
    let Some(first) = parent_id.map(str::to_string) else {
        let root: Option<String> = connection
            .query_row(
                "SELECT id FROM nodes WHERE workspace_id=?1 AND parent_id IS NULL
                   AND deleted_at IS NULL AND kind=0 LIMIT 1",
                params![workspace_id],
                |row| row.get(0),
            )
            .optional()?;
        return if root.is_some() {
            Ok(())
        } else {
            Err(AppError::Validation(
                "工作空间根目录尚未同步，请选择有效的副本目录。".into(),
            ))
        };
    };
    let mut current = first;
    let mut visited = HashSet::new();
    for _ in 0..=32 {
        if !visited.insert(current.clone()) {
            return Err(AppError::Validation("副本目标目录形成环。".into()));
        }
        let row: Option<(Option<String>, i64, String)> = connection
            .query_row(
                "SELECT parent_id, kind, local_state FROM nodes
                 WHERE id=?1 AND workspace_id=?2 AND deleted_at IS NULL",
                params![current, workspace_id],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .optional()?;
        let Some((parent, kind, local_state)) = row else {
            return Err(AppError::Validation(
                "副本目标目录不存在或已被删除，请选择可用的目录。".into(),
            ));
        };
        if kind != 0 {
            return Err(AppError::Validation("副本只能保存到文件夹中。".into()));
        }
        if local_state == "restricted" {
            return Err(AppError::Validation(
                "副本目标目录当前不可写，请选择其他目录。".into(),
            ));
        }
        match parent {
            Some(parent) => current = parent,
            None => return Ok(()),
        }
    }
    Err(AppError::Validation("副本目标目录层级过深。".into()))
}

/// 节点类型的默认 MIME；仅在取不到原 revision 的类型时兜底。
fn content_type_for_kind(kind: i64) -> String {
    match kind {
        1 => "text/markdown",
        2 => "text/html",
        _ => "application/octet-stream",
    }
    .to_string()
}

/// 发送前按节点 ID 重算当前服务端路径（§7.2）：改名/移动后按旧路径写入会写错节点。
/// 任一祖先缺失或被墓碑化都返回显式错误，绝不截断成根相对路径把文件写到别处（SOL-R2-09）。
pub fn node_path(connection: &Connection, node_id: &str) -> Result<Vec<String>> {
    let mut names = Vec::new();
    let mut current = Some(node_id.to_string());
    let mut visited = HashSet::new();
    while let Some(id) = current {
        if !visited.insert(id.clone()) || names.len() > 32 {
            return Err(AppError::Validation("节点路径形成环或过深。".into()));
        }
        let row: Option<(String, Option<String>, Option<String>)> = connection
            .query_row(
                "SELECT name, parent_id, deleted_at FROM nodes WHERE id=?1",
                params![id],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .optional()?;
        let Some((name, parent, deleted_at)) = row else {
            return Err(AppError::Validation(
                "节点或其上级目录缺失，无法确定服务端路径。".into(),
            ));
        };
        if deleted_at.is_some() {
            return Err(AppError::Validation(
                "节点或其上级目录已被删除，无法确定服务端路径。".into(),
            ));
        }
        // 根节点（parent 为空）不参与服务端文件路径。
        if parent.is_some() {
            names.push(name);
        }
        current = parent;
    }
    names.reverse();
    Ok(names)
}

type OutboxRequest = (Method, String, Vec<(String, String)>, Vec<u8>);

fn build_request(
    connection: &Connection,
    store: &BlobStore,
    workspace_id: &str,
    op: &OutboxOp,
    payload: &Value,
    node_id: &str,
) -> Result<OutboxRequest> {
    let prefix = format!("/v1/workspaces/{workspace_id}/files");
    let mut headers = Vec::new();
    let mut body = Vec::new();
    let (method, path) = match op.op_type.as_str() {
        "create_file" | "update_file" => {
            let name = payload.get("name").and_then(Value::as_str).unwrap_or("");
            let parent = payload.get("parentId").and_then(Value::as_str);
            let mut segments = parent
                .map(|id| node_path(connection, id))
                .transpose()?
                .unwrap_or_default();
            segments.push(name.to_string());
            let encoded = segments
                .iter()
                .map(|part| urlencoding(part))
                .collect::<Vec<_>>()
                .join("/");
            if op.op_type == "update_file" && op.base_revision_id.is_some() {
                // 按节点 ID 写正文（批次 3 服务端补强），改名后仍写到同一节点。
                let revision = op.base_revision_id.clone().unwrap();
                headers.push((
                    "If-Match".into(),
                    format!("\"{}\"", revision.replace('-', "")),
                ));
                body = read_verified_blob(store, op.payload_sha256.as_deref().unwrap_or_default())?;
                let content_type = payload
                    .get("contentType")
                    .and_then(Value::as_str)
                    .unwrap_or("text/markdown");
                headers.push(("Content-Type".into(), content_type.to_string()));
                (Method::PUT, format!("{prefix}/nodes/{node_id}/content"))
            } else {
                headers.push(("If-None-Match".into(), "*".into()));
                headers.push(("X-Client-Node-Id".into(), node_id.to_string()));
                body = read_verified_blob(store, op.payload_sha256.as_deref().unwrap_or_default())?;
                let content_type = payload
                    .get("contentType")
                    .and_then(Value::as_str)
                    .unwrap_or("text/markdown");
                headers.push(("Content-Type".into(), content_type.to_string()));
                (Method::PUT, format!("{prefix}/{encoded}"))
            }
        }
        "create_folder" => {
            headers.push(("If-None-Match".into(), "*".into()));
            headers.push(("X-Client-Node-Id".into(), node_id.to_string()));
            headers.push(("Content-Type".into(), "application/json".into()));
            body = serde_json::to_vec(payload)?;
            (Method::POST, format!("{prefix}/folders"))
        }
        "delete_node" => {
            let tree = op.base_tree_version.unwrap_or(0);
            headers.push(("If-Match".into(), format!("\"v{tree}\"")));
            if let Some(revision) = &op.base_revision_id {
                headers.push((
                    "X-Expected-Revision".into(),
                    format!("\"{}\"", revision.replace('-', "")),
                ));
            }
            headers.push((
                "X-Expected-Subtree-Fingerprint".into(),
                subtree_fingerprint(connection, node_id),
            ));
            (Method::DELETE, format!("{prefix}/nodes/{node_id}"))
        }
        "rename" | "move" => {
            let tree = op.base_tree_version.unwrap_or(0);
            headers.push(("If-Match".into(), format!("\"v{tree}\"")));
            headers.push(("Content-Type".into(), "application/json".into()));
            body = serde_json::to_vec(payload)?;
            (Method::PATCH, format!("{prefix}/nodes/{node_id}"))
        }
        "set_metadata" => {
            let tree = op.base_tree_version.unwrap_or(0);
            headers.push(("If-Match".into(), format!("\"v{tree}\"")));
            headers.push(("Content-Type".into(), "application/json".into()));
            body = serde_json::to_vec(payload)?;
            (Method::PUT, format!("{prefix}/nodes/{node_id}/metadata"))
        }
        _ => return Err(AppError::Validation("未知队列操作。".into())),
    };
    Ok((method, path, headers, body))
}

fn read_verified_blob(store: &BlobStore, expected_sha256: &str) -> Result<Vec<u8>> {
    if expected_sha256.trim().is_empty() {
        return Err(AppError::CorruptBlob("缺少本地正文校验摘要".into()));
    }
    let bytes = store.get(expected_sha256).map_err(|err| {
        AppError::CorruptBlob(format!("无法读取本地正文 {expected_sha256}: {err}"))
    })?;
    let actual = to_hex(&Sha256::digest(&bytes));
    if actual != expected_sha256.to_ascii_lowercase() {
        return Err(AppError::CorruptBlob(format!(
            "本地正文摘要不匹配：期望 {expected_sha256}，实际 {actual}"
        )));
    }
    Ok(bytes)
}

fn subtree_fingerprint(connection: &Connection, node_id: &str) -> String {
    let rows: Vec<(String, Option<String>, Option<String>)> = connection
        .prepare("SELECT id, current_revision_id, parent_id FROM nodes WHERE deleted_at IS NULL")
        .and_then(|mut statement| {
            statement
                .query_map([], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)))
                .and_then(|mapped| mapped.collect::<std::result::Result<Vec<_>, _>>())
        })
        .unwrap_or_default();
    let mut descendants = Vec::new();
    let mut pending = vec![node_id.to_string()];
    while let Some(parent) = pending.pop() {
        for (id, revision, parent_id) in &rows {
            if parent_id.as_deref() == Some(parent.as_str()) {
                pending.push(id.clone());
                descendants.push(format!(
                    "{}:{}",
                    id.replace('-', ""),
                    revision
                        .clone()
                        .unwrap_or_else(|| "-".into())
                        .replace('-', "")
                ));
            }
        }
    }
    descendants.sort();
    format!(
        "v2.{}",
        to_hex(&Sha256::digest(descendants.join(",").as_bytes()))
    )
}

pub(crate) fn urlencoding(value: &str) -> String {
    let mut result = String::new();
    for byte in value.bytes() {
        if byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_' | b'.' | b'~') {
            result.push(byte as char);
        } else {
            result.push_str(&format!("%{byte:02X}"));
        }
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{db, test_support::MockServer};

    fn setup() -> (tempfile::TempDir, Connection, BlobStore) {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        connection
            .execute(
                "INSERT INTO workspaces (id, name, kind, role, sync_mode, last_verified_at)
             VALUES ('ws-1','个人空间',0,3,'full',?1)",
                params![timestamp()],
            )
            .unwrap();
        // 服务端清单总会同步工作空间根节点；副本落点校验依赖它存在。
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind, local_state)
                 VALUES ('root','ws-1',NULL,'','',0,'synced')",
                [],
            )
            .unwrap();
        (dir, connection, store)
    }

    #[test]
    fn local_validation_and_writes() {
        let (_dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        assert!(engine
            .save_file("ws-1", None, None, "bad name.md ", 1, b"x")
            .is_err());
        assert!(engine
            .save_file("ws-1", None, None, "notes.html", 1, b"x")
            .is_err());
        let id = engine
            .save_file("ws-1", None, None, "notes.md", 1, "# 正文".as_bytes())
            .unwrap();
        let pending = engine.pending("ws-1").unwrap();
        assert_eq!(pending.len(), 1);
        assert_eq!(pending[0].op_type, "create_file");
        let state: String = engine
            .connection()
            .query_row(
                "SELECT local_state FROM nodes WHERE id=?1",
                params![id],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(state, "queued");
        let fts: i64 = engine
            .connection()
            .query_row(
                "SELECT COUNT(*) FROM search_fts WHERE node_id=?1",
                params![id],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(fts, 1);
    }

    #[test]
    fn coalescing_keeps_last_payload_and_drops_create_then_delete() {
        let (_dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let id = engine
            .save_file("ws-1", None, None, "a.md", 1, b"one")
            .unwrap();
        engine
            .save_file("ws-1", Some(&id), None, "a.md", 1, b"two")
            .unwrap();
        engine
            .save_file("ws-1", Some(&id), None, "a.md", 1, b"three")
            .unwrap();
        let pending = engine.pending("ws-1").unwrap();
        assert_eq!(pending.len(), 1, "同一节点的连续更新必须合并");
        let payload: Value = serde_json::from_str(&pending[0].payload_json).unwrap();
        let hash = payload.get("bodySha256").and_then(Value::as_str).unwrap();
        assert_eq!(hash, &to_hex(&Sha256::digest(b"three")));
        assert_eq!(pending[0].op_type, "create_file");

        let (_dir2, mut connection2, store2) = setup();
        let mut engine2 = OutboxEngine::new(&mut connection2, &store2);
        let created = engine2
            .save_file("ws-1", None, None, "b.md", 1, b"x")
            .unwrap();
        engine2.delete_node("ws-1", &created).unwrap();
        assert!(
            engine2.pending("ws-1").unwrap().is_empty(),
            "创建后删除应互相抵消"
        );
    }

    #[test]
    fn node_path_follows_renames_and_detects_cycles() {
        let (_dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let folder = engine.create_folder("ws-1", "root", "文档").unwrap();
        let file = engine
            .save_file("ws-1", None, Some(&folder), "a.md", 1, b"x")
            .unwrap();
        assert_eq!(
            node_path(engine.connection(), &file).unwrap(),
            vec!["文档", "a.md"]
        );
    }

    #[tokio::test]
    async fn drain_success_updates_server_fields() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PUT /v1/workspaces/ws-1/files/nodes/") {
                return (
                    200,
                    r#"{"id":"srv-node","revisionId":"rev-srv","treeVersion":1}"#.into(),
                    vec![],
                );
            }
            if request.starts_with("PUT /v1/workspaces/ws-1/files/") {
                return (
                    201,
                    r#"{"id":"srv-node","revisionId":"rev-srv"}"#.into(),
                    vec![],
                );
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        engine
            .save_file("ws-1", None, None, "a.md", 1, b"x")
            .unwrap();
        let summary = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(summary.succeeded, 1);
        let state: String = engine
            .connection()
            .query_row("SELECT local_state FROM nodes LIMIT 1", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(state, "synced");
        let done: i64 = engine
            .connection()
            .query_row(
                "SELECT COUNT(*) FROM outbox WHERE state='done'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(done, 1);
    }

    #[tokio::test]
    async fn drain_conflict_and_resolution_actions() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PUT /v1/workspaces/ws-1/files/") {
                return (
                    412,
                    r#"{"error":"revision_conflict","currentRevisionId":"rev-server"}"#.into(),
                    vec![],
                );
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        engine
            .save_file("ws-1", None, None, "a.md", 1, b"x")
            .unwrap();
        let summary = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(summary.conflicts, 1);
        let conflicts = engine.conflicts("ws-1").unwrap();
        assert_eq!(conflicts[0].kind, "content");
        engine
            .resolve(&conflicts[0].id, "keep_server", "ws-1", None, None)
            .unwrap();
        assert!(engine.conflicts("ws-1").unwrap().is_empty());
        let state: String = engine
            .connection()
            .query_row("SELECT local_state FROM nodes LIMIT 1", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(state, "synced");
    }

    #[tokio::test]
    async fn save_copy_keeps_parent_and_points_at_a_revision_row() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PUT /v1/workspaces/ws-1/files/") {
                return (
                    412,
                    r#"{"error":"revision_conflict","currentRevisionId":"rev-server"}"#.into(),
                    vec![],
                );
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind)
                 VALUES ('folder','ws-1','root','文档','文档',0)",
                [],
            )
            .unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let node_id = engine
            .save_file(
                "ws-1",
                None,
                Some("folder"),
                "a.md",
                1,
                "本地草稿".as_bytes(),
            )
            .unwrap();
        let summary = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(summary.conflicts, 1);
        let conflict = engine.conflicts("ws-1").unwrap().remove(0);

        engine
            .resolve(&conflict.id, "save_copy", "ws-1", None, None)
            .unwrap();

        // 副本必须与原节点同目录，且 current_revision_id 指向真实 revision 行。
        let (parent, name, revision): (Option<String>, String, Option<String>) = engine
            .connection()
            .query_row(
                "SELECT parent_id, name, current_revision_id FROM nodes
                 WHERE workspace_id='ws-1' AND id <> ?1 AND id <> 'root'",
                params![node_id],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .unwrap();
        assert_eq!(parent.as_deref(), Some("folder"));
        assert_eq!(name, "a（冲突副本）.md");
        let revision = revision.expect("副本必须有 revision 行");
        let (sha, source): (String, String) = engine
            .connection()
            .query_row(
                "SELECT sha256, source FROM revisions WHERE id=?1",
                params![&revision],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(source, "local");
        assert_eq!(store.get(&sha).unwrap(), "本地草稿".as_bytes());
        // 副本本身还要进队列，联网后才落到服务端。
        let pending = engine.pending("ws-1").unwrap();
        assert_eq!(pending.len(), 1);
        assert_eq!(pending[0].op_type, "create_file");
    }

    #[tokio::test]
    async fn save_copy_preserves_the_original_file_type() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PUT /v1/workspaces/ws-1/files/") {
                return (
                    412,
                    r#"{"error":"revision_conflict","currentRevisionId":"rev-server"}"#.into(),
                    vec![],
                );
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let node_id = engine
            .save_file(
                "ws-1",
                None,
                None,
                "page.html",
                2,
                "<p>本地草稿</p>".as_bytes(),
            )
            .unwrap();
        assert_eq!(
            engine
                .drain(&client, "ws-1", "token")
                .await
                .unwrap()
                .conflicts,
            1
        );
        let conflict = engine.conflicts("ws-1").unwrap().remove(0);
        engine
            .resolve(&conflict.id, "save_copy", "ws-1", None, None)
            .unwrap();

        let (name, kind, revision): (String, i64, Option<String>) = engine
            .connection()
            .query_row(
                "SELECT name, kind, current_revision_id FROM nodes
                 WHERE workspace_id='ws-1' AND id <> ?1 AND id <> 'root'",
                params![node_id],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .unwrap();
        assert_eq!(name, "page（冲突副本）.html");
        assert_eq!(kind, 2, "副本必须沿用原节点类型");
        let content_type: String = engine
            .connection()
            .query_row(
                "SELECT content_type FROM revisions WHERE id=?1",
                params![revision.unwrap()],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(content_type, "text/html");
        // 队列里的创建请求也要带上正确类型，否则服务端会按 Markdown 校验失败。
        let pending = engine.pending("ws-1").unwrap();
        let payload: Value = serde_json::from_str(&pending[0].payload_json).unwrap();
        assert_eq!(payload["kind"], 2);
        assert_eq!(payload["contentType"], "text/html");
    }

    #[tokio::test]
    async fn auth_failure_stops_drain_and_keeps_pending_drafts() {
        let server = MockServer::spawn(|_| (401, r#"{"error":"invalid_token"}"#.into(), vec![]));
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        engine
            .save_file("ws-1", None, None, "a.md", 1, "草稿".as_bytes())
            .unwrap();
        let summary = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert!(summary.auth_required);
        let state: String = engine
            .connection()
            .query_row("SELECT state FROM outbox LIMIT 1", [], |row| row.get(0))
            .unwrap();
        assert_eq!(state, "auth_required");
    }

    #[test]
    fn crash_recovery_preserves_outbox_and_drafts() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("knowledge.db");
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        {
            let mut connection = db::open(&path).unwrap();
            connection
                .execute(
                    "INSERT INTO workspaces (id, name, kind, role, sync_mode, last_verified_at)
                 VALUES ('ws-1','个人空间',0,3,'full',?1)",
                    params![timestamp()],
                )
                .unwrap();
            let mut engine = OutboxEngine::new(&mut connection, &store);
            engine
                .save_file("ws-1", None, None, "草稿.md", 1, "未同步".as_bytes())
                .unwrap();
        }
        // 模拟进程重启：WAL 中的队列与本地 revision 仍然存在。
        let mut reopened = db::open(&path).unwrap();
        let engine = OutboxEngine::new(&mut reopened, &store);
        assert_eq!(engine.pending("ws-1").unwrap().len(), 1);
        let drafts: i64 = engine
            .connection()
            .query_row(
                "SELECT COUNT(*) FROM revisions WHERE source='local'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(drafts, 1);
    }

    #[test]
    fn consecutive_edits_preserve_initial_baseline_even_after_manifest_and_auth_required() {
        let (_dir, mut connection, store) = setup();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind,
                     tree_version, current_revision_id, server_revision_id, local_state)
                 VALUES ('n1','ws-1',NULL,'a.md','A.MD',1,1,'rev-A','rev-A','synced')",
                [],
            )
            .unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        engine
            .save_file("ws-1", Some("n1"), None, "a.md", 1, b"L1")
            .unwrap();
        engine
            .connection()
            .execute(
                "UPDATE outbox SET state='auth_required' WHERE node_id='n1'",
                [],
            )
            .unwrap();
        engine
            .connection()
            .execute(
                "UPDATE nodes SET server_revision_id='rev-B' WHERE id='n1'",
                [],
            )
            .unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        engine
            .save_file("ws-1", Some("n1"), None, "a.md", 1, b"L2")
            .unwrap();

        let rows: Vec<(Option<String>, String)> = engine
            .connection()
            .prepare(
                "SELECT base_revision_id, state FROM outbox WHERE node_id='n1' AND state <> 'done'",
            )
            .unwrap()
            .query_map([], |row| Ok((row.get(0)?, row.get(1)?)))
            .unwrap()
            .collect::<std::result::Result<Vec<_>, _>>()
            .unwrap();
        assert_eq!(rows.len(), 1, "连续编辑不得拆成多条 outbox 记录");
        assert_eq!(
            rows[0].0.as_deref(),
            Some("rev-A"),
            "即使服务端基线已变成 rev-B，二次编辑也必须保留原始 base_revision_id rev-A"
        );
    }

    #[tokio::test]
    async fn missing_blob_trips_circuit_breaker_without_zero_byte_put() {
        let put_hits = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let hits_clone = put_hits.clone();
        let server = MockServer::spawn(move |request| {
            if request.starts_with("PUT ") {
                hits_clone.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                return (200, r#"{"id":"n1","revisionId":"rev-0"}"#.into(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        engine
            .save_file("ws-1", None, None, "a.md", 1, b"secret content")
            .unwrap();
        // 删除所有本地密文 blob 文件，模拟本地磁盘缺失/损坏。
        let blobs_dir = dir.path().join("blobs");
        if blobs_dir.exists() {
            std::fs::remove_dir_all(&blobs_dir).unwrap();
            std::fs::create_dir_all(&blobs_dir).unwrap();
        }
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let summary = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(
            put_hits.load(std::sync::atomic::Ordering::SeqCst),
            0,
            "本地 blob 缺失/损坏时严禁向服务端发 0 字节 PUT"
        );
        assert_eq!(summary.succeeded, 0);
        let state: String = engine
            .connection()
            .query_row("SELECT state FROM outbox LIMIT 1", [], |row| row.get(0))
            .unwrap();
        assert_eq!(state, "corrupt_blob");
    }

    #[test]
    fn create_then_update_preserves_parent_id_and_infers_image_mime() {
        let (_dir, mut connection, store) = setup();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind)
                 VALUES ('folder-1','ws-1',NULL,'图片','图片',0)",
                [],
            )
            .unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let png = b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR\x00\x00\x00\x01\x00\x00\x00\x01\x08\x02\x00\x00\x00";
        let id = engine
            .save_file("ws-1", None, Some("folder-1"), "pic.png", 3, png)
            .unwrap();
        let png2 = b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR\x00\x00\x00\x02";
        engine
            .save_file("ws-1", Some(&id), None, "pic.png", 3, png2)
            .unwrap();
        let pending = engine.pending("ws-1").unwrap();
        assert_eq!(pending.len(), 1);
        let payload: Value = serde_json::from_str(&pending[0].payload_json).unwrap();
        assert_eq!(
            payload.get("parentId").and_then(Value::as_str),
            Some("folder-1"),
            "新建后更新不得把 parentId 覆盖成 null"
        );
        assert_eq!(
            payload.get("contentType").and_then(Value::as_str),
            Some("image/png"),
            "离线保存图片应识别真实 MIME 类型"
        );
    }

    #[tokio::test]
    async fn resolve_keep_server_hides_ghost_created_node_and_counts_blocked_states() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PUT /v1/workspaces/ws-1/files/") {
                return (
                    412,
                    r#"{"error":"revision_conflict","currentRevisionId":""}"#.into(),
                    vec![],
                );
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        let node_id = OutboxEngine::new(&mut connection, &store)
            .save_file("ws-1", None, None, "ghost.md", 1, b"ghost")
            .unwrap();
        OutboxEngine::new(&mut connection, &store)
            .drain(&client, "ws-1", "token")
            .await
            .unwrap();
        let conflict = OutboxEngine::new(&mut connection, &store)
            .conflicts("ws-1")
            .unwrap()
            .remove(0);
        OutboxEngine::new(&mut connection, &store)
            .resolve(&conflict.id, "keep_server", "ws-1", None, None)
            .unwrap();
        let deleted_at: Option<String> = connection
            .query_row(
                "SELECT deleted_at FROM nodes WHERE id=?1",
                params![node_id],
                |row| row.get(0),
            )
            .unwrap();
        assert!(
            deleted_at.is_some(),
            "未建成的本地幽灵节点保留服务器版本后应从本地目录移除"
        );

        connection
            .execute(
                "INSERT INTO outbox (op_id,seq,workspace_id,op_type,node_id,state,created_at,updated_at)
                 VALUES ('o-auth',99,'ws-1','update_file','n-x','auth_required','1','1')",
                [],
            )
            .unwrap();
        assert!(crate::sync::has_pending_ops(&connection, "n-x").unwrap());
        let statuses = crate::sync::statuses(&connection, 7).unwrap();
        assert_eq!(statuses[0].pending_ops, 1);
        assert_eq!(requeue_auth_required(&connection).unwrap(), 1);
        let state: String = connection
            .query_row("SELECT state FROM outbox WHERE op_id='o-auth'", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(state, "pending");
    }

    #[test]
    fn coalescing_only_merges_same_operation_type_and_keeps_earliest_baseline() {
        let (_dir, connection, _store) = setup();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind)
                 VALUES ('n1','ws-1',NULL,'a.md','A.MD',1)",
                [],
            )
            .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "update_file",
            Some("n1"),
            Some("rev-A"),
            Some(3),
            Some("hash-1"),
            &json!({ "name": "a.md", "parentId": null, "kind": 1, "bodySha256": "hash-1" })
                .to_string(),
            "1",
        )
        .unwrap();
        // 内容更新与改名必须各自独立排队，不能互相覆写 payload。
        enqueue(
            &connection,
            "ws-1",
            "rename",
            Some("n1"),
            None,
            Some(4),
            None,
            &json!({ "name": "b.md" }).to_string(),
            "2",
        )
        .unwrap();

        let rows: Vec<(String, Option<String>, Option<i64>)> = connection
            .prepare("SELECT op_type, base_revision_id, base_tree_version FROM outbox ORDER BY seq")
            .unwrap()
            .query_map([], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)))
            .unwrap()
            .collect::<std::result::Result<Vec<_>, _>>()
            .unwrap();
        assert_eq!(rows.len(), 2, "跨 op_type 不得合并");
        assert_eq!(rows[0].0, "update_file");
        assert_eq!(rows[1].0, "rename");
        assert_eq!(rows[0].1.as_deref(), Some("rev-A"));
        assert_eq!(rows[0].2, Some(3));
        assert_eq!(rows[1].2, Some(4));

        // 同类合并保留最早的 base_revision_id 与 base_tree_version。
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind)
                 VALUES ('n2','ws-1',NULL,'c.md','C.MD',1)",
                [],
            )
            .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "update_file",
            Some("n2"),
            Some("rev-1"),
            Some(7),
            Some("hash-2"),
            &json!({ "name": "c.md", "parentId": null, "kind": 1, "bodySha256": "hash-2" })
                .to_string(),
            "3",
        )
        .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "update_file",
            Some("n2"),
            Some("rev-2"),
            Some(11),
            Some("hash-3"),
            &json!({ "name": "c.md", "parentId": null, "kind": 1, "bodySha256": "hash-3" })
                .to_string(),
            "4",
        )
        .unwrap();
        let merged: (i64, Option<String>, Option<i64>) = connection
            .query_row(
                "SELECT COUNT(*), MIN(base_revision_id), MIN(base_tree_version) FROM outbox WHERE node_id='n2'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .unwrap();
        assert_eq!(merged.0, 1, "同类更新必须合并");
        assert_eq!(merged.1.as_deref(), Some("rev-1"));
        assert_eq!(merged.2, Some(7));
    }

    #[tokio::test]
    async fn keep_local_name_taken_requires_new_name_and_renames_pending_create() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PUT /v1/workspaces/ws-1/files/") {
                return (409, r#"{"error":"name_taken"}"#.into(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let node_id = engine
            .save_file("ws-1", None, None, "a.md", 1, "本地版本".as_bytes())
            .unwrap();
        assert_eq!(
            engine
                .drain(&client, "ws-1", "token")
                .await
                .unwrap()
                .conflicts,
            1
        );
        let conflict = engine.conflicts("ws-1").unwrap().remove(0);
        assert_eq!(conflict.kind, "name_taken");

        // 不给新名字时必须报错，绝不能原样重放导致 409 死循环。
        assert!(matches!(
            engine.resolve(&conflict.id, "keep_local", "ws-1", None, None),
            Err(AppError::Validation(_))
        ));
        let state: String = engine
            .connection()
            .query_row("SELECT state FROM outbox LIMIT 1", [], |row| row.get(0))
            .unwrap();
        assert_eq!(state, "conflict");

        // 指定新名字后改名为独立文件并重新入队。
        engine
            .resolve(&conflict.id, "keep_local", "ws-1", None, Some("b.md"))
            .unwrap();
        let (name, local_state): (String, String) = engine
            .connection()
            .query_row(
                "SELECT name, local_state FROM nodes WHERE id=?1",
                params![node_id],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(name, "b.md");
        assert_eq!(local_state, "queued");
        let (op_state, payload): (String, String) = engine
            .connection()
            .query_row(
                "SELECT state, payload_json FROM outbox LIMIT 1",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(op_state, "pending");
        let payload: Value = serde_json::from_str(&payload).unwrap();
        assert_eq!(payload["name"], "b.md");
    }

    #[tokio::test]
    async fn keep_local_remote_deleted_refuses_to_requeue_content_put() {
        let server = MockServer::spawn(|_| (404, "{}".into(), vec![]));
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        engine
            .save_file("ws-1", None, None, "gone.md", 1, "本地版本".as_bytes())
            .unwrap();
        assert_eq!(
            engine
                .drain(&client, "ws-1", "token")
                .await
                .unwrap()
                .conflicts,
            1
        );
        let conflict = engine.conflicts("ws-1").unwrap().remove(0);
        assert_eq!(conflict.kind, "remote_deleted");

        assert!(matches!(
            engine.resolve(&conflict.id, "keep_local", "ws-1", None, None),
            Err(AppError::Validation(_))
        ));
        let state: String = engine
            .connection()
            .query_row("SELECT state FROM outbox LIMIT 1", [], |row| row.get(0))
            .unwrap();
        assert_eq!(state, "conflict", "远端删除冲突不得把 PUT 重新置为 pending");
    }

    #[tokio::test]
    async fn chained_rename_then_move_advances_tree_baseline() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/n1") {
                let lower = request.to_ascii_lowercase();
                if lower.contains("if-match: \"v4\"") {
                    return (200, r#"{"id":"n1","treeVersion":5}"#.into(), vec![]);
                }
                if lower.contains("if-match: \"v3\"") {
                    return (200, r#"{"id":"n1","treeVersion":4}"#.into(), vec![]);
                }
                return (
                    412,
                    r#"{"error":"revision_conflict","currentVersion":9}"#.into(),
                    vec![],
                );
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind,
                     tree_version, current_revision_id, server_revision_id, local_state)
                 VALUES ('n1','ws-1','root','a.md','A.MD',1,3,'rev-A','rev-A','synced')",
                [],
            )
            .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "rename",
            Some("n1"),
            Some("rev-A"),
            Some(3),
            None,
            &json!({ "name": "b.md", "parentId": "root" }).to_string(),
            "1",
        )
        .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "move",
            Some("n1"),
            Some("rev-A"),
            Some(3),
            None,
            &json!({ "name": "b.md", "parentId": "folder-2" }).to_string(),
            "2",
        )
        .unwrap();

        let summary = OutboxEngine::new(&mut connection, &store)
            .drain(&client, "ws-1", "token")
            .await
            .unwrap();
        assert_eq!(summary.succeeded, 2);
        assert_eq!(summary.conflicts, 0, "rename -> move 不得因自身前项 412");
        assert_eq!(
            server.count("if-match: \"v4\"") + server.count("If-Match: \"v4\""),
            1
        );
        let tree_version: i64 = connection
            .query_row("SELECT tree_version FROM nodes WHERE id='n1'", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(tree_version, 5);
    }

    #[tokio::test]
    async fn chained_move_then_rename_advances_tree_baseline() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/n1") {
                let lower = request.to_ascii_lowercase();
                if lower.contains("if-match: \"v4\"") {
                    return (200, r#"{"id":"n1","treeVersion":5}"#.into(), vec![]);
                }
                if lower.contains("if-match: \"v3\"") {
                    return (200, r#"{"id":"n1","treeVersion":4}"#.into(), vec![]);
                }
                return (
                    412,
                    r#"{"error":"revision_conflict","currentVersion":9}"#.into(),
                    vec![],
                );
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind,
                     tree_version, current_revision_id, server_revision_id, local_state)
                 VALUES ('n1','ws-1','root','a.md','A.MD',1,3,'rev-A','rev-A','synced')",
                [],
            )
            .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "move",
            Some("n1"),
            Some("rev-A"),
            Some(3),
            None,
            &json!({ "name": "a.md", "parentId": "folder-2" }).to_string(),
            "1",
        )
        .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "rename",
            Some("n1"),
            Some("rev-A"),
            Some(3),
            None,
            &json!({ "name": "b.md", "parentId": "folder-2" }).to_string(),
            "2",
        )
        .unwrap();

        let summary = OutboxEngine::new(&mut connection, &store)
            .drain(&client, "ws-1", "token")
            .await
            .unwrap();
        assert_eq!(summary.succeeded, 2);
        assert_eq!(summary.conflicts, 0, "move -> rename 不得因自身前项 412");
        let tree_version: i64 = connection
            .query_row("SELECT tree_version FROM nodes WHERE id='n1'", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(tree_version, 5);
    }

    #[tokio::test]
    async fn interleaved_update_file_advances_revision_baseline() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PUT /v1/workspaces/ws-1/files/nodes/n2/content") {
                let lower = request.to_ascii_lowercase();
                if lower.contains("if-match: \"revb\"") {
                    return (200, r#"{"id":"n2","revisionId":"revC"}"#.into(), vec![]);
                }
                if lower.contains("if-match: \"reva\"") {
                    return (200, r#"{"id":"n2","revisionId":"revB"}"#.into(), vec![]);
                }
                return (
                    412,
                    r#"{"error":"revision_conflict","currentRevisionId":"revZ"}"#.into(),
                    vec![],
                );
            }
            if request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/n2") {
                if request.to_ascii_lowercase().contains("if-match: \"v1\"") {
                    return (200, r#"{"id":"n2","treeVersion":2}"#.into(), vec![]);
                }
                return (
                    412,
                    r#"{"error":"revision_conflict","currentVersion":9}"#.into(),
                    vec![],
                );
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        let meta = store.put(b"draft body", true).unwrap();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind,
                     tree_version, current_revision_id, server_revision_id, local_state)
                 VALUES ('n2','ws-1','root','c.md','C.MD',1,1,'revA','revA','synced')",
                [],
            )
            .unwrap();
        let payload = json!({
            "name": "c.md",
            "parentId": null,
            "kind": 1,
            "bodySha256": meta.sha256,
            "contentType": "text/markdown",
        })
        .to_string();
        enqueue(
            &connection,
            "ws-1",
            "update_file",
            Some("n2"),
            Some("revA"),
            Some(1),
            Some(&meta.sha256),
            &payload,
            "1",
        )
        .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "rename",
            Some("n2"),
            Some("revA"),
            Some(1),
            None,
            &json!({ "name": "d.md", "parentId": null }).to_string(),
            "2",
        )
        .unwrap();
        // 第二次正文修改仍以最初基线入队；前项确认后必须推进到 revB。
        enqueue(
            &connection,
            "ws-1",
            "update_file",
            Some("n2"),
            Some("revA"),
            Some(1),
            Some(&meta.sha256),
            &payload,
            "3",
        )
        .unwrap();

        let summary = OutboxEngine::new(&mut connection, &store)
            .drain(&client, "ws-1", "token")
            .await
            .unwrap();
        assert_eq!(summary.succeeded, 3);
        assert_eq!(summary.conflicts, 0, "正文修改整链不得因自身前项 412");
        assert_eq!(
            server.count("if-match: \"revB\"") + server.count("If-Match: \"revB\""),
            1
        );
        let done: i64 = connection
            .query_row(
                "SELECT COUNT(*) FROM outbox WHERE state='done'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(done, 3);
    }

    #[tokio::test]
    async fn keep_local_name_taken_for_move_applies_new_name_with_target_parent() {
        let attempt = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let attempt_clone = attempt.clone();
        let server = MockServer::spawn(move |request| {
            if request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/n1") {
                let attempt = attempt_clone.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                if attempt == 0 {
                    return (409, r#"{"error":"name_taken"}"#.into(), vec![]);
                }
                let has_new_name = request.contains("\"name\":\"b.md\"");
                let has_target_parent = request.contains("\"parentId\":\"folder-2\"");
                if has_new_name && has_target_parent {
                    return (200, r#"{"id":"n1","treeVersion":4}"#.into(), vec![]);
                }
                return (422, r#"{"error":"invalid_move"}"#.into(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind,
                     tree_version, current_revision_id, server_revision_id, local_state)
                 VALUES ('n1','ws-1','root','a.md','A.MD',1,3,'revA','revA','synced')",
                [],
            )
            .unwrap();
        // move 的 payload 只带目标父节点（旧实现的请求分支不发送 name）。
        enqueue(
            &connection,
            "ws-1",
            "move",
            Some("n1"),
            Some("revA"),
            Some(3),
            None,
            &json!({ "parentId": "folder-2" }).to_string(),
            "1",
        )
        .unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        assert_eq!(
            engine
                .drain(&client, "ws-1", "token")
                .await
                .unwrap()
                .conflicts,
            1
        );
        let conflict = engine.conflicts("ws-1").unwrap().remove(0);
        assert_eq!(conflict.kind, "name_taken");
        assert_eq!(conflict.file_name, "a.md");

        engine
            .resolve(&conflict.id, "keep_local", "ws-1", None, Some("b.md"))
            .unwrap();
        let (name, payload): (String, String) = engine
            .connection()
            .query_row(
                "SELECT n.name, o.payload_json FROM nodes n JOIN outbox o ON o.node_id=n.id
                 WHERE n.id='n1' AND o.state='pending'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(name, "b.md");
        let payload: Value = serde_json::from_str(&payload).unwrap();
        assert_eq!(payload["name"], "b.md");
        assert_eq!(payload["parentId"], "folder-2");

        let summary = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(
            summary.succeeded, 1,
            "改名后的 move 必须带 name + parentId 成功重放"
        );
        assert_eq!(summary.conflicts, 0);
    }

    #[tokio::test]
    async fn save_copy_cleans_ghost_created_node_and_rejects_duplicate_sibling_name() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PUT /v1/workspaces/ws-1/files/") {
                return (409, r#"{"error":"name_taken"}"#.into(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let node_id = engine
            .save_file("ws-1", None, None, "a.md", 1, "本地版本".as_bytes())
            .unwrap();
        engine.drain(&client, "ws-1", "token").await.unwrap();
        let conflict = engine.conflicts("ws-1").unwrap().remove(0);

        // 同级已存在默认副本名时拒绝，避免制造同名文件。
        let duplicate_name = "a（冲突副本）.md";
        engine
            .connection()
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind)
                 VALUES ('dup','ws-1',NULL,?1,?2,1)",
                params![duplicate_name, path_rules::normalize_name(duplicate_name)],
            )
            .unwrap();
        assert!(matches!(
            engine.resolve(&conflict.id, "save_copy", "ws-1", None, None),
            Err(AppError::Validation(_))
        ));
        engine
            .connection()
            .execute("DELETE FROM nodes WHERE id='dup'", [])
            .unwrap();

        engine
            .resolve(&conflict.id, "save_copy", "ws-1", None, None)
            .unwrap();
        // 从未创建成功的原节点必须从目录与全文索引中清理，不能留下幽灵节点。
        let (deleted_at, current_revision): (Option<String>, Option<String>) = engine
            .connection()
            .query_row(
                "SELECT deleted_at, current_revision_id FROM nodes WHERE id=?1",
                params![node_id],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert!(deleted_at.is_some());
        assert!(current_revision.is_none());
        let ghost_fts: i64 = engine
            .connection()
            .query_row(
                "SELECT COUNT(*) FROM search_fts WHERE node_id=?1",
                params![node_id],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(ghost_fts, 0);
        let copy_count: i64 = engine
            .connection()
            .query_row(
                "SELECT COUNT(*) FROM nodes WHERE workspace_id='ws-1' AND deleted_at IS NULL
                   AND id <> 'root'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(copy_count, 1);
    }

    fn insert_tracked_node(connection: &Connection, id: &str, name: &str, tree_version: i64) {
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind,
                     tree_version, current_revision_id, server_revision_id, local_state)
                 VALUES (?1,'ws-1','root',?2,?3,1,?4,'rev-x','rev-x','synced')",
                params![id, name, name.to_uppercase(), tree_version],
            )
            .unwrap();
    }

    // SOL-R2-08: a retrying rename must not let the same node's move overtake it, while an
    // unrelated node still drains in the same pass.
    #[tokio::test]
    async fn retrying_rename_defers_same_node_move_until_it_succeeds() {
        use std::sync::atomic::{AtomicUsize, Ordering};
        use std::sync::Arc;

        let rename_attempts = Arc::new(AtomicUsize::new(0));
        let server = MockServer::spawn({
            let rename_attempts = Arc::clone(&rename_attempts);
            move |request| {
                if request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/n1") {
                    let attempt = rename_attempts.fetch_add(1, Ordering::SeqCst);
                    if attempt == 0 {
                        return (503, "{}".into(), vec![]);
                    }
                    let lower = request.to_ascii_lowercase();
                    if lower.contains("if-match: \"v4\"") {
                        return (200, r#"{"id":"n1","treeVersion":5}"#.into(), vec![]);
                    }
                    return (200, r#"{"id":"n1","treeVersion":4}"#.into(), vec![]);
                }
                if request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/n2") {
                    return (200, r#"{"id":"n2","treeVersion":2}"#.into(), vec![]);
                }
                (404, "{}".into(), vec![])
            }
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        insert_tracked_node(&connection, "n1", "a.md", 3);
        insert_tracked_node(&connection, "n2", "b.md", 1);
        enqueue(
            &connection,
            "ws-1",
            "rename",
            Some("n1"),
            Some("rev-x"),
            Some(3),
            None,
            &json!({ "name": "c.md", "parentId": "root" }).to_string(),
            "1",
        )
        .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "move",
            Some("n1"),
            Some("rev-x"),
            Some(3),
            None,
            &json!({ "parentId": "docs" }).to_string(),
            "2",
        )
        .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "rename",
            Some("n2"),
            Some("rev-x"),
            Some(1),
            None,
            &json!({ "name": "d.md", "parentId": "root" }).to_string(),
            "3",
        )
        .unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);

        let first = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(first.retried, 1);
        assert_eq!(first.succeeded, 1, "不相关节点必须继续排空");
        assert_eq!(first.deferred, 1, "同节点后续 move 必须延后");
        let move_state: String = engine
            .connection()
            .query_row(
                "SELECT state FROM outbox WHERE op_type='move' AND node_id='n1'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(move_state, "pending", "被延后的 move 不得改成失败状态");

        let second = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(second.succeeded, 2);
        assert_eq!(second.deferred, 0);
        let n1_requests = server
            .all()
            .into_iter()
            .filter(|request| request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/n1"))
            .collect::<Vec<_>>();
        assert_eq!(n1_requests.len(), 3);
        assert!(n1_requests[1].contains("c.md"), "先发送 rename");
        assert!(n1_requests[2].contains("docs"), "move 只能排在 rename 之后");
        let (tree_version, pending): (i64, i64) = engine
            .connection()
            .query_row(
                "SELECT n.tree_version, (SELECT COUNT(*) FROM outbox o WHERE o.node_id='n1'
                     AND o.state<>'done') FROM nodes n WHERE n.id='n1'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(tree_version, 5);
        assert_eq!(pending, 0);
    }

    // SOL-R2-08: a conflicted rename keeps the same node's move deferred over repeated drains
    // (including a database reopen) until the conflict is explicitly resolved.
    // SOL-R3-11: a dependency-deferred row must act as its node's queue head, both inside one
    // drain and after a database reopen, so a same-node op without `depends_on` cannot overtake it.
    #[tokio::test]
    async fn dependency_deferred_row_blocks_same_node_successors_across_restarts() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/") {
                return (200, r#"{"treeVersion":4}"#.into(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, path, store) = {
            let dir = tempfile::tempdir().unwrap();
            let path = dir.path().join("knowledge.db");
            let connection = db::open(&path).unwrap();
            let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
            connection
                .execute(
                    "INSERT INTO workspaces (id, name, kind, role, sync_mode, last_verified_at)
                     VALUES ('ws-1','个人空间',0,3,'full',?1)",
                    params![timestamp()],
                )
                .unwrap();
            insert_tracked_node(&connection, "node_1", "a.md", 3);
            insert_tracked_node(&connection, "node_2", "b.md", 1);
            insert_tracked_node(&connection, "node_3", "c.md", 1);
            // op A: blocked by its own unresolved dependency.
            let op_a = enqueue(
                &connection,
                "ws-1",
                "rename",
                Some("node_1"),
                Some("rev-x"),
                Some(3),
                None,
                &json!({ "name": "a-renamed.md", "parentId": "root" }).to_string(),
                "1",
            )
            .unwrap();
            // op B1: depends on op A; op B2: same node, no explicit dependency.
            let op_b1 = enqueue(
                &connection,
                "ws-1",
                "rename",
                Some("node_2"),
                Some("rev-x"),
                Some(1),
                None,
                &json!({ "name": "b1.md", "parentId": "root" }).to_string(),
                "2",
            )
            .unwrap();
            enqueue(
                &connection,
                "ws-1",
                "move",
                Some("node_2"),
                Some("rev-x"),
                Some(1),
                None,
                &json!({ "parentId": "docs" }).to_string(),
                "3",
            )
            .unwrap();
            enqueue(
                &connection,
                "ws-1",
                "rename",
                Some("node_3"),
                Some("rev-x"),
                Some(1),
                None,
                &json!({ "name": "c-renamed.md", "parentId": "root" }).to_string(),
                "4",
            )
            .unwrap();
            connection
                .execute(
                    "UPDATE outbox SET depends_on='unresolved-gate' WHERE op_id=?1",
                    params![op_a],
                )
                .unwrap();
            connection
                .execute(
                    "UPDATE outbox SET depends_on=?2 WHERE op_id=?1",
                    params![op_b1, op_a],
                )
                .unwrap();
            (dir, path, store)
        };

        {
            let mut connection = db::open(&path).unwrap();
            let mut engine = OutboxEngine::new(&mut connection, &store);
            let first = engine.drain(&client, "ws-1", "token").await.unwrap();
            assert_eq!(
                first.succeeded, 1,
                "first drain must send only the unrelated node"
            );
            assert_eq!(first.deferred, 3, "A, B1 and B2 must all defer");
            let requests = server.all();
            assert_eq!(
                requests.len(),
                1,
                "only op C may reach the server: {requests:?}"
            );
            assert!(requests[0].contains("/nodes/node_3"), "{requests:?}");
        }

        // Simulated restart: B1 is still pending on node_2, so B2 must stay blocked from SQLite.
        let mut connection = db::open(&path).unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let second = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(second.succeeded, 0);
        assert_eq!(second.deferred, 3);
        assert_eq!(
            server.count("PATCH /v1/workspaces/ws-1/files/nodes/node_2"),
            0,
            "a reopened database must not let B2 overtake the dependency-deferred B1"
        );

        // Let op A's dependency resolve: A, then B1, then B2 must execute in sequence.
        engine
            .connection()
            .execute(
                "UPDATE outbox SET depends_on=NULL WHERE node_id='node_1'",
                [],
            )
            .unwrap();
        let third = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(third.succeeded, 3);
        assert_eq!(third.deferred, 0);
        let node_2_requests = server
            .all()
            .into_iter()
            .filter(|request| request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/node_2"))
            .collect::<Vec<_>>();
        assert_eq!(node_2_requests.len(), 2);
        assert!(
            node_2_requests[0].contains("b1.md"),
            "B1 must precede B2: {node_2_requests:?}"
        );
        assert!(
            node_2_requests[1].contains("docs"),
            "B2 must follow B1: {node_2_requests:?}"
        );
    }

    #[tokio::test]
    async fn conflicted_rename_defers_same_node_move_across_drains() {
        use std::sync::atomic::{AtomicUsize, Ordering};
        use std::sync::Arc;

        let n1_attempts = Arc::new(AtomicUsize::new(0));
        let server = MockServer::spawn({
            let n1_attempts = Arc::clone(&n1_attempts);
            move |request| {
                if request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/n1") {
                    if n1_attempts.fetch_add(1, Ordering::SeqCst) == 0 {
                        return (
                            412,
                            r#"{"error":"revision_conflict","currentRevisionId":"rev-srv"}"#.into(),
                            vec![],
                        );
                    }
                    return (200, r#"{"id":"n1","treeVersion":4}"#.into(), vec![]);
                }
                if request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/n2") {
                    return (200, r#"{"id":"n2","treeVersion":2}"#.into(), vec![]);
                }
                (404, "{}".into(), vec![])
            }
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, path, store) = {
            let dir = tempfile::tempdir().unwrap();
            let path = dir.path().join("knowledge.db");
            let connection = db::open(&path).unwrap();
            let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
            connection
                .execute(
                    "INSERT INTO workspaces (id, name, kind, role, sync_mode, last_verified_at)
                     VALUES ('ws-1','个人空间',0,3,'full',?1)",
                    params![timestamp()],
                )
                .unwrap();
            insert_tracked_node(&connection, "n1", "a.md", 3);
            insert_tracked_node(&connection, "n2", "b.md", 1);
            enqueue(
                &connection,
                "ws-1",
                "rename",
                Some("n1"),
                Some("rev-x"),
                Some(3),
                None,
                &json!({ "name": "c.md", "parentId": "root" }).to_string(),
                "1",
            )
            .unwrap();
            enqueue(
                &connection,
                "ws-1",
                "move",
                Some("n1"),
                Some("rev-x"),
                Some(3),
                None,
                &json!({ "parentId": "docs" }).to_string(),
                "2",
            )
            .unwrap();
            enqueue(
                &connection,
                "ws-1",
                "rename",
                Some("n2"),
                Some("rev-x"),
                Some(1),
                None,
                &json!({ "name": "d.md", "parentId": "root" }).to_string(),
                "3",
            )
            .unwrap();
            (dir, path, store)
        };

        {
            let mut connection = db::open(&path).unwrap();
            let mut engine = OutboxEngine::new(&mut connection, &store);
            let first = engine.drain(&client, "ws-1", "token").await.unwrap();
            assert_eq!(first.conflicts, 1);
            assert_eq!(first.succeeded, 1);
            assert_eq!(first.deferred, 1);
        }

        // Simulated restart: the blocked predecessor lives in SQLite, not in drain memory.
        let mut connection = db::open(&path).unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let second = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(second.deferred, 1, "重开数据库后仍不得越过冲突前项");
        assert_eq!(
            server.count("PATCH /v1/workspaces/ws-1/files/nodes/n1"),
            1,
            "冲突未解决时不得重发同节点前项"
        );

        let conflict = engine.conflicts("ws-1").unwrap().remove(0);
        engine
            .resolve(&conflict.id, "keep_server", "ws-1", None, None)
            .unwrap();
        let third = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(third.succeeded, 1, "冲突解决后同节点 move 才能发送");
        let move_state: String = engine
            .connection()
            .query_row(
                "SELECT state FROM outbox WHERE op_type='move' AND node_id='n1'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(move_state, "done");
    }

    // SOL-R2-09: a locally edited file whose remote parent subtree was tombstoned cannot be copied
    // back into the vanished folder; an explicit valid destination is required and used.
    #[tokio::test]
    async fn save_copy_rejects_a_tombstoned_parent_and_uses_the_selected_folder() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PUT /v1/workspaces/ws-1/files/") {
                return (
                    412,
                    r#"{"error":"revision_conflict","currentRevisionId":"rev-server"}"#.into(),
                    vec![],
                );
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let _client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind, local_state)
                 VALUES ('folder','ws-1','root','文档','文档',0,'synced')",
                [],
            )
            .unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let node_id = engine
            .save_file(
                "ws-1",
                None,
                Some("folder"),
                "a.md",
                1,
                "本地草稿".as_bytes(),
            )
            .unwrap();
        engine
            .connection()
            .execute(
                "UPDATE nodes SET deleted_at=?2 WHERE id='folder'",
                params![node_id, timestamp()],
            )
            .unwrap();
        let local_hash: String = engine
            .connection()
            .query_row(
                "SELECT sha256 FROM revisions WHERE node_id=?1",
                params![node_id],
                |row| row.get(0),
            )
            .unwrap();
        engine
            .connection()
            .execute(
                "INSERT INTO conflicts (id, workspace_id, node_id, kind, base_revision_id,
                     local_sha256, created_at)
                 VALUES ('c1','ws-1',?1,'content',NULL,?2,?3)",
                params![node_id, local_hash, timestamp()],
            )
            .unwrap();
        engine
            .connection()
            .execute(
                "UPDATE nodes SET local_state='conflict' WHERE id=?1",
                params![node_id],
            )
            .unwrap();
        // 原父目录已墓碑化：沿用原目录必须被明确拒绝，而不是静默写到根目录。
        assert!(matches!(
            engine.resolve("c1", "save_copy", "ws-1", None, None),
            Err(AppError::Validation(_))
        ));
        assert!(
            engine
                .pending("ws-1")
                .unwrap()
                .iter()
                .all(|op| !op.payload_json.contains("冲突副本")),
            "被拒绝的副本不得产生待发操作"
        );
        // 用户显式选择工作空间根目录后，副本落在所选目录。
        engine
            .connection()
            .execute(
                "INSERT INTO conflicts (id, workspace_id, node_id, kind, base_revision_id,
                     local_sha256, created_at)
                 VALUES ('c2','ws-1',?1,'content',NULL,?2,?3)",
                params![node_id, local_hash, timestamp()],
            )
            .unwrap();
        engine
            .connection()
            .execute(
                "UPDATE nodes SET local_state='conflict' WHERE id=?1",
                params![node_id],
            )
            .unwrap();
        engine
            .resolve("c2", "save_copy", "ws-1", Some("root"), None)
            .unwrap();
        let (parent, pending): (Option<String>, i64) = engine
            .connection()
            .query_row(
                "SELECT parent_id, (SELECT COUNT(*) FROM outbox WHERE payload_json LIKE '%冲突副本%')
                   FROM nodes WHERE workspace_id='ws-1' AND name LIKE '%冲突副本%'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(parent.as_deref(), Some("root"));
        assert_eq!(pending, 1);
    }

    // SOL-R2-09: replay builds the path from the selected destination folder, and refuses an
    // incomplete or tombstoned ancestor chain instead of falling back to a root-relative path.
    #[tokio::test]
    async fn replay_uses_selected_folder_and_refuses_incomplete_ancestors() {
        let server = MockServer::spawn(|_| (201, r#"{"id":"srv-copy"}"#.into(), vec![]));
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind, local_state)
                 VALUES ('docs','ws-1','root','docs','DOCS',0,'synced'),
                        ('ghost','ws-1','root','ghost','GHOST',0,'synced')",
                [],
            )
            .unwrap();
        let hash = store.put(b"copy body", true).unwrap().sha256;
        enqueue(
            &connection,
            "ws-1",
            "create_file",
            Some("copy-1"),
            None,
            None,
            Some(&hash),
            &json!({ "name": "a（冲突副本）.md", "parentId": "docs", "kind": 1,
                "bodySha256": hash, "contentType": "text/markdown" })
            .to_string(),
            "1",
        )
        .unwrap();
        enqueue(
            &connection,
            "ws-1",
            "create_file",
            Some("copy-2"),
            None,
            None,
            Some(&hash),
            &json!({ "name": "b（冲突副本）.md", "parentId": "ghost", "kind": 1,
                "bodySha256": hash, "contentType": "text/markdown" })
            .to_string(),
            "2",
        )
        .unwrap();
        connection
            .execute(
                "UPDATE nodes SET deleted_at=?1 WHERE id='ghost'",
                params![timestamp()],
            )
            .unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let summary = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(summary.succeeded, 1, "有效目录的副本必须正常重放");
        assert_eq!(summary.failed, 1, "墓碑化祖先链必须显式失败");
        let requests = server.all();
        assert_eq!(requests.len(), 1);
        assert!(
            requests[0].starts_with("PUT /v1/workspaces/ws-1/files/docs/a"),
            "副本必须落在所选目录: {}",
            requests[0].lines().next().unwrap_or_default()
        );
    }

    // SOL-R3-12: the labeled workspace-root destination carries the real root ID; resolving the
    // copy against it must place the local node under root and replay into the server root.
    #[tokio::test]
    async fn save_copy_to_the_real_root_id_replays_into_the_server_root() {
        let server = MockServer::spawn(|_| {
            (
                201,
                r#"{"id":"srv-root-copy","revisionId":"rev-1"}"#.into(),
                vec![],
            )
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let (_dir, mut connection, store) = setup();
        connection
            .execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind, local_state)
                 VALUES ('folder','ws-1','root','docs','DOCS',0,'synced')",
                [],
            )
            .unwrap();
        let mut engine = OutboxEngine::new(&mut connection, &store);
        let node_id = engine
            .save_file(
                "ws-1",
                None,
                Some("folder"),
                "a.md",
                1,
                "本地草稿".as_bytes(),
            )
            .unwrap();
        // The original parent vanished; the dialog must choose the labeled root entry.
        engine
            .connection()
            .execute(
                "UPDATE nodes SET deleted_at=?2 WHERE id='folder'",
                params![node_id, timestamp()],
            )
            .unwrap();
        let local_hash: String = engine
            .connection()
            .query_row(
                "SELECT sha256 FROM revisions WHERE node_id=?1",
                params![node_id],
                |row| row.get(0),
            )
            .unwrap();
        engine
            .connection()
            .execute(
                "INSERT INTO conflicts (id, workspace_id, node_id, kind, base_revision_id,
                     local_sha256, created_at)
                 VALUES ('c-root','ws-1',?1,'content',NULL,?2,?3)",
                params![node_id, local_hash, timestamp()],
            )
            .unwrap();
        engine
            .connection()
            .execute(
                "UPDATE nodes SET local_state='conflict' WHERE id=?1",
                params![node_id],
            )
            .unwrap();

        engine
            .resolve(
                "c-root",
                "save_copy",
                "ws-1",
                Some("root"),
                Some("a-root-copy.md"),
            )
            .unwrap();
        let parent: Option<String> = engine
            .connection()
            .query_row(
                "SELECT parent_id FROM nodes WHERE workspace_id='ws-1' AND name='a-root-copy.md'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(
            parent.as_deref(),
            Some("root"),
            "本地副本必须挂在真实根节点下"
        );

        let summary = engine.drain(&client, "ws-1", "token").await.unwrap();
        assert_eq!(summary.succeeded, 1);
        let requests = server.all();
        assert_eq!(requests.len(), 1);
        assert!(
            requests[0].starts_with("PUT /v1/workspaces/ws-1/files/")
                && !requests[0].starts_with("PUT /v1/workspaces/ws-1/files/docs/")
                && requests[0].contains("a-root-copy.md"),
            "副本必须直接创建在服务端根目录: {}",
            requests[0].lines().next().unwrap_or_default()
        );
    }
}
