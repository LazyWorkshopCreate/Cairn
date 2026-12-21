use crate::{
    api::ApiClient,
    blob_store::BlobStore,
    error::Result,
    outbox::OutboxEngine,
    security::DesktopPolicy,
    sync::{self, ApplySummary, ManifestFetch},
};
use rusqlite::{params, Connection, OptionalExtension};
use serde::Serialize;

/// 一次同步的可观察结果（§7.7）。命令层与后台调度都只依赖这个结构，
/// 便于 IPC、事件与测试共用同一口径。
#[derive(Debug, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SyncReport {
    pub revisions: Vec<crate::events::RevisionSynced>,
    pub workspaces: usize,
    pub downloaded: usize,
    pub upserted: usize,
    pub deleted: usize,
    pub online_only: usize,
    pub conflicts: usize,
    pub succeeded: usize,
    pub retried: usize,
    pub failed: usize,
    pub auth_required: bool,
    pub quota_exceeded: bool,
    pub retry_after_seconds: Option<u64>,
    pub access_lost: Vec<String>,
}

impl SyncReport {
    pub(crate) fn merge(&mut self, other: SyncReport) {
        self.revisions.extend(other.revisions);
        self.workspaces += other.workspaces;
        self.downloaded += other.downloaded;
        self.upserted += other.upserted;
        self.deleted += other.deleted;
        self.online_only += other.online_only;
        self.conflicts += other.conflicts;
        self.succeeded += other.succeeded;
        self.retried += other.retried;
        self.failed += other.failed;
        self.auth_required |= other.auth_required;
        self.quota_exceeded |= other.quota_exceeded;
        self.retry_after_seconds = self
            .retry_after_seconds
            .into_iter()
            .chain(other.retry_after_seconds)
            .max();
        self.access_lost.extend(other.access_lost);
    }
}

enum Mode {
    Skip,
    Pull(String),
}

fn sync_mode(connection: &Connection, workspace_id: &str) -> Result<Mode> {
    let mode: Option<String> = connection
        .query_row(
            "SELECT sync_mode FROM workspaces WHERE id=?1",
            params![workspace_id],
            |row| row.get(0),
        )
        .optional()?;
    // 未固定的共享空间只做在线访问，不下载正文（§7.1、§14）。
    Ok(match mode.as_deref() {
        None | Some("none") => Mode::Skip,
        Some(value) => Mode::Pull(value.to_string()),
    })
}

fn touch_verified(connection: &Connection, workspace_id: &str) -> Result<()> {
    connection.execute(
        "UPDATE workspaces SET last_verified_at=?2 WHERE id=?1",
        params![workspace_id, sync::now_seconds_public()],
    )?;
    Ok(())
}

/// 同步单个工作空间：重放 outbox → 清单 → 缺失 Blob → 应用快照（§7.1、§7.2）。
///
/// 未固定离线范围的空间不下载正文，但**仍然要重放 outbox**：用户把空间移出
/// 离线范围后，本地排队的写入否则会永远留在队列里发不出去。
#[cfg(test)]
pub async fn sync_workspace(
    connection: &mut Connection,
    client: &ApiClient,
    store: &BlobStore,
    token: &str,
    workspace_id: &str,
    policy: &DesktopPolicy,
) -> Result<SyncReport> {
    sync_workspace_observed(
        connection,
        client,
        store,
        token,
        workspace_id,
        policy,
        &|_| {},
    )
    .await
}

type ObserveRevisions<'a> = &'a (dyn Fn(&[crate::events::RevisionSynced]) + Sync);

pub async fn sync_workspace_observed(
    connection: &mut Connection,
    client: &ApiClient,
    store: &BlobStore,
    token: &str,
    workspace_id: &str,
    policy: &DesktopPolicy,
    observe: ObserveRevisions<'_>,
) -> Result<SyncReport> {
    let mut report = SyncReport::default();
    let drain = {
        let mut engine = OutboxEngine::new(connection, store);
        engine.drain(client, workspace_id, token).await?
    };
    observe(&drain.revisions);
    report.revisions = drain.revisions;
    report.succeeded = drain.succeeded;
    report.retried = drain.retried;
    report.failed = drain.failed;
    report.conflicts += drain.conflicts;
    report.auth_required = drain.auth_required;
    if report.auth_required {
        return Ok(report);
    }
    if let Mode::Pull(mode_value) = sync_mode(connection, workspace_id)? {
        if let Some(seconds) = sync::retry_delay(connection, workspace_id)? {
            report.retry_after_seconds = Some(seconds);
            return Ok(report);
        }
        report.workspaces = 1;
        let (etag, has_applied_manifest): (Option<String>, bool) = connection
            .query_row(
                "SELECT manifest_etag, last_synced_at IS NOT NULL FROM workspaces WHERE id=?1",
                params![workspace_id],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()?
            .unwrap_or_default();
        let phase = if has_applied_manifest {
            sync::SyncPhase::Incremental
        } else {
            sync::SyncPhase::Initial
        };

        match sync::fetch_manifest_with_limits(
            client,
            token,
            workspace_id,
            etag.as_deref(),
            policy.manifest_max_bytes,
            policy.manifest_max_nodes,
            Some(phase),
        )
        .await?
        {
            ManifestFetch::RetryAfter(seconds) => {
                sync::remember_retry(connection, workspace_id, seconds)?;
                report.retry_after_seconds = Some(seconds);
            }
            ManifestFetch::NotModified => {
                // 快照没变但本地正文可能缺失（回收或上次下载失败），按 revision 行补齐。
                let plan = sync::plan_local_missing_blobs(connection, workspace_id, store)?;
                if plan.is_empty() {
                    connection.execute(
                        "DELETE FROM sync_read_segments WHERE workspace_id=?1",
                        [workspace_id],
                    )?;
                } else {
                    let outcome = sync::download_blobs_with_budget(
                        client,
                        token,
                        workspace_id,
                        store,
                        &plan,
                        store.total_disk_bytes()?,
                        policy.cache_limit_bytes,
                        Some(connection),
                        policy.sync_segment_bytes,
                        Some(phase),
                    )
                    .await?;
                    if let Some(seconds) = outcome.retry_after_seconds {
                        sync::remember_retry(connection, workspace_id, seconds)?;
                        report.retry_after_seconds = Some(seconds);
                    }
                    report.quota_exceeded |= outcome.quota_exceeded;
                    report.downloaded = sync::record_blobs(connection, &outcome.stored)?;
                    if outcome.network_offline {
                        return Err(crate::error::AppError::NetworkOffline);
                    }
                    // 补回的正文要重建 FTS，否则恢复的文档正文仍然搜不到。
                    for item in &plan {
                        if store.exists(&item.hash) {
                            sync::reindex_node(connection, store, &item.node_id)?;
                        }
                    }
                }
                touch_verified(connection, workspace_id)?;
            }
            ManifestFetch::Restricted => {
                sync::revoke_classified_cache(connection, store, workspace_id, None)?;
                sync::revoke_workspace(connection, workspace_id)?;
                report.access_lost.push(workspace_id.to_string());
                return Ok(report);
            }
            ManifestFetch::AccessLost => {
                sync::revoke_workspace(connection, workspace_id)?;
                report.access_lost.push(workspace_id.to_string());
                return Ok(report);
            }
            ManifestFetch::Updated { etag, manifest } => {
                if let Some(digests) = manifest.cache_revocation_digests.as_ref() {
                    sync::revoke_classified_cache(connection, store, workspace_id, Some(digests))?;
                }
                // 三段式：登记 → 下载（不持连接）→ 落库，保证 future 是 Send。
                let plan =
                    sync::plan_missing_blobs_for_mode(connection, &manifest, store, &mode_value)?;
                let outcome = sync::download_blobs_with_budget(
                    client,
                    token,
                    workspace_id,
                    store,
                    &plan,
                    store.total_disk_bytes()?,
                    policy.cache_limit_bytes,
                    Some(connection),
                    policy.sync_segment_bytes,
                    Some(phase),
                )
                .await?;
                if let Some(seconds) = outcome.retry_after_seconds {
                    sync::remember_retry(connection, workspace_id, seconds)?;
                    report.retry_after_seconds = Some(seconds);
                }
                report.quota_exceeded |= outcome.quota_exceeded;
                report.downloaded = sync::record_blobs(connection, &outcome.stored)?;
                if outcome.network_offline {
                    return Err(crate::error::AppError::NetworkOffline);
                }
                let ApplySummary {
                    upserted,
                    deleted,
                    conflicts,
                    online_only,
                } = sync::apply_manifest(connection, store, &manifest, &etag)?;
                report.upserted = upserted;
                report.deleted = deleted;
                report.conflicts += conflicts;
                report.online_only = online_only;
            }
        }
    }

    Ok(report)
}

/// 全量同步：可见范围对账 → 逐个固定空间拉取 → outbox 重放 → 垃圾回收与配额淘汰。
#[cfg(test)]
pub async fn sync_all(
    connection: &mut Connection,
    client: &ApiClient,
    store: &BlobStore,
    token: &str,
    policy: &DesktopPolicy,
) -> Result<SyncReport> {
    sync_all_observed(connection, client, store, token, policy, &|_| {}).await
}

pub async fn sync_all_observed(
    connection: &mut Connection,
    client: &ApiClient,
    store: &BlobStore,
    token: &str,
    policy: &DesktopPolicy,
    observe: ObserveRevisions<'_>,
) -> Result<SyncReport> {
    let mut report = SyncReport::default();
    let visible = sync::fetch_workspaces(client, token).await?;
    let previously_available: Vec<String> = connection
        .prepare(
            "SELECT w.id FROM workspaces w WHERE w.local_state<>'revoked' AND (w.sync_mode<>'none'
            OR EXISTS (SELECT 1 FROM revisions r WHERE r.workspace_id=w.id AND r.source='server'))",
        )?
        .query_map([], |row| row.get(0))?
        .collect::<std::result::Result<_, _>>()?;
    for workspace in previously_available
        .iter()
        .filter(|id| !visible.iter().any(|item| item.id.as_str() == id.as_str()))
    {
        if matches!(
            sync::fetch_manifest_with_limits(
                client,
                token,
                workspace,
                None,
                policy.manifest_max_bytes,
                policy.manifest_max_nodes,
                None
            )
            .await,
            Ok(ManifestFetch::Restricted)
        ) {
            sync::revoke_classified_cache(connection, store, workspace, None)?;
        }
    }
    let purged = sync::reconcile_workspaces_with_policy(
        connection,
        &visible,
        policy.default_offline_personal_workspace,
    )?;
    sync::clear_unselected_cache(connection, store)?;
    report.access_lost = purged;
    if !policy.allow_site_offline {
        let _ = crate::sites::purge_sites(connection);
    } else {
        crate::sites::verify_cached_sites(connection, store, client, token).await?;
    }
    for workspace in &visible {
        let outcome = sync_workspace_observed(
            connection,
            client,
            store,
            token,
            &workspace.id,
            policy,
            observe,
        )
        .await?;
        report.merge(outcome);
        if report.auth_required {
            break;
        }
    }
    // GC 与配额淘汰只回收已同步缓存，严格豁免未写回 outbox/冲突/草稿（§6.3）。
    let _ = crate::security::collect_garbage(connection, store);
    let _ = crate::security::evict_to_quota(connection, store, policy.cache_limit_bytes);
    Ok(report)
}

async fn with_session<T, F>(state: &crate::state::DesktopState, epoch: u64, f: F) -> Result<T>
where
    F: FnOnce(&mut crate::state::Session) -> Result<T>,
{
    state.require_access_epoch(epoch)?;
    let mut guard = state.session_lock().await;
    state.require_access_epoch(epoch)?;
    let session = crate::state::require_session(&mut guard)?;
    f(session)
}

/// 锁分离版本：仅在读写 SQLite 元数据与 Blob 索引瞬间持 `state.session` 锁，
/// 网络 I/O（outbox 上传、manifest 拉取、Blob 分段下载）期间完全释放锁，
/// 确保后台同步大空间时 `local_search` 不被阻塞。
pub async fn sync_workspace_with_state(
    state: &crate::state::DesktopState,
    epoch: u64,
    client: &ApiClient,
    token: &str,
    workspace_id: &str,
    policy: &DesktopPolicy,
    observe: ObserveRevisions<'_>,
) -> Result<SyncReport> {
    let mut report = SyncReport::default();
    let drain =
        crate::outbox::drain_with_state(state, epoch, client, workspace_id, token, observe).await?;
    report.revisions = drain.revisions;
    report.succeeded = drain.succeeded;
    report.retried = drain.retried;
    report.failed = drain.failed;
    report.conflicts += drain.conflicts;
    report.auth_required = drain.auth_required;
    if report.auth_required {
        return Ok(report);
    }

    const MAX_MANIFEST_ATTEMPTS: usize = 3;

    for _attempt in 0..MAX_MANIFEST_ATTEMPTS {
        let pull_meta = with_session(state, epoch, |session| {
            let Mode::Pull(mode_value) = sync_mode(&session.connection, workspace_id)? else {
                return Ok(None);
            };
            if let Some(seconds) = sync::retry_delay(&session.connection, workspace_id)? {
                return Ok(Some(Err(seconds)));
            }
            let (etag, has_applied_manifest): (Option<String>, bool) = session
                .connection
                .query_row(
                    "SELECT manifest_etag, last_synced_at IS NOT NULL FROM workspaces WHERE id=?1",
                    params![workspace_id],
                    |row| Ok((row.get(0)?, row.get(1)?)),
                )
                .optional()?
                .unwrap_or_default();
            Ok(Some(Ok((
                mode_value,
                state.sync_mode_generation(),
                state.cache_generation(),
                etag,
                has_applied_manifest,
            ))))
        })
        .await?;

        let Some(pull_state) = pull_meta else {
            return Ok(report);
        };
        let (mode_value, mode_gen, cache_gen, etag, has_applied_manifest) = match pull_state {
            Err(seconds) => {
                report.retry_after_seconds = Some(seconds);
                return Ok(report);
            }
            Ok(values) => values,
        };

        report.workspaces = 1;
        let phase = if has_applied_manifest {
            sync::SyncPhase::Incremental
        } else {
            sync::SyncPhase::Initial
        };

        let fetched = sync::fetch_manifest_with_limits(
            client,
            token,
            workspace_id,
            etag.as_deref(),
            policy.manifest_max_bytes,
            policy.manifest_max_nodes,
            Some(phase),
        )
        .await?;
        state.require_access_epoch(epoch)?;
        match fetched {
            ManifestFetch::RetryAfter(seconds) => {
                with_session(state, epoch, |session| {
                    if state.sync_mode_generation() != mode_gen
                        || !sync::ensure_pull_mode(&session.connection, workspace_id, &mode_value)?
                    {
                        return Ok(());
                    }
                    sync::remember_retry(&session.connection, workspace_id, seconds)
                })
                .await?;
                report.retry_after_seconds = Some(seconds);
                return Ok(report);
            }
            ManifestFetch::NotModified => {
                enum NotModifiedStep {
                    ModeChanged,
                    StaleCache,
                    Done,
                    Download(Vec<sync::MissingBlob>),
                }
                let step = with_session(state, epoch, |session| {
                    if state.sync_mode_generation() != mode_gen
                        || !sync::ensure_pull_mode(&session.connection, workspace_id, &mode_value)?
                    {
                        return Ok(NotModifiedStep::ModeChanged);
                    }
                    if state.cache_generation() != cache_gen {
                        return Ok(NotModifiedStep::StaleCache);
                    }
                    let plan = sync::plan_local_missing_blobs(
                        &session.connection,
                        workspace_id,
                        &session.store,
                    )?;
                    if plan.is_empty() {
                        session.connection.execute(
                            "DELETE FROM sync_read_segments WHERE workspace_id=?1",
                            [workspace_id],
                        )?;
                        touch_verified(&session.connection, workspace_id)?;
                        return Ok(NotModifiedStep::Done);
                    }
                    Ok(NotModifiedStep::Download(plan))
                })
                .await?;
                let plan = match step {
                    NotModifiedStep::ModeChanged => return Ok(report),
                    NotModifiedStep::StaleCache => continue,
                    NotModifiedStep::Done => return Ok(report),
                    NotModifiedStep::Download(plan) => plan,
                };
                let outcome = sync::download_blobs_with_state(
                    state,
                    epoch,
                    client,
                    token,
                    workspace_id,
                    &plan,
                    policy.cache_limit_bytes,
                    policy.sync_segment_bytes,
                    Some(phase),
                    &mode_value,
                    mode_gen,
                )
                .await?;
                if outcome.mode_changed {
                    return Ok(report);
                }
                report.quota_exceeded |= outcome.quota_exceeded;
                report.retry_after_seconds = outcome.retry_after_seconds;
                let applied = with_session(state, epoch, |session| {
                    if state.sync_mode_generation() != mode_gen
                        || !sync::ensure_pull_mode(&session.connection, workspace_id, &mode_value)?
                    {
                        return Ok(None);
                    }
                    if let Some(seconds) = outcome.retry_after_seconds {
                        sync::remember_retry(&session.connection, workspace_id, seconds)?;
                    }
                    let downloaded = sync::record_blobs(&session.connection, &outcome.stored)?;
                    if outcome.network_offline {
                        return Err(crate::error::AppError::NetworkOffline);
                    }
                    // 即使其它节点变更触发了 cache_generation 变化，也要立刻为仍匹配当前
                    // revision 的已修复节点重建 FTS，避免下次 304 跳过已落盘 Blob 造成永久缺索引。
                    for item in &plan {
                        if !session.store.exists(&item.hash) {
                            continue;
                        }
                        let still_current: bool = session.connection.query_row(
                            "SELECT EXISTS(
                                 SELECT 1 FROM nodes
                                 WHERE id=?1 AND current_revision_id=?2 AND deleted_at IS NULL
                             )",
                            params![item.node_id, item.revision_id],
                            |row| row.get(0),
                        )?;
                        if still_current {
                            sync::reindex_node(&session.connection, &session.store, &item.node_id)?;
                        }
                    }
                    if state.cache_generation() != cache_gen {
                        return Ok(Some(Err(downloaded)));
                    }
                    touch_verified(&session.connection, workspace_id)?;
                    Ok(Some(Ok(downloaded)))
                })
                .await?;
                match applied {
                    None => return Ok(report),
                    Some(Err(downloaded)) => {
                        report.downloaded = downloaded;
                        continue;
                    }
                    Some(Ok(downloaded)) => {
                        report.downloaded = downloaded;
                        return Ok(report);
                    }
                }
            }
            ManifestFetch::Restricted => {
                with_session(state, epoch, |session| {
                    sync::revoke_classified_cache(
                        &mut session.connection,
                        &session.store,
                        workspace_id,
                        None,
                    )?;
                    sync::revoke_workspace(&session.connection, workspace_id)?;
                    state.bump_summary_version();
                    Ok(())
                })
                .await?;
                report.access_lost.push(workspace_id.to_string());
                return Ok(report);
            }
            ManifestFetch::AccessLost => {
                with_session(state, epoch, |session| {
                    sync::revoke_workspace(&session.connection, workspace_id)?;
                    state.bump_summary_version();
                    Ok(())
                })
                .await?;
                report.access_lost.push(workspace_id.to_string());
                return Ok(report);
            }
            ManifestFetch::Updated { etag, manifest } => {
                enum PlanStep {
                    ModeChanged,
                    StaleCache,
                    Download(Vec<sync::MissingBlob>),
                }
                let plan_step = with_session(state, epoch, |session| {
                    if let Some(digests) = manifest.cache_revocation_digests.as_ref() {
                        sync::revoke_classified_cache(
                            &mut session.connection,
                            &session.store,
                            workspace_id,
                            Some(digests),
                        )?;
                        state.bump_summary_version();
                    }
                    if state.sync_mode_generation() != mode_gen
                        || !sync::ensure_pull_mode(&session.connection, workspace_id, &mode_value)?
                    {
                        return Ok(PlanStep::ModeChanged);
                    }
                    if state.cache_generation() != cache_gen {
                        return Ok(PlanStep::StaleCache);
                    }
                    let plan = sync::plan_missing_blobs_for_mode(
                        &session.connection,
                        &manifest,
                        &session.store,
                        &mode_value,
                    )?;
                    Ok(PlanStep::Download(plan))
                })
                .await?;
                let plan = match plan_step {
                    PlanStep::ModeChanged => return Ok(report),
                    PlanStep::StaleCache => continue,
                    PlanStep::Download(plan) => plan,
                };
                let outcome = sync::download_blobs_with_state(
                    state,
                    epoch,
                    client,
                    token,
                    workspace_id,
                    &plan,
                    policy.cache_limit_bytes,
                    policy.sync_segment_bytes,
                    Some(phase),
                    &mode_value,
                    mode_gen,
                )
                .await?;
                if outcome.mode_changed {
                    return Ok(report);
                }
                report.quota_exceeded |= outcome.quota_exceeded;
                report.retry_after_seconds = outcome.retry_after_seconds;
                enum ApplyStep {
                    ModeChanged,
                    StaleCache(usize),
                    Applied(usize, ApplySummary),
                }
                let apply_step = with_session(state, epoch, |session| {
                    if state.sync_mode_generation() != mode_gen
                        || !sync::ensure_pull_mode(&session.connection, workspace_id, &mode_value)?
                    {
                        return Ok(ApplyStep::ModeChanged);
                    }
                    if let Some(seconds) = outcome.retry_after_seconds {
                        sync::remember_retry(&session.connection, workspace_id, seconds)?;
                    }
                    let downloaded = sync::record_blobs(&session.connection, &outcome.stored)?;
                    if outcome.network_offline {
                        return Err(crate::error::AppError::NetworkOffline);
                    }
                    if state.cache_generation() != cache_gen {
                        return Ok(ApplyStep::StaleCache(downloaded));
                    }
                    let summary = sync::apply_manifest(
                        &mut session.connection,
                        &session.store,
                        &manifest,
                        &etag,
                    )?;
                    if summary.conflicts > 0 {
                        state.bump_summary_version();
                    }
                    Ok(ApplyStep::Applied(downloaded, summary))
                })
                .await?;
                match apply_step {
                    ApplyStep::ModeChanged => return Ok(report),
                    ApplyStep::StaleCache(downloaded) => {
                        report.downloaded = downloaded;
                        continue;
                    }
                    ApplyStep::Applied(downloaded, summary) => {
                        report.downloaded = downloaded;
                        report.upserted = summary.upserted;
                        report.deleted = summary.deleted;
                        report.conflicts += summary.conflicts;
                        report.online_only = summary.online_only;
                        return Ok(report);
                    }
                }
            }
        }
    }

    Ok(report)
}

/// 全量同步锁分离版本：仅在元数据读写/对账/GC 瞬间持 `state.session` 锁，
/// 网络 I/O 期间全程释放锁。
pub async fn sync_all_with_state(
    state: &crate::state::DesktopState,
    epoch: u64,
    client: &ApiClient,
    token: &str,
    policy: &DesktopPolicy,
    observe: ObserveRevisions<'_>,
) -> Result<SyncReport> {
    let mut report = SyncReport::default();
    let visible = sync::fetch_workspaces(client, token).await?;
    state.require_access_epoch(epoch)?;
    let previously_available: Vec<String> = with_session(state, epoch, |session| {
        let mut stmt = session.connection.prepare(
            "SELECT w.id FROM workspaces w WHERE w.local_state<>'revoked' AND (w.sync_mode<>'none'
                OR EXISTS (SELECT 1 FROM revisions r WHERE r.workspace_id=w.id AND r.source='server'))",
        )?;
        let rows = stmt
            .query_map([], |row| row.get(0))?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        Ok(rows)
    })
    .await?;

    for workspace in previously_available
        .iter()
        .filter(|id| !visible.iter().any(|item| item.id.as_str() == id.as_str()))
    {
        state.require_access_epoch(epoch)?;
        if matches!(
            sync::fetch_manifest_with_limits(
                client,
                token,
                workspace,
                None,
                policy.manifest_max_bytes,
                policy.manifest_max_nodes,
                None,
            )
            .await,
            Ok(ManifestFetch::Restricted)
        ) {
            with_session(state, epoch, |session| {
                sync::revoke_classified_cache(
                    &mut session.connection,
                    &session.store,
                    workspace,
                    None,
                )?;
                state.bump_summary_version();
                Ok(())
            })
            .await?;
        }
    }

    let purged = with_session(state, epoch, |session| {
        let purged = sync::reconcile_workspaces_with_policy(
            &session.connection,
            &visible,
            policy.default_offline_personal_workspace,
        )?;
        sync::clear_unselected_cache(&session.connection, &session.store)?;
        if !policy.allow_site_offline {
            let _ = crate::sites::purge_sites(&session.connection);
        }
        if !purged.is_empty() {
            state.bump_summary_version();
        }
        Ok(purged)
    })
    .await?;
    report.access_lost = purged;

    if policy.allow_site_offline {
        crate::sites::verify_cached_sites_with_state(state, epoch, client, token).await?;
    }

    for workspace in &visible {
        let outcome =
            sync_workspace_with_state(state, epoch, client, token, &workspace.id, policy, observe)
                .await?;
        report.merge(outcome);
        if report.auth_required {
            break;
        }
    }

    with_session(state, epoch, |session| {
        let _ = crate::security::collect_garbage(&session.connection, &session.store);
        let _ = crate::security::evict_to_quota(
            &session.connection,
            &session.store,
            policy.cache_limit_bytes,
        );
        Ok(())
    })
    .await?;
    Ok(report)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{db, security::DesktopPolicy, test_support::MockServer};
    use sha2::{Digest, Sha256};
    use url::Url;

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|b| format!("{b:02x}")).collect()
    }

    fn client(origin: &str) -> ApiClient {
        ApiClient::new(
            Url::parse(origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        )
    }

    fn seed_workspace(connection: &Connection, id: &str, mode: &str) {
        connection
            .execute(
                "INSERT INTO workspaces (id, name, kind, role, sync_mode, local_state)
                 VALUES (?1, '个人空间', 0, 3, ?2, 'synced')",
                params![id, mode],
            )
            .unwrap();
    }

    #[tokio::test]
    async fn sync_phase_uses_applied_manifest_state_even_when_etag_is_missing() {
        let server = MockServer::spawn(|request| {
            if request.contains("/sync/manifest") {
                (
                    200,
                    r#"{"workspaceId":"ws-1","name":"个人空间","role":4,"nodes":[]}"#.into(),
                    vec![("ETag".into(), "\"fixture\"".into())],
                )
            } else {
                (404, "{}".into(), vec![])
            }
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "full");
        let client = client(&server.origin);
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let policy = DesktopPolicy::default();

        sync_workspace(&mut connection, &client, &store, "token", "ws-1", &policy)
            .await
            .unwrap();
        connection
            .execute(
                "UPDATE workspaces SET manifest_etag=NULL WHERE id='ws-1'",
                [],
            )
            .unwrap();
        sync_workspace(&mut connection, &client, &store, "token", "ws-1", &policy)
            .await
            .unwrap();

        let requests = server.all();
        assert_eq!(requests.len(), 2);
        assert!(requests[0]
            .to_ascii_lowercase()
            .contains("x-knowledge-sync-phase: initial\r\n"));
        let incremental = requests[1].to_ascii_lowercase();
        assert!(incremental.contains("x-knowledge-sync-phase: incremental\r\n"));
        assert!(!incremental.contains("if-none-match:"));
    }

    #[tokio::test]
    async fn not_modified_only_refreshes_verification_time() {
        let server = MockServer::spawn(|request| {
            if request.contains("/sync/manifest") {
                (304, String::new(), vec![])
            } else if request.starts_with("GET /v1/workspaces ") {
                (
                    200,
                    r#"[{"id":"ws-1","name":"个人空间","kind":0,"role":4}]"#.into(),
                    vec![],
                )
            } else {
                (500, "{}".into(), vec![])
            }
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "full");
        connection
            .execute("UPDATE workspaces SET manifest_etag='W/\"m1\"', last_verified_at='1' WHERE id='ws-1'", [])
            .unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let report = sync_all(
            &mut connection,
            &client(&server.origin),
            &store,
            "token",
            &DesktopPolicy::default(),
        )
        .await
        .unwrap();
        assert_eq!(report.workspaces, 1);
        assert_eq!(report.downloaded, 0);
        let verified: String = connection
            .query_row(
                "SELECT last_verified_at FROM workspaces WHERE id='ws-1'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_ne!(verified, "1");
    }

    #[tokio::test]
    async fn access_lost_purges_cache() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("GET /v1/workspaces ") {
                (200, "[]".into(), vec![])
            } else {
                (404, "{}".into(), vec![])
            }
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "full");
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let report = sync_all(
            &mut connection,
            &client(&server.origin),
            &store,
            "token",
            &DesktopPolicy::default(),
        )
        .await
        .unwrap();
        assert!(report.access_lost.contains(&"ws-1".to_string()));
        let remaining: i64 = connection
            .query_row("SELECT COUNT(*) FROM workspaces", [], |row| row.get(0))
            .unwrap();
        assert_eq!(remaining, 0);
    }

    #[tokio::test]
    async fn not_modified_redownloads_missing_blobs() {
        let body = "# 补下载的正文";
        let hash = hex(&Sha256::digest(body.as_bytes()));
        let server = MockServer::spawn(move |request| {
            if request.contains("/sync/manifest") {
                return (304, String::new(), vec![]);
            }
            if request.contains("/revisions/r1/content") {
                return (200, body.into(), vec![]);
            }
            if request.starts_with("GET /v1/workspaces ") {
                return (
                    200,
                    r#"[{"id":"ws-1","name":"个人空间","kind":0,"role":4}]"#.into(),
                    vec![],
                );
            }
            (404, "{}".into(), vec![])
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "full");
        connection
            .execute(
                "UPDATE workspaces SET manifest_etag='W/\"m1\"', last_verified_at=?1 WHERE id='ws-1'",
                params![sync::now_seconds_public()],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO nodes (id,workspace_id,parent_id,name,normalized_name,kind,
                     current_revision_id)
                 VALUES ('n1','ws-1',NULL,'a.md','A.MD',1,'r1')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO revisions (id,node_id,workspace_id,sha256,length,content_type,created_at)
                 VALUES ('r1','n1','ws-1',?1,?2,'text/markdown','1')",
                params![hash, body.len() as i64],
            )
            .unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        assert!(!store.exists(&hash), "前置条件：本地缺正文");
        let report = sync_all(
            &mut connection,
            &client(&server.origin),
            &store,
            "token",
            &DesktopPolicy::default(),
        )
        .await
        .unwrap();
        assert_eq!(report.downloaded, 1, "304 也必须补齐缺失正文");
        assert!(store.exists(&hash));
        // 补回的正文必须重建索引，否则恢复的文档正文仍搜不到（§6.4）。
        let hits = crate::search::search(&connection, "补下载的正文", 10, 7).unwrap();
        assert!(
            hits.iter().any(|hit| hit.node_id == "n1"),
            "补下载后应能按正文搜到"
        );
    }

    #[tokio::test]
    async fn access_lost_with_pending_edits_keeps_local_data() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("GET /v1/workspaces ") {
                (200, "[]".into(), vec![])
            } else {
                (404, "{}".into(), vec![])
            }
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "full");
        connection
            .execute(
                "INSERT INTO outbox (op_id,seq,workspace_id,op_type,node_id,state,created_at,updated_at)
                 VALUES ('o1',1,'ws-1','create_file','n1','pending','1','1')",
                [],
            )
            .unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let report = sync_all(
            &mut connection,
            &client(&server.origin),
            &store,
            "token",
            &DesktopPolicy::default(),
        )
        .await
        .unwrap();
        assert!(report.access_lost.contains(&"ws-1".to_string()));
        let queued: i64 = connection
            .query_row("SELECT COUNT(*) FROM outbox", [], |row| row.get(0))
            .unwrap();
        assert_eq!(queued, 1, "未写回的草稿必须保留");
        let state: String = connection
            .query_row(
                "SELECT local_state FROM workspaces WHERE id='ws-1'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(state, "revoked");
    }

    #[tokio::test]
    async fn updated_manifest_downloads_and_applies() {
        let body = "# 离线正文";
        let hash = hex(&Sha256::digest(body.as_bytes()));
        let expected = hash.clone();
        let server = MockServer::spawn(move |request| {
            if request.contains("/sync/manifest") {
                (
                    200,
                    format!(
                        r#"{{"workspaceId":"ws-1","name":"个人空间","role":4,"nodes":[
                            {{"id":"n1","parentId":null,"name":"a.md","kind":1,
                              "treeVersion":1,"sortOrder":0,"currentRevisionId":"r1",
                              "revision":{{"id":"r1","sha256":"{expected}","length":{},"contentType":"text/markdown","createdAt":"1"}}}}]}}"#,
                        body.len()
                    ),
                    vec![("ETag".into(), "\"m1\"".into())],
                )
            } else if request.contains("/revisions/r1/content") {
                (200, body.into(), vec![])
            } else if request.starts_with("GET /v1/workspaces ") {
                (
                    200,
                    r#"[{"id":"ws-1","name":"个人空间","kind":0,"role":4}]"#.into(),
                    vec![],
                )
            } else {
                (404, "{}".into(), vec![])
            }
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "full");
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let report = sync_all(
            &mut connection,
            &client(&server.origin),
            &store,
            "token",
            &DesktopPolicy::default(),
        )
        .await
        .unwrap();
        assert_eq!(report.downloaded, 1);
        assert_eq!(report.upserted, 1);
        assert!(store.exists(&hash));
        let name: String = connection
            .query_row("SELECT name FROM nodes WHERE id='n1'", [], |row| row.get(0))
            .unwrap();
        assert_eq!(name, "a.md");
    }

    #[tokio::test]
    async fn unpinned_workspace_still_drains_outbox() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PUT /v1/workspaces/ws-1/files/") {
                return (201, r#"{"id":"srv-1","revisionId":"rev-1"}"#.into(), vec![]);
            }
            if request.starts_with("GET /v1/workspaces ") {
                return (
                    200,
                    r#"[{"id":"ws-1","name":"共享","kind":1,"role":4}]"#.into(),
                    vec![],
                );
            }
            (500, "{}".into(), vec![])
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "none");
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        // 先把空间移出离线范围，再产生一条待写回的修改。
        OutboxEngine::new(&mut connection, &store)
            .save_file("ws-1", None, None, "a.md", 1, "草稿".as_bytes())
            .unwrap();
        let report = sync_all(
            &mut connection,
            &client(&server.origin),
            &store,
            "token",
            &DesktopPolicy::default(),
        )
        .await
        .unwrap();
        assert_eq!(report.workspaces, 0, "未固定离线的空间不拉清单");
        assert_eq!(server.count("/sync/manifest"), 0);
        assert_eq!(
            report.succeeded, 1,
            "队列必须照常写回，否则草稿永远发不出去"
        );
        let state: String = connection
            .query_row(
                "SELECT local_state FROM nodes WHERE name='a.md'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(state, "synced");
    }

    #[tokio::test]
    async fn non_pinned_workspace_is_skipped() {
        let server = MockServer::spawn(|request| {
            if request.contains("/v1/workspaces") {
                (
                    200,
                    r#"[{"id":"ws-1","name":"共享","kind":1,"role":1}]"#.into(),
                    vec![],
                )
            } else {
                (500, "{}".into(), vec![])
            }
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "none");
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let report = sync_all(
            &mut connection,
            &client(&server.origin),
            &store,
            "token",
            &DesktopPolicy::default(),
        )
        .await
        .unwrap();
        assert_eq!(report.workspaces, 0);
        assert_eq!(report.downloaded, 0);
    }

    #[tokio::test]
    async fn sync_pushes_outbox_before_pulling_manifest() {
        let order = std::sync::Arc::new(std::sync::Mutex::new(Vec::<String>::new()));
        let order_clone = order.clone();
        let server = MockServer::spawn(move |request| {
            let line = request.lines().next().unwrap_or_default().to_string();
            order_clone.lock().unwrap().push(line);
            if request.starts_with("GET /v1/workspaces ") {
                return (
                    200,
                    r#"[{"id":"ws-1","name":"个人空间","kind":0,"role":4}]"#.into(),
                    vec![],
                );
            }
            if request.starts_with("PUT /v1/workspaces/ws-1/files/") {
                return (201, r#"{"id":"srv-1","revisionId":"rev-1"}"#.into(), vec![]);
            }
            if request.contains("/sync/manifest") {
                return (304, String::new(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "full");
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        OutboxEngine::new(&mut connection, &store)
            .save_file("ws-1", None, None, "a.md", 1, b"draft")
            .unwrap();

        let report = sync_all(
            &mut connection,
            &client(&server.origin),
            &store,
            "token",
            &DesktopPolicy::default(),
        )
        .await
        .unwrap();
        assert_eq!(report.succeeded, 1);
        let log = order.lock().unwrap().clone();
        let put_idx = log
            .iter()
            .position(|r| r.starts_with("PUT /v1/workspaces/ws-1/files/"))
            .unwrap();
        let manifest_idx = log
            .iter()
            .position(|r| r.contains("/sync/manifest"))
            .unwrap();
        assert!(
            put_idx < manifest_idx,
            "同步必须先推 outbox 再拉 manifest: {log:?}"
        );
    }

    #[tokio::test]
    async fn quota_budget_limits_prefetch_and_preserves_unsynced_drafts() {
        let random_ascii = |seed: u64, len: usize| -> String {
            let mut x = seed;
            (0..len)
                .map(|_| {
                    x = x
                        .wrapping_mul(6364136223846793005)
                        .wrapping_add(1442695040888963407);
                    (b'!' + ((x >> 32) % 94) as u8) as char
                })
                .collect()
        };
        let large_a = random_ascii(101, 420);
        let large_b = random_ascii(202, 420);
        let hash_a = crate::config::to_hex(&sha2::Sha256::digest(large_a.as_bytes()));
        let hash_b = crate::config::to_hex(&sha2::Sha256::digest(large_b.as_bytes()));
        let ha = hash_a.clone();
        let hb = hash_b.clone();
        let a_clone = large_a.clone();
        let b_clone = large_b.clone();
        let server = MockServer::spawn(move |request| {
            if request.starts_with("GET /v1/workspaces ") {
                return (
                    200,
                    r#"[{"id":"ws-1","name":"个人","kind":0,"role":4}]"#.into(),
                    vec![],
                );
            }
            if request.contains("/sync/manifest") {
                return (
                    200,
                    format!(
                        r#"{{"workspaceId":"ws-1","name":"个人","metadataVersion":1,"role":4,"nodes":[
                            {{"id":"n1","name":"a.md","kind":1,"treeVersion":1,"sortOrder":1,"currentRevisionId":"rev-a","revision":{{"id":"rev-a","sha256":"{ha}","length":420,"contentType":"text/markdown","createdAt":"2026-11-10T00:00:00Z"}}}},
                            {{"id":"n2","name":"b.md","kind":1,"treeVersion":1,"sortOrder":2,"currentRevisionId":"rev-b","revision":{{"id":"rev-b","sha256":"{hb}","length":420,"contentType":"text/markdown","createdAt":"2026-11-10T00:00:00Z"}}}}
                        ]}}"#
                    ),
                    vec![("ETag".into(), "\"etag-q\"".into())],
                );
            }
            if request.contains("/revisions/rev-a/content") {
                return (200, a_clone.clone(), vec![]);
            }
            if request.contains("/revisions/rev-b/content") {
                return (200, b_clone.clone(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "full");
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let draft_meta = store.put(b"unsynced local draft", true).unwrap();
        connection
            .execute(
                "INSERT INTO drafts (node_id, content_sha256, updated_at) VALUES ('local-draft', ?1, '1')",
                params![draft_meta.sha256],
            )
            .unwrap();
        let policy = DesktopPolicy {
            cache_limit_bytes: 500,
            ..DesktopPolicy::default()
        };
        let report = sync_all(
            &mut connection,
            &client(&server.origin),
            &store,
            "token",
            &policy,
        )
        .await
        .unwrap();
        assert!(
            report.quota_exceeded,
            "超出 cacheLimitBytes 时应设置 quota_exceeded 标志"
        );
        assert!(report.downloaded < 2, "预算不允许下载全部文件");
        assert!(report.online_only >= 1, "超出配额节点应保持 online_only");
        assert!(
            store.exists(&draft_meta.sha256),
            "配额触发后不得删除未同步草稿"
        );
    }

    #[tokio::test]
    async fn report_conflicts_accumulate_drain_and_manifest_conflicts() {
        let server = MockServer::spawn(|request| {
            if request.starts_with("PATCH /v1/workspaces/ws-1/files/nodes/n1") {
                return (
                    412,
                    r#"{"error":"revision_conflict","currentRevisionId":"rev-server"}"#.into(),
                    vec![],
                );
            }
            if request.contains("/sync/manifest") {
                return (
                    200,
                    r#"{"workspaceId":"ws-1","name":"个人空间","metadataVersion":1,"role":4,"nodes":[]}"#.into(),
                    vec![("ETag".into(), "\"etag-1\"".into())],
                );
            }
            (404, "{}".into(), vec![])
        });
        let dir = tempfile::tempdir().unwrap();
        let mut connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        seed_workspace(&connection, "ws-1", "full");
        connection
            .execute(
                "INSERT INTO nodes (id, server_id, workspace_id, parent_id, name, normalized_name,
                     kind, tree_version, current_revision_id, server_revision_id, local_state)
                 VALUES ('n1','srv-n1','ws-1',NULL,'a.md','A.MD',1,1,'rev-1','rev-1','queued')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO outbox (op_id, seq, workspace_id, op_type, node_id, base_revision_id,
                     base_tree_version, payload_json, state, created_at, updated_at)
                 VALUES ('o1',1,'ws-1','rename','n1','rev-1',1,'{\"name\":\"b.md\"}','pending','1','1')",
                [],
            )
            .unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let report = sync_workspace(
            &mut connection,
            &client(&server.origin),
            &store,
            "token",
            "ws-1",
            &DesktopPolicy::default(),
        )
        .await
        .unwrap();
        assert_eq!(
            report.conflicts, 2,
            "outbox 冲突与清单远端删除冲突必须累加，而不是用清单结果覆写"
        );
    }
}
