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
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Manifest {
    pub workspace_id: String,
    pub name: String,
    #[serde(default)]
    pub description: String,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub metadata_version: i64,
    pub role: i64,
    #[serde(default)]
    pub is_public: bool,
    #[serde(default)]
    pub nodes: Vec<ManifestNode>,
    #[serde(default)]
    pub cache_revocation_digests: Option<HashSet<String>>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ManifestNode {
    pub id: String,
    pub parent_id: Option<String>,
    pub name: String,
    pub kind: i64,
    #[serde(default)]
    pub description: String,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub tree_version: i64,
    #[serde(default)]
    pub sort_order: i64,
    pub current_revision_id: Option<String>,
    pub revision: Option<ManifestRevision>,
    pub generated: Option<ManifestGenerated>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ManifestRevision {
    pub id: String,
    pub sha256: String,
    pub length: i64,
    pub content_type: String,
    pub created_at: String,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ManifestGenerated {
    pub summary: Option<String>,
    #[serde(default)]
    pub tags: Vec<String>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WorkspaceSummary {
    pub id: String,
    pub name: String,
    #[serde(default)]
    pub description: String,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub metadata_version: i64,
    #[serde(default)]
    pub kind: i64,
    #[serde(default)]
    pub is_public: bool,
    #[serde(default)]
    pub role: i64,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SyncStatus {
    pub id: String,
    pub name: String,
    pub sync_mode: String,
    pub local_state: String,
    pub last_verified_at: Option<String>,
    pub manifest_etag: Option<String>,
    pub pending_ops: i64,
    /// 离线租约内且未被撤销：只有这种情况下本地缓存才允许离线读（§7.5）。
    pub offline_available: bool,
}

pub enum ManifestFetch {
    NotModified,
    AccessLost,
    Restricted,
    RetryAfter(u64),
    Updated {
        etag: String,
        manifest: Box<Manifest>,
    },
}

#[derive(Clone, Copy)]
pub enum SyncPhase {
    Initial,
    Incremental,
}

fn add_sync_phase(headers: &mut Vec<(String, String)>, phase: Option<SyncPhase>, resumed: bool) {
    if let Some(phase) = phase {
        let value = match (phase, resumed) {
            (SyncPhase::Initial, false) => "initial",
            (SyncPhase::Incremental, false) => "incremental",
            (SyncPhase::Initial, true) => "initial_resume",
            (SyncPhase::Incremental, true) => "incremental_resume",
        };
        headers.push(("X-Knowledge-Sync-Phase".into(), value.into()));
    }
}

#[derive(Debug, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ApplySummary {
    pub upserted: usize,
    pub deleted: usize,
    pub conflicts: usize,
    pub online_only: usize,
}

fn now_seconds() -> String {
    now_timestamp().to_string()
}

fn now_timestamp() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs() as i64
}

/// 供其它模块写入数据库时间戳（统一 Unix 秒字符串，便于租约比较）。
pub fn now_seconds_public() -> String {
    now_seconds()
}

const DEFAULT_MANIFEST_MAX_BYTES: i64 = 8 * 1024 * 1024;
const DEFAULT_MANIFEST_MAX_NODES: i64 = 20_000;

/// 拉取清单（§7.1）。304 表示本地快照仍有效；403/404 表示权限撤销，必须清缓存。
pub async fn fetch_manifest(
    client: &ApiClient,
    token: &str,
    workspace_id: &str,
    etag: Option<&str>,
) -> Result<ManifestFetch> {
    fetch_manifest_with_limits(
        client,
        token,
        workspace_id,
        etag,
        DEFAULT_MANIFEST_MAX_BYTES,
        DEFAULT_MANIFEST_MAX_NODES,
        None,
    )
    .await
}

pub async fn fetch_manifest_with_limits(
    client: &ApiClient,
    token: &str,
    workspace_id: &str,
    etag: Option<&str>,
    max_bytes: i64,
    max_nodes: i64,
    phase: Option<SyncPhase>,
) -> Result<ManifestFetch> {
    let path = format!("/v1/workspaces/{workspace_id}/sync/manifest");
    let mut headers = vec![(
        "X-Knowledge-Cache-Policy".into(),
        "classification-v1".into(),
    )];
    add_sync_phase(&mut headers, phase, false);
    if let Some(value) = etag {
        headers.push(("If-None-Match".into(), value.to_string()));
    }
    let response = client
        .request(Method::GET, &path, Some(token), &headers, Vec::new())
        .await?;
    match response.status {
        304 => Ok(ManifestFetch::NotModified),
        401 => Err(AppError::AuthRequired),
        403 if serde_json::from_slice::<serde_json::Value>(&response.body)
            .ok()
            .is_some_and(|problem| problem["error"] == "restricted_content") =>
        {
            Ok(ManifestFetch::Restricted)
        }
        403 | 404 => Ok(ManifestFetch::AccessLost),
        429 => Ok(ManifestFetch::RetryAfter(retry_seconds(&response))),
        200 => {
            if max_bytes >= 0 && response.body.len() as i64 > max_bytes {
                return Err(AppError::Validation("同步清单体积超过策略上限。".into()));
            }
            let etag = response.header("etag").unwrap_or_default().to_string();
            let manifest: Manifest = serde_json::from_slice(&response.body)
                .map_err(|error| AppError::Api(format!("清单解析失败：{error}")))?;
            if max_nodes >= 0 && manifest.nodes.len() as i64 > max_nodes {
                return Err(AppError::Validation(
                    "同步清单节点数量超过策略上限。".into(),
                ));
            }
            Ok(ManifestFetch::Updated {
                etag,
                manifest: Box::new(manifest),
            })
        }
        status => Err(AppError::Api(format!("清单请求失败：{status}"))),
    }
}

/// 可见工作空间列表（§7.1 步骤 1）：权限判定以服务端为准，本地只做对账。
pub async fn fetch_workspaces(client: &ApiClient, token: &str) -> Result<Vec<WorkspaceSummary>> {
    let response = client
        .request(Method::GET, "/v1/workspaces", Some(token), &[], Vec::new())
        .await?;
    match response.status {
        200 => parse_workspaces(&response.body),
        401 | 403 => Err(AppError::AuthRequired),
        status => Err(AppError::Api(format!("工作空间列表请求失败：{status}"))),
    }
}

fn parse_workspaces(body: &[u8]) -> Result<Vec<WorkspaceSummary>> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Listing {
        default_workspace_id: String,
        workspaces: Vec<WorkspaceSummary>,
    }
    #[cfg(test)]
    if body.first() == Some(&b'[') {
        return Ok(serde_json::from_slice(body)?);
    }
    let mut result: Listing = serde_json::from_slice(body)
        .map_err(|error| AppError::Api(format!("工作空间列表解析失败：{error}")))?;
    for workspace in &mut result.workspaces {
        workspace.kind = i64::from(workspace.id != result.default_workspace_id);
        workspace.role = 4; // All visible Cairn workspaces belong to LocalOwner.
    }
    Ok(result.workspaces)
}

pub async fn fetch_revision_content(
    client: &ApiClient,
    token: &str,
    workspace_id: &str,
    revision_id: &str,
    phase: Option<SyncPhase>,
) -> Result<Vec<u8>> {
    let path = format!("/v1/workspaces/{workspace_id}/revisions/{revision_id}/content");
    let mut headers = Vec::new();
    add_sync_phase(&mut headers, phase, false);
    let response = client
        .request(Method::GET, &path, Some(token), &headers, Vec::new())
        .await?;
    if response.status != 200 {
        if response.status == 401 {
            return Err(AppError::AuthRequired);
        }
        if response.status == 429 {
            return Err(AppError::ReadRateLimited(retry_seconds(&response)));
        }
        return Err(AppError::Api(format!("内容下载失败：{}", response.status)));
    }
    Ok(response.body)
}

/// 待下载的 Blob（§7.1 步骤 4）。`rusqlite::Connection` 不是 `Sync`，因此下载
/// 被拆成「登记 → 网络 → 落库」三段，异步段完全不持有数据库连接。
#[derive(Debug, Clone)]
pub struct MissingBlob {
    pub node_id: String,
    pub revision_id: String,
    pub hash: String,
    pub is_text: bool,
    pub length: i64,
}

/// 按空间同步范围与节点类型判断是否允许预下载（FA-14）：
/// - `full`：预下载文档与图片（`kind 1|2|3`），`Asset(4)` 仅保留元数据不预下载；
/// - `text`：仅预下载纯文本文档（`kind 1|2`），图片与 `Asset(4)` 均保持仅在线；
/// - `none`：不预下载。
pub fn should_prefetch_kind(sync_mode: &str, kind: i64) -> bool {
    match sync_mode {
        "full" => matches!(kind, 1..=3),
        "text" => matches!(kind, 1 | 2),
        _ => false,
    }
}

fn workspace_sync_mode(connection: &Connection, workspace_id: &str) -> Result<String> {
    let mode: Option<String> = connection
        .query_row(
            "SELECT sync_mode FROM workspaces WHERE id=?1",
            params![workspace_id],
            |row| row.get(0),
        )
        .optional()?;
    Ok(mode.unwrap_or_else(|| "full".to_string()))
}

#[derive(Debug, Default)]
pub struct DownloadOutcome {
    pub stored: Vec<(String, i64)>,
    pub quota_exceeded: bool,
    pub network_offline: bool,
    pub mode_changed: bool,
    pub retry_after_seconds: Option<u64>,
}

pub(crate) fn ensure_pull_mode(
    connection: &Connection,
    workspace_id: &str,
    expected_mode: &str,
) -> Result<bool> {
    if expected_mode == "none" {
        return Ok(false);
    }
    let live: Option<String> = connection
        .query_row(
            "SELECT sync_mode FROM workspaces WHERE id=?1",
            params![workspace_id],
            |row| row.get(0),
        )
        .optional()?;
    Ok(live.as_deref() == Some(expected_mode))
}

pub const MAX_SEGMENT_BYTES: usize = 2 * 1024 * 1024;

fn retry_seconds(response: &crate::api::ApiResponse) -> u64 {
    response
        .header("retry-after")
        .and_then(|text| text.parse::<u64>().ok())
        .unwrap_or(60)
        .clamp(1, 86_400)
}

pub fn retry_delay(connection: &Connection, workspace_id: &str) -> Result<Option<u64>> {
    let retry_at: Option<i64> = connection
        .query_row(
            "SELECT retry_at FROM sync_read_delays WHERE workspace_id=?1",
            [workspace_id],
            |row| row.get(0),
        )
        .optional()?;
    Ok(retry_at
        .and_then(|at| at.checked_sub(now_timestamp()))
        .filter(|seconds| *seconds > 0)
        .map(|seconds| seconds as u64))
}

pub fn remember_retry(connection: &Connection, workspace_id: &str, seconds: u64) -> Result<()> {
    connection.execute(
        "INSERT INTO sync_read_delays(workspace_id,retry_at) VALUES (?1,?2)
         ON CONFLICT(workspace_id) DO UPDATE SET retry_at=excluded.retry_at",
        params![workspace_id, now_timestamp().saturating_add(seconds as i64)],
    )?;
    Ok(())
}

fn remove_stale_segments(
    connection: &Connection,
    workspace: &str,
    plan: &[MissingBlob],
) -> Result<()> {
    let keys: Vec<String> = connection
        .prepare("SELECT DISTINCT revision_id FROM sync_read_segments WHERE workspace_id=?1")?
        .query_map([workspace], |row| row.get(0))?
        .collect::<std::result::Result<_, _>>()?;
    for revision in keys {
        if !plan.iter().any(|item| item.revision_id == revision) {
            clear_segments(connection, workspace, &revision)?;
        }
    }
    Ok(())
}

fn clear_segments(connection: &Connection, workspace: &str, revision: &str) -> Result<()> {
    connection.execute(
        "DELETE FROM sync_read_segments WHERE workspace_id=?1 AND revision_id=?2",
        params![workspace, revision],
    )?;
    Ok(())
}

#[allow(clippy::too_many_arguments)]
async fn segmented_content(
    connection: &mut Connection,
    client: &ApiClient,
    token: &str,
    workspace: &str,
    item: &MissingBlob,
    ordinary_segment_bytes: usize,
    phase: Option<SyncPhase>,
) -> Result<Vec<u8>> {
    let revision = &item.revision_id;
    let expected = usize::try_from(item.length)
        .map_err(|_| AppError::Validation("同步记录的长度无效。".into()))?;
    let mut bytes = Vec::new();
    let mut invalid = false;
    {
        let mut statement = connection.prepare(
            "SELECT byte_offset,payload FROM sync_read_segments
             WHERE workspace_id=?1 AND revision_id=?2 ORDER BY byte_offset",
        )?;
        let mut rows = statement.query(params![workspace, revision])?;
        while let Some(row) = rows.next()? {
            let stored_offset: i64 = row.get(0)?;
            let payload: Vec<u8> = row.get(1)?;
            let offset = usize::try_from(stored_offset).unwrap_or(usize::MAX);
            if offset != bytes.len()
                || payload.is_empty()
                || payload.len() > expected.saturating_sub(offset)
            {
                invalid = true;
                break;
            }
            bytes.extend(payload);
        }
    }
    if invalid {
        clear_segments(connection, workspace, revision)?;
        bytes.clear();
    }
    let resumed = !bytes.is_empty();
    while bytes.len() < expected {
        let offset = bytes.len();
        let count = ordinary_segment_bytes
            .clamp(1, MAX_SEGMENT_BYTES)
            .min(expected - offset);
        let url = format!("/v1/workspaces/{workspace}/revisions/{revision}/content");
        let mut headers = vec![(
            "Range".into(),
            format!("bytes={offset}-{}", offset + count - 1),
        )];
        add_sync_phase(&mut headers, phase, resumed);
        let response = client
            .request(Method::GET, &url, Some(token), &headers, Vec::new())
            .await?;
        match response.status {
            206 => {
                let range = format!("bytes {offset}-{}/{expected}", offset + count - 1);
                if response.header("content-range") != Some(range.as_str())
                    || response.body.len() != count
                {
                    return Err(AppError::Api("同步分段的范围与清单不一致。".into()));
                }
                connection.execute(
                    "INSERT INTO sync_read_segments(workspace_id,revision_id,byte_offset,payload,saved_at)
                     VALUES (?1,?2,?3,?4,?5)",
                    params![workspace, revision, offset as i64, response.body, now_timestamp()],
                )?;
                bytes.extend(response.body);
            }
            200 if offset == 0 && response.body.len() == expected => return Ok(response.body),
            401 => return Err(AppError::AuthRequired),
            429 => return Err(AppError::ReadRateLimited(retry_seconds(&response))),
            403 | 404 | 410 => {
                clear_segments(connection, workspace, revision)?;
                return Err(AppError::Api("同步范围当前无法交付。".into()));
            }
            status => return Err(AppError::Api(format!("同步分段下载失败：{status}"))),
        }
    }
    Ok(bytes)
}

/// 阶段一：登记 revision 行，算出本地缺失的 Blob。
pub fn plan_missing_blobs(
    connection: &Connection,
    manifest: &Manifest,
    store: &BlobStore,
) -> Result<Vec<MissingBlob>> {
    let mode = workspace_sync_mode(connection, &manifest.workspace_id)?;
    plan_missing_blobs_for_mode(connection, manifest, store, &mode)
}

fn prefetch_class(mode: &str, kind: i64, content_type: &str) -> Option<bool> {
    let pdf = mode == "full"
        && kind == 4
        && content_type
            .split(';')
            .next()
            .is_some_and(|mime| mime.trim().eq_ignore_ascii_case("application/pdf"));
    (should_prefetch_kind(mode, kind) || pdf).then_some(matches!(kind, 1 | 2))
}

pub fn plan_missing_blobs_for_mode(
    connection: &Connection,
    manifest: &Manifest,
    store: &BlobStore,
    sync_mode: &str,
) -> Result<Vec<MissingBlob>> {
    let mut plan = Vec::new();
    for node in &manifest.nodes {
        let Some(revision) = &node.revision else {
            continue;
        };
        upsert_revision_row(connection, &manifest.workspace_id, node, revision)?;
        let Some(is_text) = prefetch_class(sync_mode, node.kind, &revision.content_type) else {
            continue;
        };
        let hash = revision.sha256.to_ascii_lowercase();
        if store.exists(&hash) {
            ensure_blob_row(connection, &hash, revision.length)?;
            continue;
        }
        let Some(revision_id) = node.current_revision_id.clone() else {
            continue;
        };
        plan.push(MissingBlob {
            node_id: node.id.clone(),
            revision_id,
            hash,
            is_text,
            length: revision.length,
        });
    }
    Ok(plan)
}

/// 阶段二：下载并校验，单个失败不阻塞其余节点；不接触数据库。
pub async fn download_blobs(
    client: &ApiClient,
    token: &str,
    workspace_id: &str,
    store: &BlobStore,
    plan: &[MissingBlob],
) -> Result<Vec<(String, i64)>> {
    Ok(download_blobs_with_budget(
        client,
        token,
        workspace_id,
        store,
        plan,
        0,
        i64::MAX,
        None,
        MAX_SEGMENT_BYTES,
        None,
    )
    .await?
    .stored)
}

#[allow(clippy::too_many_arguments)]
pub async fn download_blobs_with_budget(
    client: &ApiClient,
    token: &str,
    workspace_id: &str,
    store: &BlobStore,
    plan: &[MissingBlob],
    initial_disk_bytes: u64,
    cache_limit_bytes: i64,
    mut connection: Option<&mut Connection>,
    ordinary_segment_bytes: usize,
    phase: Option<SyncPhase>,
) -> Result<DownloadOutcome> {
    let mut outcome = DownloadOutcome::default();
    let mut used = initial_disk_bytes;
    let limit = if cache_limit_bytes >= 0 {
        Some(cache_limit_bytes as u64)
    } else {
        None
    };
    if let Some(connection) = connection.as_deref_mut() {
        connection.execute(
            "DELETE FROM sync_read_segments WHERE saved_at < ?1",
            [now_timestamp() - 86_400],
        )?;
        remove_stale_segments(connection, workspace_id, plan)?;
        if plan.is_empty() {
            return Ok(outcome);
        }
    }
    for item in plan {
        if let Some(limit_bytes) = limit {
            let expected = u64::try_from(item.length.max(0)).unwrap_or(u64::MAX);
            let staged: i64 = match connection.as_deref_mut() {
                Some(connection) => connection.query_row(
                    "SELECT COALESCE(SUM(length(payload)),0) FROM sync_read_segments
                     WHERE workspace_id<>?1 OR revision_id<>?2",
                    params![workspace_id, item.revision_id],
                    |row| row.get(0),
                )?,
                None => 0,
            };
            if limit_bytes == 0
                || used
                    .saturating_add(staged.max(0) as u64)
                    .saturating_add(expected)
                    > limit_bytes
            {
                outcome.quota_exceeded = true;
                continue;
            }
        }
        let bytes = match connection.as_deref_mut() {
            Some(connection) if item.length > 0 => {
                segmented_content(
                    connection,
                    client,
                    token,
                    workspace_id,
                    item,
                    ordinary_segment_bytes,
                    phase,
                )
                .await
            }
            _ => {
                fetch_revision_content(client, token, workspace_id, &item.revision_id, phase).await
            }
        };
        match bytes {
            Ok(bytes) if to_hex(&Sha256::digest(&bytes)) == item.hash => {
                if let Some(limit_bytes) = limit {
                    if used.saturating_add(bytes.len() as u64) > limit_bytes && used > limit_bytes {
                        outcome.quota_exceeded = true;
                        continue;
                    }
                }
                let meta = store.put(&bytes, item.is_text)?;
                used = store
                    .total_disk_bytes()
                    .unwrap_or(used.saturating_add(bytes.len() as u64));
                outcome.stored.push((meta.sha256, meta.size));
            }
            Ok(_) => {
                // hash 不符：绝不落缓存，节点在应用快照时标记为仅在线。
                tracing::warn!("revision hash mismatch for node {}", item.node_id);
            }
            Err(AppError::ReadRateLimited(seconds)) => {
                outcome.retry_after_seconds = Some(seconds);
                break;
            }
            Err(error @ AppError::AuthRequired) => return Err(error),
            Err(AppError::NetworkOffline) => {
                outcome.network_offline = true;
                break;
            }
            Err(_) => {
                tracing::warn!("revision download failed for node {}", item.node_id);
                continue;
            }
        }
        if let Some(connection) = connection.as_deref_mut() {
            clear_segments(connection, workspace_id, &item.revision_id)?;
        }
    }
    Ok(outcome)
}

/// 锁分离版本：仅在读取/写入分段断点、预算统计与 Blob 落盘瞬间持 `state.session` 锁，
/// HTTP 拉取正文分段期间释放锁，避免大空间下载阻塞 `local_search`。
#[allow(clippy::too_many_arguments)]
pub async fn download_blobs_with_state(
    state: &crate::state::DesktopState,
    epoch: u64,
    client: &ApiClient,
    token: &str,
    workspace_id: &str,
    plan: &[MissingBlob],
    cache_limit_bytes: i64,
    ordinary_segment_bytes: usize,
    phase: Option<SyncPhase>,
    expected_mode: &str,
    expected_mode_gen: u64,
) -> Result<DownloadOutcome> {
    let mut outcome = DownloadOutcome::default();
    let limit = if cache_limit_bytes >= 0 {
        Some(cache_limit_bytes as u64)
    } else {
        None
    };
    let mut used = {
        state.require_access_epoch(epoch)?;
        let mut guard = state.session_lock().await;
        state.require_access_epoch(epoch)?;
        let session = crate::state::require_session(&mut guard)?;
        if state.sync_mode_generation() != expected_mode_gen
            || !ensure_pull_mode(&session.connection, workspace_id, expected_mode)?
        {
            outcome.mode_changed = true;
            return Ok(outcome);
        }
        session.connection.execute(
            "DELETE FROM sync_read_segments WHERE saved_at < ?1",
            [now_timestamp() - 86_400],
        )?;
        remove_stale_segments(&session.connection, workspace_id, plan)?;
        if plan.is_empty() {
            return Ok(outcome);
        }
        session.store.total_disk_bytes()?
    };

    for item in plan {
        if let Some(limit_bytes) = limit {
            let expected = u64::try_from(item.length.max(0)).unwrap_or(u64::MAX);
            let staged: i64 = {
                state.require_access_epoch(epoch)?;
                let mut guard = state.session_lock().await;
                state.require_access_epoch(epoch)?;
                let session = crate::state::require_session(&mut guard)?;
                if state.sync_mode_generation() != expected_mode_gen
                    || !ensure_pull_mode(&session.connection, workspace_id, expected_mode)?
                {
                    outcome.mode_changed = true;
                    return Ok(outcome);
                }
                session.connection.query_row(
                    "SELECT COALESCE(SUM(length(payload)),0) FROM sync_read_segments
                     WHERE workspace_id<>?1 OR revision_id<>?2",
                    params![workspace_id, item.revision_id],
                    |row| row.get(0),
                )?
            };
            if limit_bytes == 0
                || used
                    .saturating_add(staged.max(0) as u64)
                    .saturating_add(expected)
                    > limit_bytes
            {
                outcome.quota_exceeded = true;
                continue;
            }
        }
        let bytes = if item.length > 0 {
            match segmented_content_with_state(
                state,
                epoch,
                client,
                token,
                workspace_id,
                item,
                ordinary_segment_bytes,
                phase,
                expected_mode,
                expected_mode_gen,
            )
            .await
            {
                Ok(Some(bytes)) => Ok(bytes),
                Ok(None) => {
                    outcome.mode_changed = true;
                    return Ok(outcome);
                }
                Err(error) => Err(error),
            }
        } else {
            fetch_revision_content(client, token, workspace_id, &item.revision_id, phase).await
        };
        state.require_access_epoch(epoch)?;
        match bytes {
            Ok(bytes) if to_hex(&Sha256::digest(&bytes)) == item.hash => {
                if let Some(limit_bytes) = limit {
                    if used.saturating_add(bytes.len() as u64) > limit_bytes && used > limit_bytes {
                        outcome.quota_exceeded = true;
                        continue;
                    }
                }
                let mut guard = state.session_lock().await;
                state.require_access_epoch(epoch)?;
                let session = crate::state::require_session(&mut guard)?;
                if state.sync_mode_generation() != expected_mode_gen
                    || !ensure_pull_mode(&session.connection, workspace_id, expected_mode)?
                {
                    outcome.mode_changed = true;
                    return Ok(outcome);
                }
                let meta = session.store.put(&bytes, item.is_text)?;
                used = session
                    .store
                    .total_disk_bytes()
                    .unwrap_or(used.saturating_add(bytes.len() as u64));
                outcome.stored.push((meta.sha256, meta.size));
                clear_segments(&session.connection, workspace_id, &item.revision_id)?;
            }
            Ok(_) => {
                // hash 不符：绝不落缓存，节点在应用快照时标记为仅在线。
                tracing::warn!("revision hash mismatch for node {}", item.node_id);
                let mut guard = state.session_lock().await;
                state.require_access_epoch(epoch)?;
                let session = crate::state::require_session(&mut guard)?;
                if state.sync_mode_generation() != expected_mode_gen
                    || !ensure_pull_mode(&session.connection, workspace_id, expected_mode)?
                {
                    outcome.mode_changed = true;
                    return Ok(outcome);
                }
                clear_segments(&session.connection, workspace_id, &item.revision_id)?;
            }
            Err(AppError::ReadRateLimited(seconds)) => {
                outcome.retry_after_seconds = Some(seconds);
                break;
            }
            Err(error @ (AppError::AuthRequired | AppError::DesktopAccessUnavailable)) => {
                return Err(error);
            }
            Err(AppError::NetworkOffline) => {
                outcome.network_offline = true;
                break;
            }
            Err(_) => {
                tracing::warn!("revision download failed for node {}", item.node_id);
                continue;
            }
        }
    }
    Ok(outcome)
}

#[allow(clippy::too_many_arguments)]
async fn segmented_content_with_state(
    state: &crate::state::DesktopState,
    epoch: u64,
    client: &ApiClient,
    token: &str,
    workspace: &str,
    item: &MissingBlob,
    ordinary_segment_bytes: usize,
    phase: Option<SyncPhase>,
    expected_mode: &str,
    expected_mode_gen: u64,
) -> Result<Option<Vec<u8>>> {
    let revision = &item.revision_id;
    let expected = usize::try_from(item.length)
        .map_err(|_| AppError::Validation("同步记录的长度无效。".into()))?;
    let mut bytes = {
        state.require_access_epoch(epoch)?;
        let mut guard = state.session_lock().await;
        state.require_access_epoch(epoch)?;
        let session = crate::state::require_session(&mut guard)?;
        if state.sync_mode_generation() != expected_mode_gen
            || !ensure_pull_mode(&session.connection, workspace, expected_mode)?
        {
            return Ok(None);
        }
        let mut loaded = Vec::new();
        let mut invalid = false;
        {
            let mut statement = session.connection.prepare(
                "SELECT byte_offset,payload FROM sync_read_segments
                 WHERE workspace_id=?1 AND revision_id=?2 ORDER BY byte_offset",
            )?;
            let mut rows = statement.query(params![workspace, revision])?;
            while let Some(row) = rows.next()? {
                let stored_offset: i64 = row.get(0)?;
                let payload: Vec<u8> = row.get(1)?;
                let offset = usize::try_from(stored_offset).unwrap_or(usize::MAX);
                if offset != loaded.len()
                    || payload.is_empty()
                    || payload.len() > expected.saturating_sub(offset)
                {
                    invalid = true;
                    break;
                }
                loaded.extend(payload);
            }
        }
        if invalid {
            clear_segments(&session.connection, workspace, revision)?;
            loaded.clear();
        }
        loaded
    };
    let resumed = !bytes.is_empty();
    while bytes.len() < expected {
        let offset = bytes.len();
        let count = ordinary_segment_bytes
            .clamp(1, MAX_SEGMENT_BYTES)
            .min(expected - offset);
        let url = format!("/v1/workspaces/{workspace}/revisions/{revision}/content");
        let mut headers = vec![(
            "Range".into(),
            format!("bytes={offset}-{}", offset + count - 1),
        )];
        add_sync_phase(&mut headers, phase, resumed);
        let response = client
            .request(Method::GET, &url, Some(token), &headers, Vec::new())
            .await?;
        state.require_access_epoch(epoch)?;
        match response.status {
            206 => {
                let range = format!("bytes {offset}-{}/{expected}", offset + count - 1);
                if response.header("content-range") != Some(range.as_str())
                    || response.body.len() != count
                {
                    return Err(AppError::Api("同步分段的范围与清单不一致。".into()));
                }
                {
                    let mut guard = state.session_lock().await;
                    state.require_access_epoch(epoch)?;
                    let session = crate::state::require_session(&mut guard)?;
                    if state.sync_mode_generation() != expected_mode_gen
                        || !ensure_pull_mode(&session.connection, workspace, expected_mode)?
                    {
                        return Ok(None);
                    }
                    session.connection.execute(
                        "INSERT INTO sync_read_segments(workspace_id,revision_id,byte_offset,payload,saved_at)
                         VALUES (?1,?2,?3,?4,?5)",
                        params![workspace, revision, offset as i64, response.body, now_timestamp()],
                    )?;
                }
                bytes.extend(response.body);
            }
            200 if offset == 0 && response.body.len() == expected => {
                return Ok(Some(response.body))
            }
            401 => return Err(AppError::AuthRequired),
            429 => return Err(AppError::ReadRateLimited(retry_seconds(&response))),
            403 | 404 | 410 => {
                let mut guard = state.session_lock().await;
                state.require_access_epoch(epoch)?;
                let session = crate::state::require_session(&mut guard)?;
                if state.sync_mode_generation() == expected_mode_gen
                    && ensure_pull_mode(&session.connection, workspace, expected_mode)?
                {
                    clear_segments(&session.connection, workspace, revision)?;
                }
                return Err(AppError::Api("同步范围当前无法交付。".into()));
            }
            status => return Err(AppError::Api(format!("同步分段下载失败：{status}"))),
        }
    }
    Ok(Some(bytes))
}

/// 阶段三：登记已落盘的 Blob。
pub fn record_blobs(connection: &Connection, stored: &[(String, i64)]) -> Result<usize> {
    for (hash, size) in stored {
        ensure_blob_row(connection, hash, *size)?;
    }
    Ok(stored.len())
}

/// 清单 304 时的补下载计划：本地快照有效，但 Blob 可能被回收或上次下载失败，
/// 按库里已有的 revision 行补回缺失正文，否则离线打开会读到「需要重新同步」。
pub fn plan_local_missing_blobs(
    connection: &Connection,
    workspace_id: &str,
    store: &BlobStore,
) -> Result<Vec<MissingBlob>> {
    let sync_mode = workspace_sync_mode(connection, workspace_id)?;
    let rows: Vec<(String, String, String, i64, String, i64)> = connection
        .prepare(
            "SELECT r.id, r.node_id, r.sha256, r.length, r.content_type, n.kind
             FROM revisions r
             JOIN nodes n ON n.id = r.node_id
             WHERE r.workspace_id=?1 AND n.deleted_at IS NULL
                 AND n.current_revision_id = r.id",
        )?
        .query_map(params![workspace_id], |row| {
            Ok((
                row.get(0)?,
                row.get(1)?,
                row.get(2)?,
                row.get(3)?,
                row.get(4)?,
                row.get(5)?,
            ))
        })?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    let mut plan = Vec::new();
    for (revision_id, node_id, sha256, length, content_type, kind) in rows {
        let Some(is_text) = prefetch_class(&sync_mode, kind, &content_type) else {
            continue;
        };
        let hash = sha256.to_ascii_lowercase();
        if store.exists(&hash) {
            continue;
        }
        plan.push(MissingBlob {
            node_id,
            revision_id,
            hash,
            is_text,
            length,
        });
    }
    Ok(plan)
}

/// 按当前 revision 重建单个节点的 FTS 行。补下载缺失正文后必须调用，
/// 否则恢复的文档只能按名称搜到，正文仍不可检索（§6.4、§7.1）。
pub fn reindex_node(connection: &Connection, store: &BlobStore, node_id: &str) -> Result<()> {
    let row: Option<(i64, Option<String>)> = connection
        .query_row(
            "SELECT kind, current_revision_id FROM nodes WHERE id=?1 AND deleted_at IS NULL",
            params![node_id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()?;
    let Some((kind, Some(revision_id))) = row else {
        return Ok(());
    };
    let revision: Option<(String, String)> = connection
        .query_row(
            "SELECT sha256, content_type FROM revisions WHERE id=?1",
            params![revision_id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()?;
    let Some((sha, content_type)) = revision else {
        return Ok(());
    };
    let body = store
        .get(&sha)
        .map(|bytes| index_text::extract_body(&bytes, kind, &content_type))
        .unwrap_or_default();
    connection.execute("DELETE FROM search_fts WHERE node_id=?1", params![node_id])?;
    connection.execute(
        "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
         SELECT id, workspace_id, name, description, tags, ?2 FROM nodes WHERE id=?1",
        params![node_id, body],
    )?;
    Ok(())
}

/// 短事务一次性应用服务端快照（§7.1 步骤 5）。
pub fn apply_manifest(
    connection: &mut Connection,
    store: &BlobStore,
    manifest: &Manifest,
    etag: &str,
) -> Result<ApplySummary> {
    let transaction = connection.transaction()?;
    let timestamp = now_seconds();
    let tags = serde_json::to_string(&manifest.tags)?;
    transaction.execute(
        "INSERT INTO workspaces (id, name, description, tags, kind, role, is_public, metadata_version,
             sync_mode, last_synced_at, last_verified_at, manifest_etag, local_state)
         VALUES (?1, ?2, ?3, ?4, 0, ?5, ?6, ?7, 'none', ?8, ?8, ?9, 'synced')
         ON CONFLICT(id) DO UPDATE SET name=excluded.name, description=excluded.description,
             tags=excluded.tags, role=excluded.role, is_public=excluded.is_public,
             metadata_version=excluded.metadata_version, last_synced_at=excluded.last_synced_at,
             last_verified_at=excluded.last_verified_at, manifest_etag=excluded.manifest_etag,
             local_state='synced'",
        params![
            manifest.workspace_id, manifest.name, manifest.description, tags,
            manifest.role, manifest.is_public as i64, manifest.metadata_version,
            timestamp, etag
        ],
    )?;

    let mut summary = ApplySummary::default();
    let mut server_ids = HashSet::new();
    for node in &manifest.nodes {
        server_ids.insert(node.id.clone());
        let normalized = path_rules::normalize_name(&node.name);
        let tags = serde_json::to_string(&node.tags)?;
        let revision_id = node.current_revision_id.clone();
        let hash = node
            .revision
            .as_ref()
            .map(|value| value.sha256.to_ascii_lowercase());
        let blob_available = hash
            .as_ref()
            .map(|value| store.exists(value))
            .unwrap_or(true);
        let state = if blob_available {
            "synced"
        } else {
            "online_only"
        };
        if !blob_available {
            summary.online_only += 1;
        }
        if has_pending_ops(&transaction, &node.id)? {
            // 先推后拉：有未决本地操作时只更新服务端字段，保留本地草稿与名称/父节点及本地 FTS。
            transaction.execute(
                "UPDATE nodes SET server_revision_id=?2, tree_version=?3, sort_order=?4,
                    deleted_at=CASE WHEN local_state='restricted' THEN NULL ELSE deleted_at END,
                    local_state=CASE WHEN local_state='restricted' THEN 'conflict' ELSE local_state END
                 WHERE id=?1",
                params![node.id, revision_id, node.tree_version, node.sort_order],
            )?;
            transaction.execute(
                "UPDATE outbox SET state='pending',last_error=NULL,next_attempt_at=NULL
                 WHERE node_id=?1 AND last_error='classification_revoked' AND ?2>=2",
                params![node.id, manifest.role],
            )?;
        } else {
            transaction.execute(
                "INSERT INTO nodes (id, server_id, workspace_id, parent_id, name, normalized_name,
                     kind, description, tags, tree_version, sort_order, server_revision_id,
                     current_revision_id, deleted_at, local_state)
                 VALUES (?1, ?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?11, NULL, ?12)
                 ON CONFLICT(id) DO UPDATE SET server_id=excluded.server_id,
                     workspace_id=excluded.workspace_id, parent_id=excluded.parent_id,
                     name=excluded.name, normalized_name=excluded.normalized_name,
                     kind=excluded.kind, description=excluded.description, tags=excluded.tags,
                     tree_version=excluded.tree_version, sort_order=excluded.sort_order,
                     server_revision_id=excluded.server_revision_id,
                     current_revision_id=excluded.current_revision_id, deleted_at=NULL,
                     local_state=excluded.local_state",
                params![
                    node.id,
                    manifest.workspace_id,
                    node.parent_id,
                    node.name,
                    normalized,
                    node.kind,
                    node.description,
                    tags,
                    node.tree_version,
                    node.sort_order,
                    revision_id,
                    state
                ],
            )?;
            upsert_fts(&transaction, &manifest.workspace_id, node, store)?;
        }
        if let Some(generated) = &node.generated {
            transaction.execute(
                "INSERT OR REPLACE INTO generated_metadata
                     (node_id, revision_id, policy_version, summary, tags, model)
                 VALUES (?1, ?2, '', ?3, ?4, NULL)",
                params![
                    node.id,
                    node.current_revision_id,
                    generated.summary,
                    serde_json::to_string(&generated.tags)?
                ],
            )?;
        } else {
            transaction.execute(
                "DELETE FROM generated_metadata WHERE node_id=?1",
                params![node.id],
            )?;
        }
        summary.upserted += 1;
    }

    if manifest.role >= 2 {
        resume_classified_creates(&transaction, &manifest.workspace_id, &server_ids)?;
    }

    // 服务端已删除的节点：只处理有 server_id 的本地节点；有本地操作则生成冲突。
    let local_nodes: Vec<(String, Option<String>)> = transaction
        .prepare("SELECT id, server_id FROM nodes WHERE workspace_id=?1 AND deleted_at IS NULL")?
        .query_map(params![manifest.workspace_id], |row| {
            Ok((row.get(0)?, row.get(1)?))
        })?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    for (node_id, server_id) in local_nodes {
        if server_id.is_none() || server_ids.contains(&node_id) {
            continue;
        }
        if has_pending_ops(&transaction, &node_id)? {
            transaction.execute(
                "INSERT OR IGNORE INTO conflicts (id, workspace_id, node_id, kind, created_at)
                 VALUES (?1, ?2, ?3, 'remote_deleted', ?4)",
                params![
                    uuid::Uuid::now_v7().to_string(),
                    manifest.workspace_id,
                    node_id,
                    timestamp
                ],
            )?;
            summary.conflicts += 1;
        } else {
            summary.deleted += mark_deleted_subtree(&transaction, &node_id, &timestamp)?;
        }
    }

    // 快照内同级重名会破坏 SQLite（没有可延迟唯一约束），必须整体拒绝并重试。
    let duplicates: i64 = transaction.query_row(
        "SELECT COUNT(*) FROM (SELECT workspace_id, parent_id, normalized_name FROM nodes
             WHERE deleted_at IS NULL GROUP BY workspace_id, parent_id, normalized_name
             HAVING COUNT(*) > 1)",
        [],
        |row| row.get(0),
    )?;
    if duplicates > 0 {
        return Err(AppError::Conflict(
            "清单包含同名节点，需要重新同步。".into(),
        ));
    }
    transaction.execute(
        "INSERT INTO sync_log (workspace_id, started_at, finished_at, result)
         VALUES (?1, ?2, ?2, 'applied')",
        params![manifest.workspace_id, timestamp],
    )?;
    transaction.commit()?;
    Ok(summary)
}

fn resume_classified_creates(
    connection: &Connection,
    workspace: &str,
    visible_server_nodes: &HashSet<String>,
) -> Result<()> {
    let pending: Vec<(String, String)> = connection
        .prepare(
            "SELECT n.id,n.parent_id FROM nodes n
             WHERE n.workspace_id=?1 AND n.server_id IS NULL AND n.parent_id IS NOT NULL
               AND n.local_state='restricted' AND EXISTS (
                SELECT 1 FROM outbox o WHERE o.node_id=n.id AND o.last_error='classification_revoked'
                  AND o.op_type IN ('create_file','create_folder'))",
        )?
        .query_map([workspace], |row| Ok((row.get(0)?, row.get(1)?)))?
        .collect::<std::result::Result<_, _>>()?;
    let mut children: HashMap<String, Vec<String>> = HashMap::new();
    for (id, parent) in pending {
        children.entry(parent).or_default().push(id);
    }
    let mut allowed: Vec<String> = visible_server_nodes.iter().cloned().collect();
    while let Some(parent) = allowed.pop() {
        let Some(ids) = children.remove(&parent) else {
            continue;
        };
        for id in ids {
            connection.execute(
                "UPDATE nodes SET deleted_at=NULL,local_state='queued' WHERE id=?1",
                [&id],
            )?;
            connection.execute(
                "UPDATE outbox SET state='pending',last_error=NULL,next_attempt_at=NULL
                 WHERE node_id=?1 AND last_error='classification_revoked'",
                [&id],
            )?;
            allowed.push(id);
        }
    }
    Ok(())
}

/// Clear offline copies after the server has confirmed a new classification.
/// Preserve pending user edits in their existing encrypted draft/outbox rows.
pub fn revoke_classified_cache(
    connection: &mut Connection,
    store: &BlobStore,
    workspace: &str,
    digests: Option<&HashSet<String>>,
) -> Result<()> {
    let hashes = scrub_server_cache(connection, workspace, digests, true)?;
    crate::security::remove_revoked_blobs(connection, store, &hashes)?;
    Ok(())
}

fn scrub_server_cache(
    connection: &Connection,
    workspace: &str,
    digests: Option<&HashSet<String>>,
    classified: bool,
) -> Result<HashSet<String>> {
    if digests.is_some_and(HashSet::is_empty) {
        return Ok(HashSet::new());
    }
    let transaction = connection.unchecked_transaction()?;
    let nodes: Vec<(String, String, Option<String>)> = transaction
        .prepare("SELECT id,COALESCE(server_id,id),parent_id FROM nodes WHERE workspace_id=?1")?
        .query_map([workspace], |row| {
            Ok((row.get(0)?, row.get(1)?, row.get(2)?))
        })?
        .collect::<std::result::Result<_, _>>()?;
    let mut pending = Vec::new();
    let mut children: HashMap<&str, Vec<&str>> = HashMap::new();
    for (id, server_id, parent) in &nodes {
        if let Some(parent) = parent.as_deref() {
            children.entry(parent).or_default().push(id);
        }
        let matches = digests.is_none_or(|set| {
            set.contains(&to_hex(&Sha256::digest(
                format!("{workspace}/{server_id}").as_bytes(),
            )))
        });
        if matches {
            pending.push(id.as_str());
        }
    }
    let mut affected = HashSet::new();
    while let Some(id) = pending.pop() {
        if affected.insert(id) {
            pending.extend(children.remove(id).unwrap_or_default());
        }
    }
    let now = now_seconds();
    let mut hashes = HashSet::new();
    for id in affected {
        let files = transaction.prepare(
            "SELECT sha256 FROM revisions WHERE node_id=?1 AND source='server'
             UNION SELECT server_sha256 FROM conflicts WHERE node_id=?1 AND server_sha256 IS NOT NULL",
        )?.query_map([&id], |row| row.get::<_, String>(0))?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        hashes.extend(files.into_iter().map(|hash| hash.to_ascii_lowercase()));
        if classified {
            transaction.execute(
                "UPDATE nodes SET deleted_at=?2,local_state='restricted',
                    current_revision_id=CASE WHEN current_revision_id IN
                      (SELECT id FROM revisions WHERE node_id=?1 AND source='server') THEN NULL ELSE current_revision_id END,
                    server_revision_id=NULL,description='',tags='[]' WHERE id=?1",
                params![id, now],
            )?;
            transaction.execute(
                "UPDATE outbox SET state='blocked',last_error='classification_revoked' WHERE node_id=?1 AND state<>'done'",
                [&id],
            )?;
        } else {
            transaction.execute(
                "UPDATE nodes SET server_revision_id=NULL,description='',tags='[]',
                    current_revision_id=CASE WHEN current_revision_id IN
                      (SELECT id FROM revisions WHERE node_id=?1 AND source='server') THEN NULL ELSE current_revision_id END
                 WHERE id=?1",
                [&id],
            )?;
        }
        transaction.execute("DELETE FROM search_fts WHERE node_id=?1", [&id])?;
        transaction.execute("DELETE FROM generated_metadata WHERE node_id=?1", [&id])?;
        transaction.execute(
            "DELETE FROM sync_read_segments WHERE workspace_id=?1 AND revision_id IN
                (SELECT id FROM revisions WHERE node_id=?2)",
            params![workspace, id],
        )?;
        transaction.execute(
            "DELETE FROM revisions WHERE node_id=?1 AND source='server'",
            [&id],
        )?;
        transaction.execute(
            "UPDATE conflicts SET server_sha256=NULL,server_revision_id=NULL WHERE node_id=?1",
            [&id],
        )?;
    }
    if digests.is_none() {
        let orphan_files: Vec<String> = transaction
            .prepare(
                "SELECT sha256 FROM revisions WHERE workspace_id=?1 AND source='server'
                 UNION SELECT server_sha256 FROM conflicts WHERE workspace_id=?1 AND server_sha256 IS NOT NULL",
            )?
            .query_map([workspace], |row| row.get::<_, String>(0))?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        hashes.extend(
            orphan_files
                .into_iter()
                .map(|hash| hash.to_ascii_lowercase()),
        );
        transaction.execute(
            "DELETE FROM revisions WHERE workspace_id=?1 AND source='server'",
            [workspace],
        )?;
        transaction.execute(
            "UPDATE conflicts SET server_sha256=NULL,server_revision_id=NULL WHERE workspace_id=?1",
            [workspace],
        )?;
        transaction.execute("UPDATE workspaces SET description='',tags='[]',manifest_etag=NULL,last_verified_at=NULL WHERE id=?1", [workspace])?;
        transaction.execute(
            "DELETE FROM sync_read_segments WHERE workspace_id=?1",
            [workspace],
        )?;
    } else if let Some(set) = digests {
        // 清理尚未落入 `nodes` 表的孤立预规划 server revisions/conflicts。
        let orphan_nodes: Vec<String> = transaction
            .prepare(
                "SELECT DISTINCT node_id FROM revisions WHERE workspace_id=?1 AND source='server'
                 UNION SELECT DISTINCT node_id FROM conflicts WHERE workspace_id=?1 AND (server_sha256 IS NOT NULL OR server_revision_id IS NOT NULL)",
            )?
            .query_map([workspace], |row| row.get::<_, String>(0))?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        for orphan_id in orphan_nodes {
            if !set.contains(&to_hex(&Sha256::digest(
                format!("{workspace}/{orphan_id}").as_bytes(),
            ))) {
                continue;
            }
            let files: Vec<String> = transaction
                .prepare(
                    "SELECT sha256 FROM revisions WHERE workspace_id=?1 AND node_id=?2 AND source='server'
                     UNION SELECT server_sha256 FROM conflicts WHERE workspace_id=?1 AND node_id=?2 AND server_sha256 IS NOT NULL",
                )?
                .query_map(params![workspace, orphan_id], |row| row.get::<_, String>(0))?
                .collect::<std::result::Result<Vec<_>, _>>()?;
            hashes.extend(files.into_iter().map(|hash| hash.to_ascii_lowercase()));
            transaction.execute(
                "DELETE FROM sync_read_segments WHERE workspace_id=?1 AND revision_id IN
                    (SELECT id FROM revisions WHERE workspace_id=?1 AND node_id=?2)",
                params![workspace, orphan_id],
            )?;
            transaction.execute(
                "DELETE FROM revisions WHERE workspace_id=?1 AND node_id=?2 AND source='server'",
                params![workspace, orphan_id],
            )?;
            transaction.execute(
                "UPDATE conflicts SET server_sha256=NULL,server_revision_id=NULL WHERE workspace_id=?1 AND node_id=?2",
                params![workspace, orphan_id],
            )?;
        }
    }
    transaction.commit()?;
    Ok(hashes)
}

/// 权限与范围对账（§7.1 步骤 1）：失去权限的工作空间立刻清缓存（§7.5）。
/// 例外：本地还有未写回的修改（outbox 未完成、未解决冲突）时不删数据，只把
/// 空间标为 `revoked` 并作废租约——否则用户离线期间的编辑会随一次同步消失。
pub fn reconcile_workspaces(
    connection: &Connection,
    visible: &[WorkspaceSummary],
) -> Result<Vec<String>> {
    reconcile_workspaces_with_policy(connection, visible, true)
}

pub fn reconcile_workspaces_with_policy(
    connection: &Connection,
    visible: &[WorkspaceSummary],
    default_offline_personal: bool,
) -> Result<Vec<String>> {
    let visible_ids: HashSet<&str> = visible.iter().map(|item| item.id.as_str()).collect();
    let local: Vec<String> = connection
        .prepare("SELECT id FROM workspaces")?
        .query_map([], |row| row.get(0))?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    let mut purged = Vec::new();
    for id in local {
        if !visible_ids.contains(id.as_str()) {
            revoke_workspace(connection, &id)?;
            purged.push(id);
        }
    }
    for workspace in visible {
        let tags = serde_json::to_string(&workspace.tags)?;
        // 仅在策略允许 defaultOfflinePersonalWorkspace 时为个人空间开启全量离线，其余默认仅在线（§7.1、§14）。
        let default_mode = if workspace.kind == 0 && default_offline_personal {
            "full"
        } else {
            "none"
        };
        connection.execute(
            "INSERT INTO workspaces (id, name, description, tags, kind, role, is_public,
                 metadata_version, sync_mode, local_state)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, 'synced')
             ON CONFLICT(id) DO UPDATE SET name=excluded.name, description=excluded.description,
                 tags=excluded.tags, role=excluded.role, is_public=excluded.is_public,
                 metadata_version=excluded.metadata_version,
                 local_state='synced'",
            params![
                workspace.id,
                workspace.name,
                workspace.description,
                tags,
                workspace.kind,
                workspace.role,
                workspace.is_public as i64,
                workspace.metadata_version,
                default_mode
            ],
        )?;
    }
    Ok(purged)
}

/// 请求涉及的这个节点是否有未写回的修改（§7.2 读己之所写）。
/// `include_descendants` 用于树列表：子项有改动会改变本节点的 `hasChildren`。
/// 只有命中的请求才走本地优先，避免一条待同步项就让整个空间的 GET 都绕过服务端。
pub fn pending_affects_node(
    connection: &Connection,
    workspace_id: &str,
    node_id: &str,
    include_descendants: bool,
) -> Result<bool> {
    let pending: Vec<String> = connection
        .prepare(
            "SELECT node_id FROM outbox
             WHERE workspace_id=?1 AND state <> 'done' AND node_id IS NOT NULL",
        )?
        .query_map(params![workspace_id], |row| row.get(0))?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    for id in pending {
        if id == node_id {
            return Ok(true);
        }
        if include_descendants && is_descendant(connection, &id, node_id)? {
            return Ok(true);
        }
    }
    Ok(false)
}

fn is_descendant(connection: &Connection, node_id: &str, ancestor_id: &str) -> Result<bool> {
    let mut current = Some(node_id.to_string());
    let mut depth = 0;
    while let Some(id) = current {
        depth += 1;
        if depth > 64 {
            return Ok(false);
        }
        let parent: Option<Option<String>> = connection
            .query_row(
                "SELECT parent_id FROM nodes WHERE id=?1",
                params![id],
                |row| row.get(0),
            )
            .optional()?;
        let Some(Some(parent)) = parent else {
            return Ok(false);
        };
        if parent == ancestor_id {
            return Ok(true);
        }
        current = Some(parent);
    }
    Ok(false)
}

/// 本地是否还有未写回的用户修改：未完成 outbox、未解决冲突、草稿、未保存编辑器缓冲及本地待同步节点都算（§7.5）。
pub fn has_unsynced_work(connection: &Connection, workspace_id: &str) -> Result<bool> {
    let pending: i64 = connection.query_row(
        "SELECT (SELECT COUNT(*) FROM outbox
                     WHERE workspace_id=?1 AND state <> 'done')
              + (SELECT COUNT(*) FROM conflicts
                     WHERE workspace_id=?1 AND resolved_at IS NULL)
              + (SELECT COUNT(*) FROM drafts d
                     JOIN nodes n ON n.id = d.node_id
                     WHERE n.workspace_id=?1)
              + (SELECT COUNT(*) FROM editor_buffers
                     WHERE workspace_id=?1)
              + (SELECT COUNT(*) FROM nodes
                     WHERE workspace_id=?1 AND local_state IN ('local_only', 'dirty', 'queued', 'conflict'))",
        params![workspace_id],
        |row| row.get(0),
    )?;
    Ok(pending > 0)
}

/// 权限撤销的唯一入口：没有未写回修改就整体清缓存，否则只作废租约并保留用户数据，
/// 让用户还有机会把草稿导出（§7.5）。保留原有 `sync_mode`：权限恢复后对账会把
/// 空间标回 `synced`，此时仍要能继续拉清单并把草稿写回。
pub fn revoke_workspace(connection: &Connection, workspace_id: &str) -> Result<bool> {
    connection.execute(
        "DELETE FROM sync_read_segments WHERE workspace_id=?1",
        [workspace_id],
    )?;
    connection.execute(
        "DELETE FROM sync_read_delays WHERE workspace_id=?1",
        [workspace_id],
    )?;
    if has_unsynced_work(connection, workspace_id)? {
        scrub_server_cache(connection, workspace_id, None, false)?;
        connection.execute(
            "UPDATE workspaces SET local_state='revoked', last_verified_at=NULL WHERE id=?1",
            params![workspace_id],
        )?;
        return Ok(false);
    }
    purge_workspace(connection, workspace_id)?;
    Ok(true)
}

pub fn purge_workspace(connection: &Connection, workspace_id: &str) -> Result<()> {
    // 各表的外键列不同；先收集节点 ID 再逐表清理，避免误删或残留。
    let node_ids: Vec<String> = connection
        .prepare("SELECT id FROM nodes WHERE workspace_id=?1")?
        .query_map(params![workspace_id], |row| row.get(0))?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    for node_id in node_ids {
        for table in ["generated_metadata", "drafts", "search_fts"] {
            connection.execute(
                &format!("DELETE FROM {table} WHERE node_id = ?1"),
                params![node_id],
            )?;
        }
    }
    for table in [
        "outbox",
        "conflicts",
        "sync_log",
        "revisions",
        "sync_read_segments",
        "sync_read_delays",
    ] {
        connection.execute(
            &format!("DELETE FROM {table} WHERE workspace_id = ?1"),
            params![workspace_id],
        )?;
    }
    connection.execute(
        "DELETE FROM nodes WHERE workspace_id = ?1",
        params![workspace_id],
    )?;
    // 站点缓存与工作空间无关，权限撤销时整体清除（§7.5）。
    connection.execute("DELETE FROM site_assets", [])?;
    connection.execute("DELETE FROM sites", [])?;
    connection.execute(
        "DELETE FROM workspaces WHERE id = ?1",
        params![workspace_id],
    )?;
    Ok(())
}

pub fn set_sync_mode(connection: &Connection, workspace_id: &str, mode: &str) -> Result<()> {
    if !matches!(mode, "none" | "text" | "full") {
        return Err(AppError::Validation("离线范围无效。".into()));
    }
    connection.execute(
        "UPDATE workspaces SET sync_mode=?2,
          last_verified_at=CASE WHEN ?2='none' THEN NULL ELSE last_verified_at END WHERE id=?1",
        params![workspace_id, mode],
    )?;
    if mode == "none" {
        connection.execute(
            "DELETE FROM sync_read_segments WHERE workspace_id=?1",
            [workspace_id],
        )?;
    }
    Ok(())
}

pub fn clear_unselected_cache(connection: &Connection, store: &BlobStore) -> Result<()> {
    let ids: Vec<String> = connection
        .prepare("SELECT w.id FROM workspaces w WHERE w.sync_mode='none' AND (
            w.manifest_etag IS NOT NULL OR EXISTS (SELECT 1 FROM revisions r WHERE r.workspace_id=w.id AND r.source='server'))")?
        .query_map([], |row| row.get(0))?
        .collect::<std::result::Result<_, _>>()?;
    for id in ids {
        let hashes = scrub_server_cache(connection, &id, None, false)?;
        crate::security::remove_revoked_blobs(connection, store, &hashes)?;
    }
    Ok(())
}

/// 离线租约（§10.1）：超过 TTL 未联网校验的缓存不得继续离线可读。
pub fn lease_valid(connection: &Connection, workspace_id: &str, lease_days: u64) -> Result<bool> {
    let now = now_seconds().parse::<u64>().unwrap_or(0);
    lease_valid_at(connection, workspace_id, lease_days, now)
}

pub fn lease_valid_at(
    connection: &Connection,
    workspace_id: &str,
    lease_days: u64,
    now_secs: u64,
) -> Result<bool> {
    // 租约 0 表示不允许离线读取。
    if lease_days == 0 {
        return Ok(false);
    }
    // `last_verified_at` 为空表示从未联网校验，等同于租约失效；必须按
    // `Option<String>` 取值，否则 NULL 会被当成类型错误。
    let value: Option<String> = connection
        .query_row(
            "SELECT last_verified_at FROM workspaces WHERE id=?1",
            params![workspace_id],
            |row| row.get::<_, Option<String>>(0),
        )
        .optional()?
        .flatten();
    let Some(raw) = value else { return Ok(false) };
    let Ok(verified) = raw.parse::<u64>() else {
        return Ok(false);
    };
    // 时钟明显回拨超过容差窗口（5 分钟）时拒绝继续放行离线租约，避免篡改系统时间绕过失效。
    if verified > now_secs.saturating_add(300) {
        return Ok(false);
    }
    Ok(now_secs.saturating_sub(verified) <= lease_days.saturating_mul(86_400))
}

/// 工作空间的本地状态；`None` 表示本地不认识这个空间。
pub fn workspace_state(connection: &Connection, workspace_id: &str) -> Result<Option<String>> {
    Ok(connection
        .query_row(
            "SELECT local_state FROM workspaces WHERE id=?1",
            params![workspace_id],
            |row| row.get(0),
        )
        .optional()?)
}

/// 单个工作空间是否允许离线读：未撤销且租约有效（§7.5）。
pub fn offline_readable_workspace(
    connection: &Connection,
    workspace_id: &str,
    lease_days: u64,
) -> Result<bool> {
    let enabled: bool = connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM workspaces WHERE id=?1 AND sync_mode<>'none' AND local_state<>'revoked')",
        [workspace_id], |row| row.get(0),
    )?;
    Ok(enabled && lease_valid(connection, workspace_id, lease_days)?)
}

/// 离线可读集合：租约有效、未被撤销的工作空间。
/// 离线读（缓存响应、资产协议、本地搜索）一律以此为边界（§7.5、§10.1）。
pub fn offline_readable(connection: &Connection, lease_days: u64) -> Result<HashSet<String>> {
    let ids: Vec<String> = connection
        .prepare("SELECT id FROM workspaces")?
        .query_map([], |row| row.get(0))?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    let mut readable = HashSet::new();
    for id in ids {
        if offline_readable_workspace(connection, &id, lease_days)? {
            readable.insert(id);
        }
    }
    Ok(readable)
}

pub fn statuses(connection: &Connection, lease_days: u64) -> Result<Vec<SyncStatus>> {
    let rows = connection
        .prepare(
            "SELECT w.id, w.name, w.sync_mode, w.local_state, w.last_verified_at, w.manifest_etag,
                    (SELECT COUNT(*) FROM outbox o WHERE o.workspace_id=w.id
                       AND o.state IN ('pending','sending','retry','blocked','conflict','auth_required','corrupt_blob'))
               FROM workspaces w ORDER BY w.name",
        )?
        .query_map([], |row| {
            let local_state: String = row.get(3)?;
            Ok(SyncStatus {
                id: row.get(0)?,
                name: row.get(1)?,
                sync_mode: row.get(2)?,
                local_state,
                last_verified_at: row.get(4)?,
                manifest_etag: row.get(5)?,
                pending_ops: row.get(6)?,
                offline_available: false,
            })
        })?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    Ok(rows
        .into_iter()
        .map(|mut status| {
            status.offline_available =
                offline_readable_workspace(connection, &status.id, lease_days).unwrap_or(false);
            status
        })
        .collect())
}

pub(crate) fn has_pending_ops(transaction: &Connection, node_id: &str) -> Result<bool> {
    Ok(transaction
        .query_row(
            "SELECT 1 FROM outbox WHERE node_id=?1
                 AND state IN ('pending','sending','retry','blocked','conflict','auth_required','corrupt_blob') LIMIT 1",
            params![node_id],
            |_| Ok(1i64),
        )
        .optional()?
        .is_some())
}

fn mark_deleted_subtree(transaction: &Connection, root_id: &str, timestamp: &str) -> Result<usize> {
    let rows: Vec<(String, Option<String>)> = transaction
        .prepare("SELECT id, parent_id FROM nodes WHERE deleted_at IS NULL")?
        .query_map([], |row| Ok((row.get(0)?, row.get(1)?)))?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    let mut children: HashMap<String, Vec<String>> = HashMap::new();
    for (id, parent) in rows {
        if let Some(parent) = parent {
            children.entry(parent).or_default().push(id);
        }
    }
    let mut pending = vec![root_id.to_string()];
    let mut ids = HashSet::new();
    while let Some(id) = pending.pop() {
        if !ids.insert(id.clone()) {
            continue;
        }
        if let Some(descendants) = children.get(&id) {
            pending.extend(descendants.iter().cloned());
        }
    }
    let mut deleted = 0usize;
    for id in ids {
        transaction.execute(
            "UPDATE nodes SET deleted_at=?2, local_state='deleted' WHERE id=?1 AND deleted_at IS NULL",
            params![id, timestamp],
        )?;
        transaction.execute("DELETE FROM search_fts WHERE node_id=?1", params![id])?;
        deleted += 1;
    }
    Ok(deleted)
}

fn upsert_fts(
    transaction: &Connection,
    workspace_id: &str,
    node: &ManifestNode,
    store: &BlobStore,
) -> Result<()> {
    let body = node
        .revision
        .as_ref()
        .filter(|revision| store.exists(&revision.sha256.to_ascii_lowercase()))
        .and_then(|revision| store.get(&revision.sha256.to_ascii_lowercase()).ok())
        .map(|bytes| {
            index_text::extract_body(
                &bytes,
                node.kind,
                &node.revision.as_ref().unwrap().content_type,
            )
        })
        .unwrap_or_default();
    transaction.execute("DELETE FROM search_fts WHERE node_id=?1", params![node.id])?;
    transaction.execute(
        "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
         VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
        params![
            node.id,
            workspace_id,
            node.name,
            node.description,
            serde_json::to_string(&node.tags)?,
            body
        ],
    )?;
    Ok(())
}

fn upsert_revision_row(
    connection: &Connection,
    workspace_id: &str,
    node: &ManifestNode,
    revision: &ManifestRevision,
) -> Result<()> {
    connection.execute(
        "INSERT INTO revisions (id, node_id, workspace_id, sha256, length, content_type,
             created_at, source) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, 'server')
         ON CONFLICT(id) DO UPDATE SET sha256=excluded.sha256, length=excluded.length,
             content_type=excluded.content_type, created_at=excluded.created_at",
        params![
            revision.id,
            node.id,
            workspace_id,
            revision.sha256.to_ascii_lowercase(),
            revision.length,
            revision.content_type,
            revision.created_at
        ],
    )?;
    Ok(())
}

fn ensure_blob_row(connection: &Connection, hash: &str, size: i64) -> Result<()> {
    connection.execute(
        "INSERT OR IGNORE INTO blobs (sha256, size, compression, encryption, created_at)
         VALUES (?1, ?2, 'zstd', 'none', ?3)",
        params![hash, size, now_seconds()],
    )?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{db, test_support::MockServer};

    #[test]
    fn classification_removes_cached_derivatives_and_keeps_the_pending_draft() {
        let root = tempfile::tempdir().unwrap();
        let mut connection =
            db::open_encrypted(&root.path().join("profile.sqlite"), &[0x3C; 32]).unwrap();
        let store = BlobStore::new(root.path().join("blobs"), Some([0x7A; 32])).unwrap();
        let synced = store
            .put(b"previously synced protected text", true)
            .unwrap();
        let draft = store.put(b"pending user edit", true).unwrap();
        connection.execute_batch(
            "INSERT INTO workspaces(id,name,kind,role) VALUES ('w','Fixture',0,4);
             INSERT INTO nodes(id,server_id,workspace_id,name,normalized_name,kind,current_revision_id)
               VALUES ('node','node','w','Policy','POLICY',1,'revision');
             INSERT INTO search_fts(node_id,workspace_id,name,description,tags,body)
               VALUES ('node','w','Policy','','','previously synced protected text');
             INSERT INTO generated_metadata(node_id,revision_id,policy_version,summary)
               VALUES ('node','revision','test','previously synced summary');",
        ).unwrap();
        connection.execute(
            "INSERT INTO revisions(id,node_id,workspace_id,sha256,length,content_type,created_at)
             VALUES ('revision','node','w',?1,32,'text/plain','1')", [&synced.sha256],
        ).unwrap();
        connection
            .execute(
                "INSERT INTO drafts(node_id,content_sha256,updated_at) VALUES ('node',?1,'1')",
                [&draft.sha256],
            )
            .unwrap();
        connection.execute(
            "INSERT INTO outbox(op_id,seq,workspace_id,op_type,node_id,payload_sha256,created_at,updated_at)
             VALUES ('op',1,'w','write','node',?1,'1','1')", [&draft.sha256],
        ).unwrap();
        connection
            .execute(
                "INSERT INTO conflicts(id,workspace_id,node_id,op_id,kind,local_sha256,created_at)
             VALUES ('conflict','w','node','op','modified',?1,'1')",
                [&draft.sha256],
            )
            .unwrap();
        let digests = HashSet::from([to_hex(&Sha256::digest(b"w/node"))]);
        revoke_classified_cache(&mut connection, &store, "w", Some(&digests)).unwrap();
        for table in ["revisions", "search_fts", "generated_metadata"] {
            let count: i64 = connection
                .query_row(&format!("SELECT count(*) FROM {table}"), [], |row| {
                    row.get(0)
                })
                .unwrap();
            assert_eq!(count, 0, "{table}");
        }
        let state: String = connection
            .query_row(
                "SELECT state FROM outbox WHERE op_id='op' AND last_error='classification_revoked'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(state, "blocked");
        let mut engine = crate::outbox::OutboxEngine::new(&mut connection, &store);
        assert!(engine.conflicts("w").unwrap().is_empty());
        assert!(engine
            .resolve("conflict", "keep_local", "w", None, None)
            .is_err());
        assert!(engine
            .resolve("conflict", "save_copy", "w", None, Some("copy.md"))
            .is_err());
        assert!(!store.exists(&synced.sha256));
        assert_eq!(store.get(&draft.sha256).unwrap(), b"pending user edit");
    }

    #[test]
    fn newly_created_drafts_resume_after_their_parent_is_visible_and_writable() {
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("resume-create.sqlite")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let article = store.put(b"new local note", true).unwrap();
        let mut current = manifest(&["root"]);
        current.nodes[0].kind = 0;
        current.nodes[0].current_revision_id = None;
        current.nodes[0].generated = None;
        apply_manifest(&mut connection, &store, &current, "initial").unwrap();
        connection.execute_batch(
            "INSERT INTO nodes(id,workspace_id,parent_id,name,normalized_name,kind,local_state)
               VALUES ('new-folder','ws-1','root','new folder','NEW FOLDER',0,'queued');
             INSERT INTO nodes(id,workspace_id,parent_id,name,normalized_name,kind,current_revision_id,local_state)
               VALUES ('new-note','ws-1','new-folder','note.md','NOTE.MD',1,'local-revision','queued');
             INSERT INTO outbox(op_id,seq,workspace_id,op_type,node_id,payload_json,created_at,updated_at)
               VALUES ('folder-op',1,'ws-1','create_folder','new-folder','{}','1','1');",
        ).unwrap();
        connection.execute(
            "INSERT INTO revisions(id,node_id,workspace_id,sha256,length,content_type,created_at,source)
             VALUES ('local-revision','new-note','ws-1',?1,14,'text/plain','1','local')",
            [&article.sha256],
        ).unwrap();
        connection.execute(
            "INSERT INTO outbox(op_id,seq,workspace_id,op_type,node_id,payload_sha256,depends_on,payload_json,created_at,updated_at)
             VALUES ('note-op',2,'ws-1','create_file','new-note',?1,'folder-op','{}','1','1')",
            [&article.sha256],
        ).unwrap();
        let revoked = HashSet::from([to_hex(&Sha256::digest(b"ws-1/root"))]);
        revoke_classified_cache(&mut connection, &store, "ws-1", Some(&revoked)).unwrap();
        assert!(crate::outbox::OutboxEngine::new(&mut connection, &store)
            .pending("ws-1")
            .unwrap()
            .is_empty());
        revoke_classified_cache(&mut connection, &store, "ws-1", None).unwrap();
        current.role = 1;
        apply_manifest(&mut connection, &store, &current, "read-only").unwrap();
        assert!(crate::outbox::OutboxEngine::new(&mut connection, &store)
            .pending("ws-1")
            .unwrap()
            .is_empty());
        current.role = 4;
        let parent = current.nodes.first().map(|item| item.id.as_str());
        assert_eq!(parent, Some("root"));
        apply_manifest(&mut connection, &store, &current, "write-restored").unwrap();
        let ops = crate::outbox::OutboxEngine::new(&mut connection, &store)
            .pending("ws-1")
            .unwrap();
        assert_eq!(
            ops.iter().map(|op| op.op_type.as_str()).collect::<Vec<_>>(),
            ["create_folder", "create_file"]
        );
        assert_eq!(ops[1].depends_on.as_deref(), Some("folder-op"));
        assert_eq!(store.get(&article.sha256).unwrap(), b"new local note");
    }

    #[test]
    fn unchanged_manifest_repairs_pdf_only_in_full_mode() {
        let dir = tempfile::tempdir().unwrap();
        let conn = db::open(&dir.path().join("cache.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        conn.execute_batch("
            INSERT INTO workspaces(id,name,kind,role,sync_mode) VALUES ('w','Fixture',0,4,'full');
            INSERT INTO nodes(id,workspace_id,name,normalized_name,kind,current_revision_id) VALUES
                ('pdf','w','a.pdf','a.pdf',4,'pdf-revision'), ('zip','w','b.zip','b.zip',4,'zip-revision');
            INSERT INTO revisions(id,node_id,workspace_id,sha256,length,content_type,created_at) VALUES
                ('pdf-revision','pdf','w','abc',123,'Application/PDF; version=1.6','1'),
                ('zip-revision','zip','w','def',123,'application/zip','1');
        ").unwrap();
        let full = plan_local_missing_blobs(&conn, "w", &store).unwrap();
        assert_eq!(full.len(), 1);
        assert_eq!(full[0].node_id, "pdf");
        assert!(!full[0].is_text);
        conn.execute("UPDATE workspaces SET sync_mode='text' WHERE id='w'", [])
            .unwrap();
        assert!(plan_local_missing_blobs(&conn, "w", &store)
            .unwrap()
            .is_empty());
    }

    #[tokio::test]
    async fn ordinary_ranges_resume_after_retry_without_redownloading_a_committed_chunk() {
        let attempts = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let observed = attempts.clone();
        let segment = MAX_SEGMENT_BYTES;
        let total = segment + 4;
        let server = MockServer::spawn(move |request| {
            if request.to_ascii_lowercase().contains("range: bytes=0-") {
                return (
                    206,
                    "a".repeat(segment),
                    vec![(
                        "Content-Range".into(),
                        format!("bytes 0-{}/{total}", segment - 1),
                    )],
                );
            }
            if request
                .to_ascii_lowercase()
                .contains(&format!("range: bytes={segment}-"))
            {
                if observed.fetch_add(1, std::sync::atomic::Ordering::Relaxed) == 0 {
                    return (429, "{}".into(), vec![("Retry-After".into(), "15".into())]);
                }
                return (
                    206,
                    "tail".into(),
                    vec![(
                        "Content-Range".into(),
                        format!("bytes {segment}-{}/{total}", total - 1),
                    )],
                );
            }
            (404, String::new(), vec![])
        });
        let client = ApiClient::new(
            url::Url::parse(&server.origin).unwrap(),
            reqwest::Client::new(),
        );
        let dir = tempfile::tempdir().unwrap();
        let database = dir.path().join("resume.sqlite");
        let item = MissingBlob {
            node_id: "document".into(),
            revision_id: uuid::Uuid::now_v7().to_string(),
            hash: String::new(),
            is_text: true,
            length: total as i64,
        };
        let mut connection = db::open(&database).unwrap();
        connection
            .execute(
                "INSERT INTO workspaces(id,name,kind,role) VALUES ('workspace','Fixture',0,4)",
                [],
            )
            .unwrap();
        assert!(matches!(
            segmented_content(
                &mut connection,
                &client,
                "token",
                "workspace",
                &item,
                MAX_SEGMENT_BYTES,
                Some(SyncPhase::Initial),
            )
            .await,
            Err(AppError::ReadRateLimited(15))
        ));
        drop(connection);
        let mut connection = db::open(&database).unwrap();
        let bytes = segmented_content(
            &mut connection,
            &client,
            "token",
            "workspace",
            &item,
            MAX_SEGMENT_BYTES,
            Some(SyncPhase::Initial),
        )
        .await
        .unwrap();
        assert_eq!(bytes.len(), total);
        assert_eq!(&bytes[segment..], b"tail");
        assert_eq!(server.count("range: bytes=0-"), 1);
        assert_eq!(attempts.load(std::sync::atomic::Ordering::Relaxed), 2);
        let requests = server.all();
        assert_eq!(requests.len(), 3);
        for request in &requests[..2] {
            assert!(request
                .to_ascii_lowercase()
                .contains("x-knowledge-sync-phase: initial\r\n"));
        }
        assert!(requests[2]
            .to_ascii_lowercase()
            .contains("x-knowledge-sync-phase: initial_resume\r\n"));
    }

    use std::sync::{
        atomic::{AtomicUsize, Ordering},
        Arc,
    };

    fn manifest(ids: &[&str]) -> Manifest {
        Manifest {
            workspace_id: "ws-1".into(),
            name: "个人空间".into(),
            description: String::new(),
            tags: vec![],
            metadata_version: 1,
            role: 4,
            is_public: false,
            cache_revocation_digests: None,
            nodes: ids
                .iter()
                .map(|id| ManifestNode {
                    id: (*id).to_string(),
                    parent_id: None,
                    name: format!("{id}.md"),
                    kind: 1,
                    description: String::new(),
                    tags: vec![],
                    tree_version: 1,
                    sort_order: 1024,
                    current_revision_id: Some(format!("rev-{id}")),
                    revision: None,
                    generated: Some(ManifestGenerated {
                        summary: Some("摘要".into()),
                        tags: vec!["标签".into()],
                    }),
                })
                .collect(),
        }
    }

    fn setup() -> (tempfile::TempDir, rusqlite::Connection, BlobStore) {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        (dir, connection, store)
    }

    #[test]
    fn reconcile_creates_personal_full_and_purges_lost_access() {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let visible = vec![WorkspaceSummary {
            id: "ws-1".into(),
            name: "个人空间".into(),
            description: String::new(),
            tags: vec![],
            metadata_version: 2,
            kind: 0,
            is_public: false,
            role: 4,
        }];
        assert!(reconcile_workspaces(&connection, &visible)
            .unwrap()
            .is_empty());
        let modes: Vec<(String, String)> = connection
            .prepare("SELECT id, sync_mode FROM workspaces")
            .unwrap()
            .query_map([], |row| Ok((row.get(0)?, row.get(1)?)))
            .unwrap()
            .collect::<std::result::Result<Vec<_>, _>>()
            .unwrap();
        assert_eq!(modes, vec![("ws-1".to_string(), "full".to_string())]);
        assert!(!lease_valid(&connection, "ws-1", 7).unwrap());
        assert!(!lease_valid(&connection, "ws-1", 0).unwrap());
        let purged = reconcile_workspaces(&connection, &[]).unwrap();
        assert_eq!(purged, vec!["ws-1".to_string()]);
        assert!(statuses(&connection, 7).unwrap().is_empty());
    }

    #[test]
    fn revoked_access_keeps_unsynced_edits_and_invalidates_lease() {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        connection
            .execute(
                "INSERT INTO workspaces (id,name,kind,role,sync_mode,local_state,last_verified_at)
                 VALUES ('ws-1','个人空间',0,4,'full','synced',?1)",
                params![now_seconds()],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO nodes (id,workspace_id,parent_id,name,normalized_name,kind,local_state)
                 VALUES ('n1','ws-1',NULL,'','',0,'queued')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO outbox (op_id,seq,workspace_id,op_type,node_id,state,created_at,updated_at)
                 VALUES ('o1',1,'ws-1','create_file','n1','pending',?1,?1)",
                params![now_seconds()],
            )
            .unwrap();

        let purged = reconcile_workspaces(&connection, &[]).unwrap();
        assert_eq!(purged, vec!["ws-1".to_string()]);
        // 未写回的草稿不能被权限撤销连坐删除（§7.5）。
        let pending: i64 = connection
            .query_row("SELECT COUNT(*) FROM outbox", [], |row| row.get(0))
            .unwrap();
        assert_eq!(pending, 1);
        let (state, verified): (String, Option<String>) = connection
            .query_row(
                "SELECT local_state, last_verified_at FROM workspaces WHERE id='ws-1'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(state, "revoked");
        assert!(verified.is_none(), "撤销后必须作废租约");
        assert!(!lease_valid(&connection, "ws-1", 7).unwrap());
        assert!(offline_readable(&connection, 7).unwrap().is_empty());
        // 离线范围不能被撤销动作改掉，否则权限恢复后同步会一直被跳过。
        let mode: String = connection
            .query_row(
                "SELECT sync_mode FROM workspaces WHERE id='ws-1'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(mode, "full");

        // 权限恢复后保留草稿，只有完成分类清单校验才重新开启离线租约。
        let restored = vec![WorkspaceSummary {
            id: "ws-1".into(),
            name: "个人空间".into(),
            description: String::new(),
            tags: vec![],
            metadata_version: 2,
            kind: 0,
            is_public: false,
            role: 4,
        }];
        assert!(reconcile_workspaces(&connection, &restored)
            .unwrap()
            .is_empty());
        let (state, mode): (String, String) = connection
            .query_row(
                "SELECT local_state, sync_mode FROM workspaces WHERE id='ws-1'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(state, "synced");
        assert_eq!(mode, "full", "恢复后仍需按离线范围拉取并写回草稿");
        assert!(!lease_valid(&connection, "ws-1", 7).unwrap());
        let pending: i64 = connection
            .query_row(
                "SELECT COUNT(*) FROM outbox WHERE state='pending'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(pending, 1, "草稿必须还在队列里等待写回");
    }

    #[test]
    fn apply_manifest_upserts_nodes_and_removes_remote_deletions() {
        let (_dir, mut connection, store) = setup();
        let first = manifest(&["n1", "n2"]);
        let summary = apply_manifest(&mut connection, &store, &first, "\"etag-1\"").unwrap();
        assert_eq!(summary.upserted, 2);
        let nodes: i64 = connection
            .query_row(
                "SELECT COUNT(*) FROM nodes WHERE deleted_at IS NULL",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(nodes, 2);
        let generated: i64 = connection
            .query_row("SELECT COUNT(*) FROM generated_metadata", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(generated, 2);
        let second = manifest(&["n1"]);
        let summary = apply_manifest(&mut connection, &store, &second, "\"etag-2\"").unwrap();
        assert_eq!(summary.deleted, 1);
        let alive: i64 = connection
            .query_row(
                "SELECT COUNT(*) FROM nodes WHERE deleted_at IS NULL",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(alive, 1);
        let fts: i64 = connection
            .query_row("SELECT COUNT(*) FROM search_fts", [], |row| row.get(0))
            .unwrap();
        assert_eq!(fts, 1);
    }

    #[test]
    fn pending_outbox_keeps_local_fields_and_creates_remote_deleted_conflict() {
        let (_dir, mut connection, store) = setup();
        apply_manifest(&mut connection, &store, &manifest(&["n1"]), "\"etag-1\"").unwrap();
        connection.execute(
            "UPDATE nodes SET name='本地改名.md', normalized_name='本地改名.MD', local_state='queued' WHERE id='n1'",
            [],
        ).unwrap();
        connection.execute(
            "INSERT INTO outbox (op_id, seq, workspace_id, op_type, node_id, state, created_at, updated_at)
             VALUES ('op-1', 1, 'ws-1', 'rename', 'n1', 'pending', '1700000000', '1700000000')",
            [],
        ).unwrap();
        apply_manifest(&mut connection, &store, &manifest(&["n1"]), "\"etag-2\"").unwrap();
        let name: String = connection
            .query_row("SELECT name FROM nodes WHERE id='n1'", [], |row| row.get(0))
            .unwrap();
        assert_eq!(name, "本地改名.md");

        connection
            .execute("DELETE FROM outbox WHERE op_id='op-1'", [])
            .unwrap();
        connection.execute(
            "INSERT INTO outbox (op_id, seq, workspace_id, op_type, node_id, state, created_at, updated_at)
             VALUES ('op-2', 2, 'ws-1', 'delete_node', 'n1', 'pending', '1700000000', '1700000000')",
            [],
        ).unwrap();
        let summary =
            apply_manifest(&mut connection, &store, &manifest(&[]), "\"etag-3\"").unwrap();
        assert_eq!(summary.conflicts, 1);
        let kind: String = connection
            .query_row("SELECT kind FROM conflicts LIMIT 1", [], |row| row.get(0))
            .unwrap();
        assert_eq!(kind, "remote_deleted");
    }

    #[test]
    fn rejects_snapshot_with_duplicate_sibling_names() {
        let (_dir, mut connection, store) = setup();
        let mut broken = manifest(&["n1", "n2"]);
        broken.nodes[1].name = broken.nodes[0].name.clone();
        assert!(matches!(
            apply_manifest(&mut connection, &store, &broken, "\"etag-x\""),
            Err(AppError::Conflict(_))
        ));
        // 事务必须回滚，不留下半套快照。
        let count: i64 = connection
            .query_row("SELECT COUNT(*) FROM nodes", [], |row| row.get(0))
            .unwrap();
        assert_eq!(count, 0);
    }

    #[tokio::test]
    async fn manifest_fetch_handles_304_and_access_loss() {
        let calls = Arc::new(AtomicUsize::new(0));
        let counter = Arc::clone(&calls);
        let server = MockServer::spawn(move |request| {
            let index = counter.fetch_add(1, Ordering::SeqCst);
            if request.starts_with("GET /v1/workspaces/ws-1/sync/manifest") {
                return match index {
                    0 => (304, String::new(), vec![]),
                    1 => (404, "{}".into(), vec![]),
                    _ => (
                        200,
                        r#"{"workspaceId":"ws-1","name":"个人空间","metadataVersion":1,"role":4,"nodes":[]}"#.into(),
                        vec![("ETag".into(), "\"etag-new\"".into())],
                    ),
                };
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        assert!(matches!(
            fetch_manifest(&client, "token", "ws-1", Some("\"old\""))
                .await
                .unwrap(),
            ManifestFetch::NotModified
        ));
        assert!(matches!(
            fetch_manifest(&client, "token", "ws-1", Some("\"old\""))
                .await
                .unwrap(),
            ManifestFetch::AccessLost
        ));
        match fetch_manifest(&client, "token", "ws-1", Some("\"old\""))
            .await
            .unwrap()
        {
            ManifestFetch::Updated { etag, manifest } => {
                assert_eq!(etag, "\"etag-new\"");
                assert_eq!(manifest.workspace_id, "ws-1");
            }
            _ => panic!("expected updated manifest"),
        }
    }

    #[tokio::test]
    async fn downloads_verify_hash_and_skip_failures() {
        let body = "# 离线正文".as_bytes().to_vec();
        let hash = to_hex(&Sha256::digest(&body));
        let expected = hash.clone();
        let server = MockServer::spawn(move |request| {
            if request.contains("/revisions/rev-ok/content") {
                return (200, String::from_utf8(body.clone()).unwrap(), vec![]);
            }
            if request.contains("/revisions/rev-bad/content") {
                return (200, "错误的正文".into(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let mut manifest = manifest(&["ok", "bad"]);
        for node in &mut manifest.nodes {
            node.revision = Some(ManifestRevision {
                id: format!("rev-{}", node.id),
                sha256: if node.id == "ok" {
                    expected.clone()
                } else {
                    "0".repeat(64)
                },
                length: 1,
                content_type: "text/markdown".into(),
                created_at: "2026-11-09T00:00:00Z".into(),
            });
        }
        let plan = plan_missing_blobs(&connection, &manifest, &store).unwrap();
        assert_eq!(plan.len(), 2);
        let stored = download_blobs(&client, "token", "ws-1", &store, &plan)
            .await
            .unwrap();
        assert_eq!(stored.len(), 1);
        assert_eq!(record_blobs(&connection, &stored).unwrap(), 1);
        assert!(store.exists(&expected));
    }

    #[test]
    fn lease_valid_at_enforces_zero_boundary_and_clock_rollback() {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let verified = 1_700_000_000u64;
        connection
            .execute(
                "INSERT INTO workspaces (id, name, kind, role, sync_mode, local_state, last_verified_at)
                 VALUES ('ws-1', '个人', 0, 3, 'full', 'synced', ?1)",
                params![verified.to_string()],
            )
            .unwrap();

        assert!(!lease_valid_at(&connection, "ws-1", 0, verified).unwrap());
        assert!(lease_valid_at(&connection, "ws-1", 1, verified + 86_400).unwrap());
        assert!(!lease_valid_at(&connection, "ws-1", 1, verified + 86_401).unwrap());
        // Clock rolled back beyond tolerance window must invalidate lease.
        assert!(!lease_valid_at(&connection, "ws-1", 7, verified - 301).unwrap());
    }

    #[test]
    fn reconcile_and_fa14_prefetch_respect_policy_and_kinds() {
        let (_dir, connection, store) = setup();
        let visible = vec![WorkspaceSummary {
            id: "ws-1".into(),
            name: "个人".into(),
            description: String::new(),
            tags: vec![],
            metadata_version: 1,
            kind: 0,
            is_public: false,
            role: 4,
        }];
        reconcile_workspaces_with_policy(&connection, &visible, false).unwrap();
        let mode: String = connection
            .query_row(
                "SELECT sync_mode FROM workspaces WHERE id='ws-1'",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert_eq!(
            mode, "none",
            "defaultOfflinePersonalWorkspace=false 时不得自动全量离线"
        );

        let mut m = manifest(&[]);
        m.nodes = vec![
            (1i64, "doc.md", 1),
            (2i64, "page.html", 2),
            (3i64, "pic.png", 3),
            (4i64, "deck.pptx", 4),
        ]
        .into_iter()
        .map(|(idx, name, kind)| ManifestNode {
            id: format!("n{idx}"),
            parent_id: None,
            name: name.into(),
            kind,
            description: String::new(),
            tags: vec![],
            tree_version: 1,
            sort_order: idx,
            current_revision_id: Some(format!("rev-{idx}")),
            revision: Some(ManifestRevision {
                id: format!("rev-{idx}"),
                sha256: format!("{idx:064x}"),
                length: 128,
                content_type: "application/octet-stream".into(),
                created_at: "2026-11-10T00:00:00Z".into(),
            }),
            generated: None,
        })
        .collect();

        let full_plan = plan_missing_blobs_for_mode(&connection, &m, &store, "full").unwrap();
        let full_ids: Vec<&str> = full_plan.iter().map(|i| i.node_id.as_str()).collect();
        assert_eq!(
            full_ids,
            vec!["n1", "n2", "n3"],
            "Asset(4) 在 full 模式也绝不预下载"
        );

        let text_plan = plan_missing_blobs_for_mode(&connection, &m, &store, "text").unwrap();
        let text_ids: Vec<&str> = text_plan.iter().map(|i| i.node_id.as_str()).collect();
        assert_eq!(text_ids, vec!["n1", "n2"], "text 模式仅预下载 1/2 文本文档");
    }

    #[tokio::test]
    async fn manifest_limits_reject_oversized_payloads_and_nodes() {
        let server = MockServer::spawn(|_| {
            (
                200,
                r#"{"workspaceId":"ws-1","name":"空间","metadataVersion":1,"role":4,"nodes":[
                    {"id":"n1","name":"a.md","kind":1,"treeVersion":1,"sortOrder":1},
                    {"id":"n2","name":"b.md","kind":1,"treeVersion":1,"sortOrder":2}
                ]}"#
                .into(),
                vec![],
            )
        });
        let client = ApiClient::new(
            url::Url::parse(&server.origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        assert!(matches!(
            fetch_manifest_with_limits(&client, "token", "ws-1", None, 32, 100, None).await,
            Err(AppError::Validation(_))
        ));
        assert!(matches!(
            fetch_manifest_with_limits(&client, "token", "ws-1", None, 100_000, 1, None).await,
            Err(AppError::Validation(_))
        ));
    }

    #[test]
    fn has_unsynced_work_detects_drafts_editor_buffers_and_dirty_nodes() {
        let dir = tempfile::tempdir().unwrap();
        let conn = db::open(&dir.path().join("unsynced.db")).unwrap();
        conn.execute(
            "INSERT INTO workspaces (id, name, kind, role, sync_mode) VALUES ('ws-1', '个人空间', 0, 4, 'full')",
            [],
        )
        .unwrap();
        assert!(!has_unsynced_work(&conn, "ws-1").unwrap());

        conn.execute(
            "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind, local_state)
             VALUES ('n1', 'ws-1', NULL, 'a.md', 'A.MD', 1, 'synced')",
            [],
        )
        .unwrap();
        assert!(!has_unsynced_work(&conn, "ws-1").unwrap());

        // Drafts table entry without outbox/conflicts.
        conn.execute(
            "INSERT INTO drafts (node_id, base_revision_id, content_sha256, updated_at)
             VALUES ('n1', 'rev-1', 'abc', '1')",
            [],
        )
        .unwrap();
        assert!(has_unsynced_work(&conn, "ws-1").unwrap());
        conn.execute("DELETE FROM drafts", []).unwrap();
        assert!(!has_unsynced_work(&conn, "ws-1").unwrap());

        // Editor buffer entry without outbox/conflicts.
        conn.execute(
            "INSERT INTO editor_buffers (instance_id, workspace_id, node_id, file_path, content, etag, updated_at)
             VALUES ('inst', 'ws-1', 'n1', 'a.md', 'unsaved', '\"r1\"', '1')",
            [],
        )
        .unwrap();
        assert!(has_unsynced_work(&conn, "ws-1").unwrap());
        conn.execute("DELETE FROM editor_buffers", []).unwrap();
        assert!(!has_unsynced_work(&conn, "ws-1").unwrap());

        // Dirty node without outbox/conflicts.
        for state in ["local_only", "dirty", "queued", "conflict"] {
            conn.execute(
                "UPDATE nodes SET local_state=?1 WHERE id='n1'",
                params![state],
            )
            .unwrap();
            assert!(
                has_unsynced_work(&conn, "ws-1").unwrap(),
                "expected unsynced for local_state={state}"
            );
        }
    }

    #[test]
    fn apply_manifest_preserves_local_fts_when_node_has_pending_ops() {
        let dir = tempfile::tempdir().unwrap();
        let mut conn = db::open(&dir.path().join("fts.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let local_blob = store.put(b"local pending secret phrase", true).unwrap();
        let server_blob = store.put(b"older server body text", true).unwrap();

        conn.execute(
            "INSERT INTO workspaces (id, name, kind, role, sync_mode) VALUES ('ws-1', '个人空间', 0, 4, 'full')",
            [],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind, current_revision_id, local_state)
             VALUES ('n1', 'ws-1', NULL, 'doc.md', 'DOC.MD', 1, 'local-rev', 'queued')",
            [],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO outbox (op_id, seq, workspace_id, op_type, node_id, payload_sha256, payload_json, state, created_at, updated_at)
             VALUES ('op-1', 1, 'ws-1', 'update_file', 'n1', ?1, '{}', 'pending', '1', '1')",
            params![local_blob.sha256],
        )
        .unwrap();
        conn.execute(
            "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
             VALUES ('n1', 'ws-1', 'doc.md', '', '[]', 'local pending secret phrase')",
            [],
        )
        .unwrap();

        let manifest = Manifest {
            workspace_id: "ws-1".into(),
            name: "个人空间".into(),
            description: String::new(),
            tags: vec![],
            metadata_version: 2,
            role: 4,
            is_public: false,
            nodes: vec![ManifestNode {
                id: "n1".into(),
                parent_id: None,
                name: "doc.md".into(),
                kind: 1,
                description: String::new(),
                tags: vec![],
                tree_version: 2,
                sort_order: 1,
                current_revision_id: Some("srv-rev-2".into()),
                revision: Some(ManifestRevision {
                    id: "srv-rev-2".into(),
                    sha256: server_blob.sha256,
                    length: server_blob.size as i64,
                    content_type: "text/markdown".into(),
                    created_at: "2026-12-19T00:00:00Z".into(),
                }),
                generated: None,
            }],
            cache_revocation_digests: None,
        };

        apply_manifest(&mut conn, &store, &manifest, "\"m2\"").unwrap();

        let body: String = conn
            .query_row(
                "SELECT body FROM search_fts WHERE node_id='n1'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(body, "local pending secret phrase");
    }

    #[test]
    fn digest_scrub_clears_orphan_conflict_with_only_server_revision_id() {
        let dir = tempfile::tempdir().unwrap();
        let mut conn = crate::db::open(&dir.path().join("orphan.sqlite")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        conn.execute(
            "INSERT INTO conflicts (id, workspace_id, node_id, kind, server_revision_id, server_sha256, created_at)
             VALUES ('c-orphan', 'ws-1', 'n-orphan', 'content', 'srv-rev-only', NULL, '1')",
            [],
        )
        .unwrap();
        let digests = HashSet::from([to_hex(&Sha256::digest(b"ws-1/n-orphan"))]);
        revoke_classified_cache(&mut conn, &store, "ws-1", Some(&digests)).unwrap();
        let (srv_rev, srv_sha): (Option<String>, Option<String>) = conn
            .query_row(
                "SELECT server_revision_id, server_sha256 FROM conflicts WHERE id='c-orphan'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert!(srv_rev.is_none());
        assert!(srv_sha.is_none());
    }
}
