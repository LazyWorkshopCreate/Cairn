use crate::{
    api::ApiClient,
    blob_store::BlobStore,
    config::to_hex,
    error::{AppError, Result},
    path_rules,
};
use reqwest::Method;
use rusqlite::{params, Connection, OptionalExtension};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SiteManifest {
    pub site_id: String,
    pub release_id: String,
    #[serde(default)]
    pub role: Option<i64>,
    #[serde(default)]
    pub assets: Vec<SiteAssetMeta>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SiteAssetMeta {
    pub path: String,
    pub content_type: String,
    pub sha256: String,
    pub length: i64,
}

fn encode_path(path: &str) -> String {
    let mut result = String::new();
    for byte in path.bytes() {
        if byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_' | b'.' | b'~') {
            result.push(byte as char);
        } else {
            result.push_str(&format!("%{byte:02X}"));
        }
    }
    result
}

fn normalized(path: &str) -> String {
    path_rules::normalize_name(path)
}

pub async fn fetch_site_manifest(
    client: &ApiClient,
    token: &str,
    site_id: &str,
    release_id: &str,
) -> Result<SiteManifest> {
    let path = format!("/v1/sites/{site_id}/releases/{release_id}/manifest");
    let response = client
        .request(Method::GET, &path, Some(token), &[], Vec::new())
        .await?;
    if response.status == 403 || response.status == 404 {
        return Err(AppError::SiteCacheRevoked);
    }
    if response.status == 401 {
        return Err(AppError::AuthRequired);
    }
    if response.status != 200 {
        return Err(AppError::Api(format!("站点清单失败：{}", response.status)));
    }
    serde_json::from_slice(&response.body)
        .map_err(|error| AppError::Api(format!("站点清单解析失败：{error}")))
}

pub async fn fetch_site_asset(
    client: &ApiClient,
    token: &str,
    site_id: &str,
    release_id: &str,
    path: &str,
) -> Result<Vec<u8>> {
    let request_path = format!(
        "/v1/sites/{site_id}/releases/{release_id}/assets/{}",
        encode_path(path)
    );
    let response = client
        .request(Method::GET, &request_path, Some(token), &[], Vec::new())
        .await?;
    if response.status == 403 || response.status == 404 {
        return Err(AppError::SiteCacheRevoked);
    }
    if response.status == 401 {
        return Err(AppError::AuthRequired);
    }
    if response.status != 200 {
        return Err(AppError::Api(format!("站点资源失败：{}", response.status)));
    }
    Ok(response.body)
}

/// 缓存当前 release（§7.6、P3）。资源按 SHA-256 校验后写入 Blob 仓，
/// 本地协议只从数据库查路径与 hash，不接受任意文件系统路径（§10.1）。
#[expect(
    clippy::too_many_arguments,
    reason = "preserve the public site cache API"
)]
pub async fn cache_release(
    client: &ApiClient,
    token: &str,
    connection: &Connection,
    store: &BlobStore,
    site_id: &str,
    site_title: &str,
    role: i64,
    release_id: &str,
) -> Result<usize> {
    cache_release_with_policy(
        client,
        token,
        connection,
        store,
        site_id,
        site_title,
        role,
        release_id,
        true,
        i64::MAX,
    )
    .await
}

#[expect(
    clippy::too_many_arguments,
    reason = "preserve the public policy-aware site cache API"
)]
pub async fn cache_release_with_policy(
    client: &ApiClient,
    token: &str,
    connection: &Connection,
    store: &BlobStore,
    site_id: &str,
    site_title: &str,
    role: i64,
    release_id: &str,
    allow_site_offline: bool,
    cache_limit_bytes: i64,
) -> Result<usize> {
    if !allow_site_offline {
        return Err(AppError::Validation("当前策略禁止离线缓存站点。".into()));
    }
    let manifest = match fetch_site_manifest(client, token, site_id, release_id).await {
        Err(AppError::SiteCacheRevoked) => {
            purge_site(connection, store, site_id)?;
            return Err(AppError::SiteCacheRevoked);
        }
        outcome => outcome?,
    };
    let mut cached = 0usize;
    let mut used = store.total_disk_bytes()?;
    for asset in &manifest.assets {
        if cache_limit_bytes >= 0 {
            let limit = cache_limit_bytes as u64;
            let expected = u64::try_from(asset.length.max(0)).unwrap_or(u64::MAX);
            if limit == 0 || used.saturating_add(expected) > limit {
                return Err(AppError::Storage("站点离线缓存超出本地配额上限。".into()));
            }
        }
        let bytes = match fetch_site_asset(client, token, site_id, release_id, &asset.path).await {
            Err(AppError::SiteCacheRevoked) => {
                purge_site(connection, store, site_id)?;
                return Err(AppError::SiteCacheRevoked);
            }
            outcome => outcome?,
        };
        if to_hex(&Sha256::digest(&bytes)) != asset.sha256.to_ascii_lowercase() {
            return Err(AppError::Storage(format!(
                "站点资源校验失败：{}",
                asset.path
            )));
        }
        let is_text = !asset.content_type.starts_with("image/");
        let meta = store.put(&bytes, is_text)?;
        used = store
            .total_disk_bytes()
            .unwrap_or(used.saturating_add(bytes.len() as u64));
        connection.execute(
            "INSERT OR REPLACE INTO site_assets
                 (site_id, release_id, path, normalized_path, sha256, content_type, length)
             VALUES (?1,?2,?3,?4,?5,?6,?7)",
            params![
                site_id,
                release_id,
                asset.path,
                normalized(&asset.path),
                meta.sha256,
                asset.content_type,
                meta.size
            ],
        )?;
        connection.execute(
            "INSERT OR IGNORE INTO blobs (sha256, size, compression, encryption, created_at)
             VALUES (?1,?2,?3,?4,?5)",
            params![
                meta.sha256,
                meta.size,
                meta.compression,
                meta.encryption,
                crate::sync::now_seconds_public()
            ],
        )?;
        cached += 1;
    }
    let resolved_role = manifest.role.unwrap_or(role);
    connection.execute(
        "INSERT INTO sites (id, title, role, current_release_id, last_synced_at,
             last_verified_at, local_state)
         VALUES (?1,?2,?3,?4,?5,?5,'synced')
         ON CONFLICT(id) DO UPDATE SET title=excluded.title, role=excluded.role,
             current_release_id=excluded.current_release_id,
             last_synced_at=excluded.last_synced_at, last_verified_at=excluded.last_verified_at",
        params![
            site_id,
            site_title,
            resolved_role,
            release_id,
            crate::sync::now_seconds_public()
        ],
    )?;
    Ok(cached)
}

fn purge_site(connection: &Connection, store: &BlobStore, id: &str) -> Result<()> {
    let transaction = connection.unchecked_transaction()?;
    let hashes = transaction
        .prepare("SELECT sha256 FROM site_assets WHERE site_id=?1")?
        .query_map([id], |row| row.get(0))?
        .collect::<std::result::Result<_, _>>()?;
    transaction.execute("DELETE FROM site_assets WHERE site_id=?1", [id])?;
    transaction.execute("DELETE FROM sites WHERE id=?1", [id])?;
    transaction.commit()?;
    crate::security::remove_revoked_blobs(connection, store, &hashes)?;
    Ok(())
}

pub async fn verify_cached_sites(
    connection: &mut Connection,
    store: &BlobStore,
    client: &ApiClient,
    token: &str,
) -> Result<()> {
    let cached: Vec<(String, String, i64)> = connection
        .prepare(
            "SELECT id,current_release_id,role FROM sites WHERE current_release_id IS NOT NULL",
        )?
        .query_map([], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)))?
        .collect::<std::result::Result<_, _>>()?;
    for (site, release, cached_role) in cached {
        let fetched = fetch_site_manifest(client, token, &site, &release).await;
        apply_verified_site(connection, store, &site, cached_role, fetched)?;
    }
    Ok(())
}

/// 锁分离版本：仅在读写 SQLite 元数据瞬间持 `state.session` 锁，网络 I/O 期间释放锁。
pub async fn verify_cached_sites_with_state(
    state: &crate::state::DesktopState,
    epoch: u64,
    client: &ApiClient,
    token: &str,
) -> Result<()> {
    let cached: Vec<(String, String, i64)> = {
        state.require_access_epoch(epoch)?;
        let mut guard = state.session_lock().await;
        state.require_access_epoch(epoch)?;
        let session = crate::state::require_session(&mut guard)?;
        let mut stmt = session.connection.prepare(
            "SELECT id,current_release_id,role FROM sites WHERE current_release_id IS NOT NULL",
        )?;
        let rows = stmt
            .query_map([], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)))?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        rows
    };
    for (site, release, cached_role) in cached {
        let fetched = fetch_site_manifest(client, token, &site, &release).await;
        state.require_access_epoch(epoch)?;
        let mut guard = state.session_lock().await;
        state.require_access_epoch(epoch)?;
        let session = crate::state::require_session(&mut guard)?;
        apply_verified_site(
            &session.connection,
            &session.store,
            &site,
            cached_role,
            fetched,
        )?;
    }
    Ok(())
}

fn apply_verified_site(
    connection: &Connection,
    store: &BlobStore,
    site: &str,
    cached_role: i64,
    fetched: Result<SiteManifest>,
) -> Result<()> {
    match fetched {
        Err(AppError::SiteCacheRevoked) => purge_site(connection, store, site)?,
        Err(AppError::AuthRequired) => return Err(AppError::AuthRequired),
        Err(AppError::DesktopAccessUnavailable) => return Err(AppError::DesktopAccessUnavailable),
        Ok(manifest) => {
            if let Some(authoritative_role) = manifest.role {
                if authoritative_role <= 0 {
                    purge_site(connection, store, site)?;
                } else {
                    connection.execute(
                        "UPDATE sites SET role=?2, last_verified_at=?3 WHERE id=?1",
                        params![site, authoritative_role, crate::sync::now_seconds_public()],
                    )?;
                }
            } else if cached_role > 0 {
                // Preserve legacy manifests that omit role only when local role was already non-ambiguous.
                connection.execute(
                    "UPDATE sites SET last_verified_at=?2 WHERE id=?1",
                    params![site, crate::sync::now_seconds_public()],
                )?;
            }
        }
        Err(_) => {}
    }
    Ok(())
}

pub fn local_asset_with_policy(
    connection: &Connection,
    site_id: &str,
    path: &str,
    allow_site_offline: bool,
    lease_days: u64,
) -> Result<Option<(String, String)>> {
    if !allow_site_offline || lease_days == 0 {
        return Ok(None);
    }
    let verified: Option<(String, Option<String>)> = connection
        .query_row(
            "SELECT local_state, last_verified_at FROM sites WHERE id=?1",
            params![site_id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()?;
    let Some((state, Some(raw_verified))) = verified else {
        return Ok(None);
    };
    if state == "revoked" {
        return Ok(None);
    }
    let Ok(verified_secs) = raw_verified.parse::<u64>() else {
        return Ok(None);
    };
    let now_secs = crate::sync::now_seconds_public()
        .parse::<u64>()
        .unwrap_or(0);
    if verified_secs > now_secs.saturating_add(300)
        || now_secs.saturating_sub(verified_secs) > lease_days.saturating_mul(86_400)
    {
        return Ok(None);
    }
    local_asset(connection, site_id, path)
}

pub fn local_asset(
    connection: &Connection,
    site_id: &str,
    path: &str,
) -> Result<Option<(String, String)>> {
    connection
        .query_row(
            "SELECT a.sha256, a.content_type FROM site_assets a
                 JOIN sites s ON s.id = a.site_id AND s.current_release_id = a.release_id
             WHERE a.site_id=?1 AND a.normalized_path=?2",
            params![site_id, normalized(path)],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()
        .map_err(Into::into)
}

/// 权限撤销时清空站点缓存（§7.6、§13.2 场景 6）。
pub fn purge_sites(connection: &Connection) -> Result<()> {
    connection.execute("DELETE FROM site_assets", [])?;
    connection.execute("DELETE FROM sites", [])?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{db, test_support::MockServer};

    #[tokio::test]
    async fn site_release_is_cached_and_verified() {
        let html = "<html><body>离线站点</body></html>";
        let hash = to_hex(&Sha256::digest(html.as_bytes()));
        let expected = hash.clone();
        let server = MockServer::spawn(move |request| {
            if request.contains("/manifest") {
                return (
                    200,
                    format!(
                        r#"{{"siteId":"site-1","releaseId":"rel-1","assets":[{{"path":"index.html","contentType":"text/html","sha256":"{expected}","length":{}}}]}}"#,
                        html.len()
                    ),
                    vec![],
                );
            }
            if request.contains("/assets/") {
                return (200, html.to_string(), vec![]);
            }
            (404, "{}".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        assert_eq!(
            cache_release(
                &client,
                "token",
                &connection,
                &store,
                "site-1",
                "演练站点",
                3,
                "rel-1"
            )
            .await
            .unwrap(),
            1
        );
        let (cached_hash, content_type) = local_asset(&connection, "site-1", "INDEX.HTML")
            .unwrap()
            .unwrap();
        assert_eq!(cached_hash, hash);
        assert!(content_type.starts_with("text/html"));
        assert_eq!(store.get(&hash).unwrap(), html.as_bytes());
        purge_sites(&connection).unwrap();
        assert!(local_asset(&connection, "site-1", "index.html")
            .unwrap()
            .is_none());
    }

    #[tokio::test]
    async fn corrupted_site_asset_is_rejected() {
        let server = MockServer::spawn(|request| {
            if request.contains("/manifest") {
                return (
                    200,
                    r#"{"siteId":"site-1","releaseId":"rel-1","assets":[{"path":"index.html","contentType":"text/html","sha256":"0000000000000000000000000000000000000000000000000000000000000000","length":5}]}"#.into(),
                    vec![],
                );
            }
            (200, "wrong".into(), vec![])
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        assert!(cache_release(
            &client,
            "token",
            &connection,
            &store,
            "site-1",
            "x",
            3,
            "rel-1"
        )
        .await
        .is_err());
    }

    #[tokio::test]
    async fn site_policy_blocks_offline_cache_when_disabled() {
        let server = MockServer::spawn(|_| (500, "{}".into(), vec![]));
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        assert!(matches!(
            cache_release_with_policy(
                &client,
                "token",
                &connection,
                &store,
                "site-1",
                "x",
                3,
                "rel-1",
                false,
                1024 * 1024
            )
            .await,
            Err(AppError::Validation(_))
        ));
        connection
            .execute(
                "INSERT INTO sites (id, title, role, current_release_id, last_verified_at, local_state)
                 VALUES ('s1','站点',3,'r1',?1,'synced')",
                params![crate::sync::now_seconds_public()],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO site_assets (site_id, release_id, path, normalized_path, sha256, content_type, length)
                 VALUES ('s1','r1','index.html','INDEX.HTML','abc','text/html',10)",
                [],
            )
            .unwrap();
        assert!(
            local_asset_with_policy(&connection, "s1", "index.html", false, 7)
                .unwrap()
                .is_none()
        );
        assert!(
            local_asset_with_policy(&connection, "s1", "index.html", true, 0)
                .unwrap()
                .is_none()
        );
        assert!(
            local_asset_with_policy(&connection, "s1", "index.html", true, 7)
                .unwrap()
                .is_some()
        );
    }

    #[tokio::test]
    async fn verify_cached_sites_requires_authoritative_role_to_restore_cleared_v3_lease() {
        let dir = tempfile::tempdir().unwrap();
        let mut db = db::open(&dir.path().join("profile.sqlite")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let asset = store.put(b"cached page", true).unwrap();
        db.execute(
            "INSERT INTO sites(id,title,role,current_release_id,last_verified_at) VALUES ('s-cleared','Site',0,'rel-1',NULL)",
            [],
        )
        .unwrap();
        db.execute(
            "INSERT INTO site_assets(site_id,release_id,path,normalized_path,sha256,content_type,length)
             VALUES ('s-cleared','rel-1','index.html','INDEX.HTML',?1,'text/html',11)",
            [&asset.sha256],
        )
        .unwrap();

        // Manifest without role keeps lease expired for role=0 (migrated legacy Owner row)
        let missing_role_server = MockServer::spawn(|_| {
            (
                200,
                r#"{"siteId":"s-cleared","releaseId":"rel-1","assets":[]}"#.into(),
                vec![],
            )
        });
        let missing_role_client = ApiClient::new(
            url::Url::parse(&missing_role_server.origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        verify_cached_sites(&mut db, &store, &missing_role_client, "token")
            .await
            .unwrap();
        assert!(
            local_asset_with_policy(&db, "s-cleared", "index.html", true, 7)
                .unwrap()
                .is_none()
        );

        // Manifest with authoritative role=4 updates role to 4 and restores offline lease
        let auth_role_server = MockServer::spawn(|_| {
            (
                200,
                r#"{"siteId":"s-cleared","releaseId":"rel-1","role":4,"assets":[]}"#.into(),
                vec![],
            )
        });
        let auth_role_client = ApiClient::new(
            url::Url::parse(&auth_role_server.origin).unwrap(),
            reqwest::Client::builder().no_proxy().build().unwrap(),
        );
        verify_cached_sites(&mut db, &store, &auth_role_client, "token")
            .await
            .unwrap();
        let refreshed_role: i64 = db
            .query_row("SELECT role FROM sites WHERE id='s-cleared'", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(refreshed_role, 4);
        assert!(
            local_asset_with_policy(&db, "s-cleared", "index.html", true, 7)
                .unwrap()
                .is_some()
        );
    }
}
#[tokio::test]
async fn online_denial_removes_a_still_leased_site_cache() {
    let server = crate::test_support::MockServer::spawn(|_| (404, "{}".into(), vec![]));
    let client = ApiClient::new(
        url::Url::parse(&server.origin).unwrap(),
        reqwest::Client::new(),
    );
    let root = tempfile::tempdir().unwrap();
    let mut db = crate::db::open(&root.path().join("profile.sqlite")).unwrap();
    let store = BlobStore::new(root.path().join("blobs"), None).unwrap();
    let asset = store.put(b"cached page", true).unwrap();
    db.execute(
            "INSERT INTO sites(id,title,role,current_release_id,last_verified_at) VALUES ('s','Site',1,'release',?1)",
            [crate::sync::now_seconds_public()],
        ).unwrap();
    db.execute(
            "INSERT INTO site_assets(site_id,release_id,path,normalized_path,sha256,content_type,length)
             VALUES ('s','release','index.html','INDEX.HTML',?1,'text/html',11)",
            [&asset.sha256],
        ).unwrap();
    assert!(local_asset_with_policy(&db, "s", "index.html", true, 7)
        .unwrap()
        .is_some());
    verify_cached_sites(&mut db, &store, &client, "token")
        .await
        .unwrap();
    assert!(local_asset_with_policy(&db, "s", "index.html", true, 7)
        .unwrap()
        .is_none());
    assert!(!store.exists(&asset.sha256));
}
