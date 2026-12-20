use super::*;
use crate::{auth::MemoryCredentials, config, pairing::PairingRequest, state::DesktopAccessStatus};
use serde_json::Value;
use std::{
    net::TcpListener,
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
    sync::Arc,
    time::Duration,
};
use zeroize::Zeroizing;

struct Kestrel {
    child: Child,
}

impl Drop for Kestrel {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

struct Fixture<'a> {
    binary: PathBuf,
    connection: &'a str,
    data: PathBuf,
    port: u16,
    origin: Url,
}

impl Fixture<'_> {
    fn command(&self) -> Command {
        let mut command = Command::new(&self.binary);
        command
            .env("DOTNET_ENVIRONMENT", "Production")
            .env("ASPNETCORE_ENVIRONMENT", "Production")
            .env("CAIRN_AUTH_MODE", "PersonalLocal")
            .env("CAIRN_DATA_DIR", &self.data)
            .env("CAIRN_BIND_HOST", "127.0.0.1")
            .env("CAIRN_PORT", self.port.to_string())
            .env("CAIRN_PUBLIC_BASE_URL", "")
            .env("CAIRN_SITES_BASE_URL", "")
            .env("CAIRN_KNOWN_PROXIES", "")
            .env("ConnectionStrings__Main", self.connection);
        command
    }

    async fn start(&self) -> Kestrel {
        let mut server = Kestrel {
            child: self
                .command()
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
                .unwrap(),
        };
        let http = config::http_client(Some(&self.origin)).unwrap();
        let health = self.origin.join("health/live").unwrap();
        for _ in 0..200 {
            assert!(
                server.child.try_wait().unwrap().is_none(),
                "Cairn exited before becoming ready"
            );
            if http
                .get(health.clone())
                .timeout(Duration::from_millis(200))
                .send()
                .await
                .is_ok_and(|res| res.status().is_success())
            {
                return server;
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
        panic!("Cairn did not start");
    }

    fn cli(&self, args: &[&str]) -> Value {
        let output = self.command().args(args).output().unwrap();
        assert!(
            output.status.success(),
            "Cairn local command failed: {}",
            args[0]
        );
        serde_json::from_slice(&output.stdout).unwrap()
    }

    fn pairing(&self) -> PairingRequest {
        let mut json = self.cli(&["pair", "desktop", "--url", self.origin.as_str()]);
        let Value::String(link) = json["link"].take() else {
            panic!("Cairn did not issue a desktop link")
        };
        let link = Zeroizing::new(link);
        PairingRequest::parse(&link).unwrap()
    }
}

struct FailingCredentialStore;
impl CredentialStore for FailingCredentialStore {
    fn get(&self, _: &str) -> crate::Result<Option<String>> {
        Ok(None)
    }
    fn set(&self, _: &str, _: &str) -> crate::Result<()> {
        Err(AppError::Storage(
            "simulated credential storage failure".into(),
        ))
    }
    fn delete(&self, _: &str) -> crate::Result<()> {
        Ok(())
    }
}

async fn sync_live(state: &DesktopState) -> engine::SyncReport {
    let epoch = state.verify_online_access().await.unwrap();
    let auth = state.auth().await.unwrap();
    let client = state.authenticated_api_client(&auth, epoch);
    let token = auth.access_token().await.unwrap();
    let mut guard = state.session_lock().await;
    let session = require_session(&mut guard).unwrap();
    engine::sync_all(
        &mut session.connection,
        &client,
        &session.store,
        &token,
        &state.policy(),
    )
    .await
    .unwrap()
}

async fn network_file(
    state: &DesktopState,
    method: Method,
    path: &str,
    tag: (&str, &str),
    body: &[u8],
) -> ApiPayload {
    let epoch = state.current_sync_epoch();
    let media = if matches!(method, Method::PATCH | Method::POST) {
        "application/json"
    } else if path.ends_with(".pdf") {
        "application/pdf"
    } else if path.ends_with(".png") {
        "image/png"
    } else if path.ends_with(".mp3") {
        "audio/mpeg"
    } else {
        "text/markdown"
    };
    api_with_recovery(
        state,
        epoch,
        method,
        path,
        &[
            ("Content-Type".into(), media.into()),
            (tag.0.into(), tag.1.into()),
        ],
        body,
        false,
    )
    .await
    .unwrap()
}

#[tokio::test]
#[ignore = "Requires a fresh PostgreSQL 18 database and a Release build of Cairn.Server"]
async fn kestrel_pair_offline_conflict_expiry_and_revocation() {
    let connection = std::env::var("CAIRN_DESKTOP_TEST_CONNECTION_STRING")
        .expect("supply the connection for an empty PostgreSQL 18 database");
    let root = tempfile::tempdir().unwrap();
    let binary = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../src/Cairn.Server/bin/Release/net10.0")
        .join(if cfg!(windows) {
            "cairn-server.exe"
        } else {
            "cairn-server"
        });
    let port = TcpListener::bind("127.0.0.1:0")
        .unwrap()
        .local_addr()
        .unwrap()
        .port();
    let fixture = Fixture {
        binary,
        connection: &connection,
        data: root.path().join("server"),
        port,
        origin: Url::parse(&format!("http://127.0.0.1:{port}/")).unwrap(),
    };
    let running = fixture.start().await;

    let failing = DesktopState::with_credentials(
        root.path().join("failing-config"),
        root.path().join("failing-data"),
        Arc::new(FailingCredentialStore),
    )
    .unwrap();
    assert!(matches!(
        failing.pair(fixture.pairing(), false, None).await,
        Err(AppError::Storage(_))
    ));
    assert!(!config::config_path(&root.path().join("failing-config")).exists());
    assert!(!root.path().join("failing-data").exists());

    let config_root = root.path().join("desktop-config");
    let data_root = root.path().join("desktop-data");
    let creds: Arc<dyn CredentialStore> = Arc::new(MemoryCredentials::default());
    let new_state = || {
        DesktopState::with_credentials(config_root.clone(), data_root.clone(), creds.clone())
            .unwrap()
    };
    let state = new_state();
    let preview = state.set_pending_pairing(fixture.pairing());
    assert!(
        state
            .confirm_pairing(preview.id, false, Some("Cairn R1 Test".into()))
            .await
            .unwrap()
            .signed_in
    );
    assert!(state.pending_pairing().is_none());
    let saved = config::load(&config_root).unwrap();
    let account = crate::auth::account_for(&fixture.origin, &saved.instance_id, &saved.user_id);
    let token = state.auth().await.unwrap().load().unwrap().unwrap();
    assert!(creds.get(&account).unwrap().is_some());
    let raw = std::fs::read_to_string(config::config_path(&config_root)).unwrap();
    assert!(!raw.contains(&token.access_token) && !raw.contains(&token.refresh_token));
    let configured_instance = config::instance_origin(&fixture.origin, &saved.instance_id);
    assert!(
        config::data_dir(&data_root, &configured_instance, &saved.user_id)
            .join("knowledge.db")
            .is_file()
    );

    let workspace = state.policy().default_workspace_id;
    let path = format!("/v1/workspaces/{workspace}/files/note.md");
    let tree = format!("/v1/workspaces/{workspace}/files/tree");
    assert_eq!(
        network_file(
            &state,
            Method::GET,
            &tree,
            ("Content-Type", "text/markdown"),
            b""
        )
        .await
        .status,
        200
    );
    let created = network_file(
        &state,
        Method::PUT,
        &path,
        ("If-None-Match", "*"),
        b"# Base text",
    )
    .await;
    assert_eq!(created.status, 201);
    let tag = created.headers.get("etag").unwrap();
    let pdf = format!("/v1/workspaces/{workspace}/files/example.pdf");
    let pdf_bytes = b"%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\n%%EOF";
    assert_eq!(
        network_file(&state, Method::PUT, &pdf, ("If-None-Match", "*"), pdf_bytes)
            .await
            .status,
        201
    );
    let image = format!("/v1/workspaces/{workspace}/files/cached.png");
    let png = b"\x89PNG\r\n\x1a\n\0\0\0\rIHDR";
    assert_eq!(
        network_file(&state, Method::PUT, &image, ("If-None-Match", "*"), png)
            .await
            .status,
        201
    );
    let source_node = serde_json::from_slice::<Value>(&created.body).unwrap()["id"]
        .as_str()
        .unwrap()
        .to_owned();
    {
        let guard = state.session_lock().await;
        store_buffer(
            guard.as_ref().unwrap(),
            &state.instance_id(),
            &workspace,
            &source_node,
            Some(EditorBuffer {
                file_path: "note.md".into(),
                content: "# Unsaved before restart".into(),
                etag: tag.clone(),
            }),
        )
        .unwrap();
    }
    assert_eq!(state.unsynced_summary().await.unwrap().editor_buffers, 1);
    let replay_path = format!("/v1/workspaces/{workspace}/files/replay.md");
    let replay_base = network_file(
        &state,
        Method::PUT,
        &replay_path,
        ("If-None-Match", "*"),
        b"base",
    )
    .await;
    assert_eq!(replay_base.status, 201);
    assert_eq!(sync_live(&state).await.downloaded, 4);
    {
        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        let sha = session.connection.query_row(
            "SELECT r.sha256 FROM revisions r JOIN nodes n ON n.current_revision_id=r.id WHERE n.name='example.pdf'",
            [], |row| row.get::<_, String>(0),
        ).unwrap();
        session.store.remove(&sha).unwrap();
    }
    let repaired = sync_live(&state).await;
    assert_eq!(
        repaired.downloaded, 1,
        "304 repairs an evicted full-mode PDF"
    );
    assert_eq!(repaired.upserted, 0);
    drop(running);
    let mut signaled = None;
    assert!(
        publish_sync_access(&state, state.verify_online_access(), |status| signaled =
            Some(status))
        .await
        .is_err()
    );
    assert_eq!(signaled, Some(DesktopAccessStatus::NetworkOffline));
    drop(state);

    let restored = new_state();
    restored.initialize().await.unwrap();
    assert_eq!(
        restored.desktop_access_status().await,
        DesktopAccessStatus::NetworkOffline
    );
    let offline = dispatch_api(&restored, Method::GET, &path, HashMap::new(), &[], false)
        .await
        .unwrap();
    assert_eq!(offline.body, b"# Base text");
    for (route, mime, expected) in [
        (&pdf, "application/pdf", pdf_bytes.as_slice()),
        (&image, "image/png", png.as_slice()),
    ] {
        let head = dispatch_api(&restored, Method::HEAD, route, HashMap::new(), &[], false)
            .await
            .unwrap();
        assert_eq!(head.status, 200);
        assert!(head.body.is_empty());
        assert_eq!(head.headers["content-type"], mime);
        assert_eq!(head.headers["content-length"], expected.len().to_string());
        assert!(!head.headers["etag"].is_empty());
        let node = &head.headers["x-cairn-node-id"];
        let by_id = format!("/v1/workspaces/{workspace}/files/nodes/{node}/content");
        let get = dispatch_api(&restored, Method::GET, &by_id, HashMap::new(), &[], false)
            .await
            .unwrap();
        assert_eq!(get.headers, head.headers);
        assert_eq!(get.body, expected);
    }
    assert_eq!(restored.unsynced_summary().await.unwrap().editor_buffers, 1);
    {
        let guard = restored.session_lock().await;
        let drafts = gather_drafts(guard.as_ref().unwrap(), &workspace).unwrap();
        assert!(drafts
            .iter()
            .any(|draft| draft.bytes == b"# Unsaved before restart"));
    }
    let queued_replay = dispatch_api(
        &restored,
        Method::PUT,
        &replay_path,
        HashMap::from([
            ("if-match".into(), replay_base.headers["etag"].clone()),
            ("content-type".into(), "text/markdown".into()),
        ]),
        b"offline edit",
        false,
    )
    .await
    .unwrap();
    let local_etag = queued_replay.headers["etag"].clone();
    let headers = HashMap::from([
        ("If-Match".into(), tag.clone()),
        ("Content-Type".into(), "text/markdown".into()),
    ]);
    let queued = queue_local_write(
        &restored,
        restored.current_sync_epoch(),
        &path,
        headers.clone(),
        b"# Offline local text",
    )
    .await
    .unwrap();
    assert_eq!(queued.status, 200);
    let pending_head = dispatch_api(&restored, Method::HEAD, &path, HashMap::new(), &[], false)
        .await
        .unwrap();
    assert_eq!(pending_head.headers["etag"], queued.headers["etag"]);
    assert_eq!(
        pending_head.headers["content-length"],
        b"# Offline local text".len().to_string()
    );
    assert!(pending_head.body.is_empty());
    {
        let guard = restored.session_lock().await;
        let session = guard.as_ref().unwrap();
        assert_eq!(
            search::search(&session.connection, "Offline local", 10, 7)
                .unwrap()
                .len(),
            1
        );
    }

    let mut expired_policy = restored.policy();
    expired_policy.offline_lease_expires_unix = 1;
    restored.set_policy(expired_policy);
    assert_eq!(
        restored.desktop_access_status().await,
        DesktopAccessStatus::LeaseExpired
    );
    assert!(matches!(
        queue_local_write(
            &restored,
            restored.current_sync_epoch(),
            &path,
            headers,
            b"must not replace"
        )
        .await,
        Err(AppError::LeaseExpired)
    ));
    assert_eq!(restored.unsynced_summary().await.unwrap().pending_ops, 2);

    let instance_path = fixture.data.join("server.json");
    let original = std::fs::read(&instance_path).unwrap();
    let mut altered: Value = serde_json::from_slice(&original).unwrap();
    altered["instanceId"] = serde_json::json!(uuid::Uuid::now_v7());
    std::fs::write(&instance_path, serde_json::to_vec(&altered).unwrap()).unwrap();
    let changed = fixture.start().await;
    assert!(matches!(
        restored.verify_online_access().await,
        Err(AppError::InstanceMismatch)
    ));
    assert_eq!(
        restored.desktop_access_status().await,
        DesktopAccessStatus::InstanceMismatch
    );
    assert_eq!(restored.unsynced_summary().await.unwrap().pending_ops, 2);
    drop(changed);
    std::fs::write(&instance_path, original).unwrap();

    let running = fixture.start().await;
    restored.verify_online_access().await.unwrap();
    let mut audio = b"ID3".to_vec();
    audio.resize(256, 0);
    let media = format!("/v1/workspaces/{workspace}/files/sample.mp3");
    let created_media = network_file(
        &restored,
        Method::PUT,
        &media,
        ("If-None-Match", "*"),
        &audio,
    )
    .await;
    assert_eq!(created_media.status, 201);
    let uri = format!(
        "cairn-asset://localhost/media/{workspace}/current/{}",
        serde_json::from_slice::<Value>(&created_media.body).unwrap()["id"]
            .as_str()
            .unwrap()
    );
    let part =
        crate::protocol::serve_request(&restored, &uri, Method::GET, Some("bytes=0-127")).await;
    assert_eq!(part.status, 206);
    assert_eq!(part.body, audio[..128]);
    assert_eq!(part.content_type, "audio/mpeg");
    assert!(part.csp.contains("sandbox"));
    assert!(part
        .headers
        .contains(&("content-range".into(), "bytes 0-127/256".into())));
    assert!(part
        .headers
        .contains(&("accept-ranges".into(), "bytes".into())));
    let remote = network_file(
        &restored,
        Method::PUT,
        &path,
        ("If-Match", tag),
        b"# Remote edit",
    )
    .await;
    assert_eq!(remote.status, 200);
    let replayed = sync_live(&restored).await;
    assert_eq!(replayed.conflicts, 1);
    assert_eq!(replayed.revisions.len(), 1);
    let acknowledged = &replayed.revisions[0];
    assert_eq!(acknowledged.workspace_id, workspace);
    assert!(crate::outbox::etags_match(
        &local_etag,
        Some(&acknowledged.local_revision_id)
    ));
    let next = dispatch_api(
        &restored,
        Method::PUT,
        &replay_path,
        HashMap::from([
            ("if-match".into(), local_etag.clone()),
            ("content-type".into(), "text/markdown".into()),
        ]),
        b"next edit without reopening",
        false,
    )
    .await
    .unwrap();
    assert_eq!(next.status, 200);
    let remote_replay = network_file(
        &restored,
        Method::PUT,
        &replay_path,
        ("If-Match", &next.headers["etag"]),
        b"remote changes",
    )
    .await;
    assert_eq!(remote_replay.status, 200);
    let conflict = dispatch_api(
        &restored,
        Method::PUT,
        &replay_path,
        HashMap::from([
            ("if-match".into(), local_etag),
            ("content-type".into(), "text/markdown".into()),
        ]),
        b"a stale edit",
        false,
    )
    .await
    .unwrap();
    assert_eq!(conflict.status, 412);
    {
        let mut guard = restored.session_lock().await;
        let session = require_session(&mut guard).unwrap();
        let conflict = OutboxEngine::new(&mut session.connection, &session.store)
            .conflicts(&workspace)
            .unwrap()
            .pop()
            .unwrap();
        let diff = load_local_conflict_snapshot(session, &workspace, &conflict.id, 7)
            .unwrap()
            .contents;
        assert_eq!(diff.base_text.as_deref(), Some("# Base text"));
        assert_eq!(diff.local_text.as_deref(), Some("# Offline local text"));
        assert_eq!(diff.server_text.as_deref(), Some("# Remote edit"));
        OutboxEngine::new(&mut session.connection, &session.store)
            .resolve(&conflict.id, "keep_local", &workspace, None, None)
            .unwrap();
    }
    assert_eq!(sync_live(&restored).await.succeeded, 1);
    let merged = network_file(
        &restored,
        Method::GET,
        &path,
        ("Content-Type", "text/markdown"),
        b"",
    )
    .await;
    assert_eq!(merged.body, b"# Offline local text");

    let rebased_headers = HashMap::from([
        ("If-Match".into(), merged.headers["etag"].clone()),
        ("Content-Type".into(), "text/markdown".into()),
    ]);
    assert_eq!(
        queue_local_write(
            &restored,
            restored.current_sync_epoch(),
            &path,
            rebased_headers,
            b"# Preserve after revocation"
        )
        .await
        .unwrap()
        .status,
        200
    );
    let list = fixture.cli(&["devices", "list"]);
    let active = list["devices"]
        .as_array()
        .unwrap()
        .iter()
        .find(|device| device["revokedAt"].is_null())
        .unwrap();
    fixture.cli(&["devices", "revoke", active["id"].as_str().unwrap()]);
    let mut signaled = None;
    assert!(matches!(
        publish_sync_access(&restored, restored.verify_online_access(), |status| {
            signaled = Some(status)
        })
        .await,
        Err(AppError::AuthRequired)
    ));
    assert_eq!(signaled, Some(DesktopAccessStatus::DeviceRevoked));
    assert_eq!(
        restored.desktop_access_status().await,
        DesktopAccessStatus::DeviceRevoked
    );
    assert!(config::load(&config_root).unwrap().device_revoked);
    assert!(matches!(
        restored.pair(fixture.pairing(), false, None).await,
        Err(AppError::Conflict(_))
    ));
    {
        let guard = restored.session_lock().await;
        let drafts = gather_drafts(guard.as_ref().unwrap(), &workspace).unwrap();
        assert!(drafts
            .iter()
            .any(|draft| draft.bytes == b"# Preserve after revocation"));
        assert!(drafts
            .iter()
            .any(|draft| draft.bytes == b"# Unsaved before restart"));
        let folder = root.path().join("export");
        assert_eq!(write_drafts_to_folder(&drafts, &folder).unwrap(), 2);
        assert_eq!(write_drafts_to_folder(&drafts, &folder).unwrap(), 2);
        let exported = std::fs::read_dir(folder.join(&drafts[0].workspace_name))
            .unwrap()
            .count();
        assert_eq!(exported, 4);
    }
    drop(restored);
    let revoked_restart = new_state();
    revoked_restart.initialize().await.unwrap();
    assert_eq!(
        revoked_restart.desktop_access_status().await,
        DesktopAccessStatus::DeviceRevoked
    );
    assert_eq!(
        revoked_restart
            .unsynced_summary()
            .await
            .unwrap()
            .pending_ops,
        1
    );
    let cancelled = revoked_restart.set_pending_pairing(fixture.pairing());
    revoked_restart.cancel_pairing(cancelled.id);
    assert!(revoked_restart.pending_pairing().is_none());
    let replacement = revoked_restart.set_pending_pairing(fixture.pairing());
    assert!(matches!(
        revoked_restart
            .confirm_pairing(replacement.id, false, Some("Replacement".into()))
            .await,
        Err(AppError::Conflict(_))
    ));
    assert!(matches!(
        revoked_restart.logout().await,
        Err(AppError::Conflict(_))
    ));
    assert_eq!(
        revoked_restart.pending_pairing().unwrap().id,
        replacement.id
    );
    let summary = revoked_restart.unsynced_summary().await.unwrap();
    revoked_restart
        .logout_confirmed(Some(summary.summary_version))
        .await
        .unwrap();
    assert_eq!(
        revoked_restart.pending_pairing().unwrap().id,
        replacement.id
    );
    for (invalid, valid) in [
        ("a".repeat(81), "a".repeat(80)),
        (
            format!("{}😀", "a".repeat(79)),
            format!("{}😀", "a".repeat(78)),
        ),
    ] {
        let preview = if revoked_restart.pending_pairing().is_none() {
            revoked_restart.set_pending_pairing(fixture.pairing())
        } else {
            revoked_restart.pending_pairing().unwrap()
        };
        assert!(matches!(
            revoked_restart
                .confirm_pairing(preview.id, false, Some(invalid))
                .await,
            Err(AppError::Validation(_))
        ));
        assert_eq!(revoked_restart.pending_pairing().unwrap().id, preview.id);
        assert!(
            revoked_restart
                .confirm_pairing(preview.id, false, Some(valid))
                .await
                .unwrap()
                .signed_in
        );
        assert!(revoked_restart.pending_pairing().is_none());
        revoked_restart.logout().await.unwrap();
    }

    let state = new_state();
    state
        .confirm_pairing(state.set_pending_pairing(fixture.pairing()).id, false, None)
        .await
        .unwrap();
    exercise_save_transitions(&fixture, running, state, new_state, root.path()).await;
}

async fn workbench_save(
    state: &DesktopState,
    path: &str,
    tag: (&str, &str),
    body: &[u8],
) -> ApiPayload {
    dispatch_api(
        state,
        Method::PUT,
        path,
        HashMap::from([
            (tag.0.into(), tag.1.into()),
            ("content-type".into(), "text/markdown".into()),
        ]),
        body,
        false,
    )
    .await
    .unwrap()
}

async fn workbench_read(state: &DesktopState, path: &str, network_only: bool) -> ApiPayload {
    dispatch_api(state, Method::GET, path, HashMap::new(), &[], network_only)
        .await
        .unwrap()
}

async fn exercise_save_transitions(
    fixture: &Fixture<'_>,
    mut running: Kestrel,
    mut state: DesktopState,
    reopen: impl Fn() -> DesktopState,
    root: &Path,
) {
    let peer = DesktopState::with_credentials(
        root.join("peer-config"),
        root.join("peer-data"),
        Arc::new(MemoryCredentials::default()),
    )
    .unwrap();
    peer.confirm_pairing(peer.set_pending_pairing(fixture.pairing()).id, false, None)
        .await
        .unwrap();
    let workspace = state.policy().default_workspace_id;
    let online_paths = ["online-to-offline.md", "online-to-offline-conflict.md"]
        .map(|name| format!("/v1/workspaces/{workspace}/files/{name}"));
    let offline_paths = ["offline-to-online.md", "use-server.md", "overwrite.md"]
        .map(|name| format!("/v1/workspaces/{workspace}/files/{name}"));
    let mut baseline = HashMap::new();
    let mut documents = HashMap::new();
    for path in online_paths.iter().chain(&offline_paths) {
        let created = network_file(
            &peer,
            Method::PUT,
            path,
            ("If-None-Match", "*"),
            b"Initial version A",
        )
        .await;
        assert_eq!(created.status, 201);
        baseline.insert(path, created.headers["etag"].clone());
        documents.insert(
            path,
            serde_json::from_slice::<Value>(&created.body).unwrap(),
        );
    }
    sync_live(&state).await;

    let mut online_tag = HashMap::new();
    for path in &online_paths {
        let saved = workbench_save(
            &state,
            path,
            ("If-Match", &baseline[path]),
            b"Authoritative bravo indexed",
        )
        .await;
        assert_eq!(saved.status, 200);
        assert!(matches!(saved.response_source, ResponseSource::Network));
        online_tag.insert(path, saved.headers["etag"].clone());
        assert_ne!(online_tag[path], baseline[path]);
    }
    let new_path = format!("/v1/workspaces/{workspace}/files/online-created.md");
    let created = workbench_save(
        &state,
        &new_path,
        ("If-None-Match", "*"),
        b"Created and cached",
    )
    .await;
    assert_eq!(created.status, 201);
    drop(running);

    {
        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        let hits = search::search(&session.connection, "bravo", 10, 7).unwrap();
        assert_eq!(hits.len(), 2);
        for path in &online_paths {
            let revision = uuid::Uuid::parse_str(online_tag[path].trim_matches('"')).unwrap();
            let (source, sha, encryption): (String, String, String) = session.connection.query_row(
                "SELECT r.source,r.sha256,b.encryption FROM revisions r JOIN blobs b ON b.sha256=r.sha256
                 JOIN nodes n ON n.current_revision_id=r.id WHERE r.id=?1 AND n.server_revision_id=r.id",
                [revision.to_string()], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            ).unwrap();
            assert_eq!(source, "server");
            assert_eq!(encryption, "xchacha20poly1305");
            assert_eq!(
                session.store.get(&sha).unwrap(),
                b"Authoritative bravo indexed"
            );
        }
    }

    assert_eq!(
        workbench_read(&state, &new_path, false).await.body,
        b"Created and cached"
    );
    let mut offline_tag = HashMap::new();
    for path in &online_paths {
        let cached = workbench_read(&state, path, false).await;
        assert_eq!(cached.body, b"Authoritative bravo indexed");
        assert_eq!(cached.headers["etag"], online_tag[path]);
        let saved = workbench_save(
            &state,
            path,
            ("If-Match", &online_tag[path]),
            b"Offline charlie after online save",
        )
        .await;
        assert_eq!(saved.status, 200);
        assert!(matches!(
            saved.response_source,
            ResponseSource::QueuedLocalWrite
        ));
        offline_tag.insert(path, saved.headers["etag"].clone());
    }
    drop(state);
    state = reopen();
    state.initialize().await.unwrap();
    for path in &online_paths {
        let cached = workbench_read(&state, path, false).await;
        assert_eq!(cached.body, b"Offline charlie after online save");
        assert_eq!(cached.headers["etag"], offline_tag[path]);
    }
    running = fixture.start().await;
    let conflict_path = &online_paths[1];
    let remote = network_file(
        &peer,
        Method::PUT,
        conflict_path,
        ("If-Match", &online_tag[conflict_path]),
        b"Remote edit B2 after online save",
    )
    .await;
    assert_eq!(remote.status, 200);
    let report = sync_live(&state).await;
    assert_eq!((report.succeeded, report.conflicts), (1, 1));
    assert_eq!(
        workbench_read(&state, &online_paths[0], true).await.body,
        b"Offline charlie after online save"
    );
    assert_eq!(
        workbench_read(&state, conflict_path, true).await.body,
        b"Remote edit B2 after online save"
    );
    {
        let guard = state.session_lock().await;
        let session = guard.as_ref().unwrap();
        let base: String = session.connection.query_row(
            "SELECT base_revision_id FROM conflicts WHERE server_revision_id=?1 AND workspace_id=?2",
            rusqlite::params![serde_json::from_slice::<Value>(&remote.body).unwrap()["revisionId"].as_str(), workspace],
            |row| row.get(0),
        ).unwrap();
        assert!(crate::outbox::etags_match(
            &online_tag[conflict_path],
            Some(&base)
        ));
    }

    for (path, choice) in offline_paths.iter().zip([None, Some(false), Some(true)]) {
        drop(running);
        let first = workbench_save(
            &state,
            path,
            ("If-Match", &baseline[path]),
            b"First offline edit L1",
        )
        .await;
        assert!(matches!(
            first.response_source,
            ResponseSource::QueuedLocalWrite
        ));
        assert_eq!(first.status, 200);
        let node = documents[path]["id"].as_str().unwrap();
        {
            let mut guard = state.session_lock().await;
            store_buffer(
                require_session(&mut guard).unwrap(),
                &state.instance_id(),
                &workspace,
                node,
                Some(EditorBuffer {
                    file_path: path.rsplit('/').next().unwrap().into(),
                    etag: first.headers["etag"].clone(),
                    content: "Second edit L2".into(),
                }),
            )
            .unwrap();
        }
        running = fixture.start().await;
        let moved = if let Some(overwrite) = choice {
            Some(
                move_edit_and_reuse_path(
                    &peer,
                    &workspace,
                    path,
                    &documents[path],
                    &baseline[path],
                    overwrite,
                )
                .await,
            )
        } else {
            None
        };
        // This Save is the first request from the offline workbench after Kestrel comes back.
        let second = workbench_save(
            &state,
            path,
            ("If-Match", &first.headers["etag"]),
            b"Second edit L2",
        )
        .await;
        if let Some((overwrite, (moved_path, canonical_path, reused_tag))) = choice.zip(moved) {
            assert_eq!(second.status, 412);
            assert!(matches!(second.response_source, ResponseSource::Network));
            let conflict_id = &second.headers["x-cairn-conflict-id"];
            let remote = workbench_read(&state, &moved_path, true).await;
            assert_eq!(remote.body, b"Actual intervening remote edit");
            assert_eq!(remote.headers["etag"], second.headers["etag"]);
            assert_eq!(remote.headers["x-cairn-node-id"], node);
            assert_eq!(
                workbench_read(&state, path, false).await.body,
                b"First offline edit L1"
            );

            let mut target = SaveConflictTarget {
                workspace_id: workspace.parse().unwrap(),
                node_id: node.parse().unwrap(),
                conflict_id: Some(conflict_id.clone()),
                path: path.rsplit('/').next().unwrap().into(),
                etag: reused_tag.clone(),
            };
            let draft = "Second edit L2";
            // A stale dialog targeting the reused path must leave both documents and the buffer intact.
            assert_eq!(
                resolve_save_conflict_online(&state, &target, draft, overwrite)
                    .await
                    .unwrap()
                    .status,
                412
            );
            target.path = canonical_path;
            target.etag = remote.headers["etag"].clone();
            target.conflict_id = Some(uuid::Uuid::now_v7().to_string());
            assert!(matches!(
                resolve_save_conflict_online(&state, &target, draft, overwrite).await,
                Err(AppError::Conflict(_))
            ));
            target.conflict_id = Some(conflict_id.clone());

            let before = state.unsynced_summary().await.unwrap().summary_version;
            let resolved = resolve_save_conflict_online(&state, &target, draft, overwrite)
                .await
                .unwrap();
            let chosen = if overwrite {
                draft
            } else {
                "Actual intervening remote edit"
            };
            assert_eq!(resolved.status, 200);
            assert_eq!(resolved.body, chosen.as_bytes());
            assert!(state.unsynced_summary().await.unwrap().summary_version > before);
            let accepted_tag = &resolved.headers["etag"];
            {
                let guard = state.session_lock().await;
                let session = guard.as_ref().unwrap();
                let local = uuid::Uuid::parse_str(first.headers["etag"].trim_matches('"')).unwrap();
                let (ack, resolution, encryption, sha, indexed, buffers): (String, String, String, String, String, i64) =
                    session.connection.query_row(
                        "SELECT a.server_etag,c.resolution,b.encryption,b.sha256,f.body,
                           (SELECT COUNT(*) FROM editor_buffers WHERE node_id=a.node_id)
                           FROM conflicts c JOIN outbox o ON o.op_id=c.op_id AND o.state='done'
                           JOIN revision_acknowledgements a ON a.node_id=c.node_id
                           JOIN nodes n ON n.id=a.node_id AND n.current_revision_id=a.server_revision_id
                           JOIN revisions r ON r.id=n.server_revision_id JOIN blobs b ON b.sha256=r.sha256
                           JOIN search_fts f ON f.node_id=n.id
                          WHERE c.id=?1 AND c.resolved_at IS NOT NULL AND a.local_revision_id=?2",
                        rusqlite::params![conflict_id, local.to_string()],
                        |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?, row.get(4)?, row.get(5)?)),
                    ).unwrap();
                assert_eq!(&ack, accepted_tag);
                assert_eq!(
                    resolution,
                    if overwrite {
                        "keep_local"
                    } else {
                        "keep_server"
                    }
                );
                assert_eq!(encryption, "xchacha20poly1305");
                assert_eq!(session.store.get(&sha).unwrap(), chosen.as_bytes());
                assert!(indexed.contains(chosen));
                assert_eq!(buffers, 0);
            }
            let reopened = workbench_read(&state, &moved_path, false).await;
            assert_eq!(reopened.body, chosen.as_bytes());
            assert_eq!(&reopened.headers["etag"], accepted_tag);
            assert_eq!(reopened.headers["x-cairn-node-id"], node);

            drop(running);
            drop(state);
            state = reopen();
            state.initialize().await.unwrap();
            let cached = workbench_read(&state, &moved_path, false).await;
            assert_eq!(cached.body, chosen.as_bytes());
            assert_eq!(&cached.headers["etag"], accepted_tag);
            assert_eq!(cached.headers["x-cairn-node-id"], node);
            let next = workbench_save(
                &state,
                &moved_path,
                ("If-Match", accepted_tag),
                b"Next offline L3",
            )
            .await;
            assert!(matches!(
                next.response_source,
                ResponseSource::QueuedLocalWrite
            ));
            assert_eq!(next.status, 200);
            running = fixture.start().await;
            let report = sync_live(&state).await;
            assert_eq!((report.succeeded, report.conflicts), (1, 0));
            assert_eq!(
                workbench_read(&state, &moved_path, false).await.body,
                b"Next offline L3"
            );
            let untouched = workbench_read(&peer, path, true).await;
            assert_eq!(untouched.body, b"Replacement document B");
            assert_eq!(untouched.headers["etag"], reused_tag);
            assert_ne!(untouched.headers["x-cairn-node-id"], node);
        } else {
            assert_eq!(second.status, 200);
            assert!(matches!(second.response_source, ResponseSource::Network));
            assert_eq!(
                workbench_read(&state, path, true).await.body,
                b"Second edit L2"
            );
            let guard = state.session_lock().await;
            let session = guard.as_ref().unwrap();
            let local = uuid::Uuid::parse_str(first.headers["etag"].trim_matches('"')).unwrap();
            let (ack, sha, op_state): (String, String, String) = session
                .connection
                .query_row(
                    "SELECT a.server_etag,r.sha256,o.state FROM revision_acknowledgements a
                 JOIN revisions r ON r.id=a.server_revision_id
                 JOIN outbox o ON o.node_id=a.node_id AND o.payload_sha256=r.sha256
                 WHERE a.local_revision_id=?1",
                    [local.to_string()],
                    |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
                )
                .unwrap();
            assert_ne!(ack, second.headers["etag"]);
            assert_eq!(op_state, "done");
            assert_eq!(session.store.get(&sha).unwrap(), b"First offline edit L1");
        }
    }
}

async fn move_edit_and_reuse_path(
    peer: &DesktopState,
    workspace: &str,
    old_path: &str,
    document: &Value,
    baseline: &str,
    overwrite: bool,
) -> (String, String, String) {
    let prefix = format!("/v1/workspaces/{workspace}/files");
    let folder_name = if overwrite {
        "overwrite-target"
    } else {
        "reload-target"
    };
    let folder = network_file(
        peer,
        Method::POST,
        &format!("{prefix}/folders"),
        ("If-None-Match", "*"),
        &serde_json::to_vec(
            &serde_json::json!({"name": folder_name, "parentId": document["parentId"]}),
        )
        .unwrap(),
    )
    .await;
    assert_eq!(folder.status, 201);
    let parent: Value = serde_json::from_slice(&folder.body).unwrap();
    let moved = network_file(
        peer,
        Method::PATCH,
        &format!("{prefix}/nodes/{}", document["id"].as_str().unwrap()),
        ("If-Match", &format!("\"v{}\"", document["treeVersion"])),
        &serde_json::to_vec(&serde_json::json!({"name": "moved.md", "parentId": parent["id"]}))
            .unwrap(),
    )
    .await;
    assert_eq!(moved.status, 200);
    let canonical_path = format!("{folder_name}/moved.md");
    let path = format!("{prefix}/{canonical_path}");
    let edit = network_file(
        peer,
        Method::PUT,
        &path,
        ("If-Match", baseline),
        b"Actual intervening remote edit",
    )
    .await;
    assert_eq!(edit.status, 200);
    let reused = network_file(
        peer,
        Method::PUT,
        old_path,
        ("If-None-Match", "*"),
        b"Replacement document B",
    )
    .await;
    assert_eq!(reused.status, 201);

    // Even a matching B revision is insufficient when the intended identity is A.
    let rejected = dispatch_api(
        peer,
        Method::PUT,
        old_path,
        HashMap::from([
            ("If-Match".into(), reused.headers["etag"].clone()),
            ("Content-Type".into(), "text/markdown".into()),
            (
                "X-Cairn-Node-Id".into(),
                document["id"].as_str().unwrap().into(),
            ),
        ]),
        b"Must not overwrite B",
        true,
    )
    .await
    .unwrap();
    assert_eq!(rejected.status, 412);
    (path, canonical_path, reused.headers["etag"].clone())
}

#[cfg(target_os = "linux")]
#[tokio::test]
#[ignore = "Requires a running embedded Cairn server and a disposable OS Keyring session"]
async fn embedded_ipc_bootstrap_persists_os_keyring_and_blocks_repair_after_revocation() {
    use crate::auth::SystemKeyring;

    let data = PathBuf::from(std::env::var_os("CAIRN_DATA_DIR").expect("set CAIRN_DATA_DIR"));
    let binary = std::env::var_os("CAIRN_TEST_SERVER").expect("set CAIRN_TEST_SERVER");
    let root = tempfile::tempdir().unwrap();
    let config_root = root.path().join("config");
    let cache = root.path().join("cache");
    let state = DesktopState::new(config_root.clone(), cache.clone()).unwrap();

    assert!(state.bootstrap_local(&data).await.unwrap());
    assert!(state.status().await.unwrap().signed_in);
    let auth = state.auth().await.unwrap();
    let account = auth.account().to_string();
    assert!(SystemKeyring.get(&account).unwrap().is_some());
    let saved = std::fs::read_to_string(config::config_path(&config_root)).unwrap();
    assert!(!saved.contains("access_token") && !saved.contains("refresh_token"));

    let command = |args: &[&str]| {
        let output = Command::new(&binary).args(args).output().unwrap();
        assert!(output.status.success(), "Local control command failed");
        serde_json::from_slice::<Value>(&output.stdout).unwrap()
    };
    let before = command(&["devices", "list"]);
    let id = before["devices"]
        .as_array()
        .unwrap()
        .iter()
        .find(|device| device["name"] == "Cairn Desktop")
        .unwrap()["id"]
        .as_str()
        .unwrap();
    command(&["devices", "revoke", id]);
    assert!(matches!(
        state.verify_online_access().await,
        Err(AppError::AuthRequired)
    ));
    assert_eq!(
        state.desktop_access_status().await,
        DesktopAccessStatus::DeviceRevoked
    );
    assert!(config::load(&config_root).unwrap().device_revoked);
    drop(state);

    let restarted = DesktopState::new(config_root.clone(), cache.clone()).unwrap();
    restarted.initialize().await.unwrap();
    assert!(!restarted.bootstrap_local(&data).await.unwrap());
    assert_eq!(
        restarted.desktop_access_status().await,
        DesktopAccessStatus::DeviceRevoked
    );
    restarted.logout().await.unwrap();
    // Exercise the instance-specific block even when the active desktop configuration is cleared.
    std::fs::remove_file(config::config_path(&config_root)).unwrap();
    let unpaired = DesktopState::new(config_root.clone(), cache).unwrap();
    unpaired.initialize().await.unwrap();
    assert!(!unpaired.bootstrap_local(&data).await.unwrap());
    assert_eq!(
        unpaired.desktop_access_status().await,
        DesktopAccessStatus::Unpaired
    );
    assert_eq!(
        command(&["devices", "list"])["devices"]
            .as_array()
            .unwrap()
            .len(),
        before["devices"].as_array().unwrap().len()
    );
    assert!(SystemKeyring.get(&account).unwrap().is_none());
}
