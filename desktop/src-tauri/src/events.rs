use serde::Serialize;
use tauri::{AppHandle, Emitter};

/// IPC 事件名：前端只依赖这三个频道（§4.3）。
pub const SYNC_STATE: &str = "sync:state";
pub const CONFLICT_NEW: &str = "conflict:new";
pub const AUTH_REQUIRED: &str = "auth:required";

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SyncStateEvent {
    /// 为空表示全量同步。
    pub workspace_id: Option<String>,
    pub phase: String,
    pub pending_ops: i64,
    pub conflicts: i64,
    pub online_only: i64,
    pub message: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ConflictEvent {
    pub workspace_id: String,
    pub node_id: String,
    pub kind: String,
    pub count: i64,
}

pub const REVISION_SYNCED: &str = "desktop:revision-synced";

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RevisionSynced {
    pub workspace_id: String,
    pub node_id: String,
    pub local_revision_id: String,
    pub server_revision_id: String,
    pub server_etag: String,
}

pub fn emit_revisions(app: &AppHandle, revisions: &[RevisionSynced]) {
    for revision in revisions {
        let _ = app.emit(REVISION_SYNCED, revision);
    }
}

pub fn emit_sync_state(app: &AppHandle, event: SyncStateEvent) {
    let _ = app.emit(SYNC_STATE, event);
}

pub fn emit_conflict(app: &AppHandle, event: ConflictEvent) {
    let _ = app.emit(CONFLICT_NEW, event);
}

pub fn emit_auth_required(app: &AppHandle) {
    // 令牌失效时前端切回登录页；outbox 与草稿保留（§5.1）。
    let _ = app.emit(AUTH_REQUIRED, ());
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn event_names_are_stable() {
        assert_eq!(SYNC_STATE, "sync:state");
        assert_eq!(CONFLICT_NEW, "conflict:new");
        assert_eq!(AUTH_REQUIRED, "auth:required");
    }

    #[test]
    fn payloads_use_camel_case() {
        let payload = SyncStateEvent {
            workspace_id: Some("w1".into()),
            phase: "pulling".into(),
            pending_ops: 2,
            conflicts: 1,
            online_only: 0,
            message: None,
        };
        let json = serde_json::to_string(&payload).unwrap();
        assert!(json.contains("\"workspaceId\":\"w1\""));
        assert!(json.contains("\"pendingOps\":2"));
    }
}
