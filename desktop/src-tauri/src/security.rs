use crate::{
    api::ApiClient,
    auth::CredentialStore,
    blob_store::BlobStore,
    config::{atomic_write, to_hex},
    error::{AppError, Result},
};
use chacha20poly1305::{
    aead::{Aead, KeyInit, Payload},
    XChaCha20Poly1305, XNonce,
};
use reqwest::Method;
use rusqlite::{params, Connection};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    collections::{HashMap, HashSet},
    fs,
    path::Path,
};

const DATA_KEY_ACCOUNT_SUFFIX: &str = "data-key";

pub fn data_key_account(account: &str) -> String {
    format!("{account}|{DATA_KEY_ACCOUNT_SUFFIX}")
}

/// 每个「服务器 + 用户」一个 32 字节数据密钥，只存系统凭据库（§6.3）。
/// 密钥丢失等同于缓存丢失：已同步内容可重新下载，未同步草稿不可恢复。
pub fn load_or_create_data_key(
    credentials: &dyn CredentialStore,
    account: &str,
    directory: &Path,
) -> Result<[u8; 32]> {
    let key_account = data_key_account(account);
    if let Some(raw) = credentials.get(&key_account)? {
        return decode_key(&raw).ok_or_else(|| AppError::Storage("本地数据密钥格式有误。".into()));
    }
    let database = directory.join("knowledge.db");
    let encrypted_database = database.try_exists()?
        && fs::metadata(&database)?.len() > 0
        && !crate::db::is_plaintext_sqlite(&database)?;
    if encrypted_database
        || directory.join(POLICY_SNAPSHOT_FILE).try_exists()?
        || crate::blob_store::contains_encrypted_blobs(&directory.join("blobs"))?
    {
        return Err(AppError::Storage(
            "现有加密数据的密钥不可用，请恢复原密钥后重试。".into(),
        ));
    }
    let mut key = [0u8; 32];
    getrandom::fill(&mut key)
        .map_err(|error| AppError::Storage(format!("随机数不可用：{error}")))?;
    credentials.set(&key_account, &to_hex(&key))?;
    Ok(key)
}

fn decode_key(value: &str) -> Option<[u8; 32]> {
    if value.len() != 64 || !value.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return None;
    }
    let mut key = [0u8; 32];
    for (index, pair) in value.as_bytes().chunks(2).enumerate() {
        let high = (pair[0] as char).to_digit(16)?;
        let low = (pair[1] as char).to_digit(16)?;
        key[index] = ((high << 4) | low) as u8;
    }
    Some(key)
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct DesktopPolicy {
    pub offline_lease_days: u64,
    pub cache_limit_bytes: i64,
    pub allow_site_offline: bool,
    pub manifest_max_nodes: i64,
    pub manifest_max_bytes: i64,
    pub sync_segment_bytes: usize,
    pub default_offline_personal_workspace: bool,
    pub owner_id: String,
    pub default_workspace_id: String,
    pub instance_id: String,
    pub server_unix: u64,
    pub offline_lease_expires_unix: u64,
}

impl Default for DesktopPolicy {
    fn default() -> Self {
        Self {
            offline_lease_days: 7,
            cache_limit_bytes: 2 * 1024 * 1024 * 1024,
            allow_site_offline: false,
            manifest_max_nodes: 20_000,
            manifest_max_bytes: 8 * 1024 * 1024,
            sync_segment_bytes: crate::sync::MAX_SEGMENT_BYTES,
            default_offline_personal_workspace: true,
            owner_id: String::new(),
            default_workspace_id: String::new(),
            instance_id: String::new(),
            server_unix: 0,
            offline_lease_expires_unix: 0,
        }
    }
}

impl DesktopPolicy {
    /// Fail-Closed 启动与历史升级态策略（D-05）：在尚未验证「服务器 Origin + 用户」
    /// 的在线策略前，禁止一切离线读取/搜索/资源访问，仅允许导出未写回草稿。
    pub fn fail_closed() -> Self {
        Self {
            offline_lease_days: 0,
            cache_limit_bytes: 0,
            allow_site_offline: false,
            manifest_max_nodes: 20_000,
            manifest_max_bytes: 8 * 1024 * 1024,
            sync_segment_bytes: crate::sync::MAX_SEGMENT_BYTES,
            default_offline_personal_workspace: false,
            ..Self::default()
        }
    }

    pub fn lease_active(&self, now: u64) -> bool {
        self.offline_lease_days > 0
            && now.saturating_add(300) >= self.server_unix
            && now <= self.offline_lease_expires_unix
    }

    pub fn matches_identity(&self, instance_id: &str, owner_id: &str) -> bool {
        self.instance_id == instance_id && self.owner_id == owner_id
    }
}

pub fn hmac_sha256(key: &[u8], data: &[u8]) -> [u8; 32] {
    const BLOCK: usize = 64;
    let mut key_block = [0u8; BLOCK];
    if key.len() > BLOCK {
        let digest = Sha256::digest(key);
        key_block[..32].copy_from_slice(&digest);
    } else {
        key_block[..key.len()].copy_from_slice(key);
    }
    let mut inner = [0x36u8; BLOCK];
    let mut outer = [0x5cu8; BLOCK];
    for index in 0..BLOCK {
        inner[index] ^= key_block[index];
        outer[index] ^= key_block[index];
    }
    let mut inner_hasher = Sha256::new();
    inner_hasher.update(inner);
    inner_hasher.update(data);
    let inner_digest = inner_hasher.finalize();

    let mut outer_hasher = Sha256::new();
    outer_hasher.update(outer);
    outer_hasher.update(inner_digest);
    outer_hasher.finalize().into()
}

pub fn hkdf_sha256(salt: &[u8], ikm: &[u8], info: &[u8]) -> [u8; 32] {
    let zero_salt = [0u8; 32];
    let actual_salt = if salt.is_empty() {
        &zero_salt[..]
    } else {
        salt
    };
    let prk = hmac_sha256(actual_salt, ikm);
    let mut input = Vec::with_capacity(info.len() + 1);
    input.extend_from_slice(info);
    input.push(1);
    hmac_sha256(&prk, &input)
}

/// D-03：从 Keyring 的 `data_key` 派生 256 位 SQLCipher 数据库密钥。
pub fn derive_sqlite_key(data_key: &[u8; 32]) -> [u8; 32] {
    hkdf_sha256(&[], data_key, b"sqlite-db-v1")
}

fn derive_policy_key(data_key: &[u8; 32]) -> [u8; 32] {
    hkdf_sha256(&[], data_key, b"policy-snapshot-v1")
}

pub const POLICY_SNAPSHOT_FILE: &str = "policy.bin";

#[derive(Debug, Serialize, Deserialize)]
struct PersistedPolicyEnvelope {
    origin: String,
    user_id: String,
    saved_at: String,
    policy: DesktopPolicy,
}

/// 按「服务器 Origin + 用户」持久化离线策略快照（AEAD 防篡改防跨账号复制）。
pub fn save_policy_snapshot(
    directory: &Path,
    data_key: &[u8; 32],
    origin: &str,
    user_id: &str,
    policy: &DesktopPolicy,
) -> Result<()> {
    fs::create_dir_all(directory)?;
    let envelope = PersistedPolicyEnvelope {
        origin: origin.to_string(),
        user_id: user_id.to_string(),
        saved_at: crate::sync::now_seconds_public(),
        policy: policy.clone(),
    };
    let json = serde_json::to_vec(&envelope)?;
    let policy_key = derive_policy_key(data_key);
    let mut nonce = [0u8; 24];
    getrandom::fill(&mut nonce)
        .map_err(|error| AppError::Storage(format!("随机数不可用：{error}")))?;
    let aad = format!("{origin}\0{user_id}");
    let cipher = XChaCha20Poly1305::new_from_slice(&policy_key)
        .map_err(|error| AppError::Storage(format!("密钥无效：{error}")))?;
    let encrypted = cipher
        .encrypt(
            XNonce::from_slice(&nonce),
            Payload {
                msg: &json,
                aad: aad.as_bytes(),
            },
        )
        .map_err(|_| AppError::Storage("离线策略加密保存失败。".into()))?;
    let mut raw = Vec::with_capacity(nonce.len() + encrypted.len());
    raw.extend_from_slice(&nonce);
    raw.extend_from_slice(&encrypted);
    atomic_write(&directory.join(POLICY_SNAPSHOT_FILE), &raw)
}

/// 加载并校验绑定到 `(origin, user_id)` 的策略快照；缺失或校验失败返回 `None`（由调用方保持 Fail-Closed）。
pub fn load_policy_snapshot(
    directory: &Path,
    data_key: &[u8; 32],
    origin: &str,
    user_id: &str,
) -> Result<Option<DesktopPolicy>> {
    let path = directory.join(POLICY_SNAPSHOT_FILE);
    if !path.exists() {
        return Ok(None);
    }
    let raw = fs::read(&path)?;
    if raw.len() <= 24 {
        return Ok(None);
    }
    let (nonce, ciphertext) = raw.split_at(24);
    let policy_key = derive_policy_key(data_key);
    let aad = format!("{origin}\0{user_id}");
    let cipher = XChaCha20Poly1305::new_from_slice(&policy_key)
        .map_err(|error| AppError::Storage(format!("密钥无效：{error}")))?;
    let Ok(plaintext) = cipher.decrypt(
        XNonce::from_slice(nonce),
        Payload {
            msg: ciphertext,
            aad: aad.as_bytes(),
        },
    ) else {
        return Ok(None);
    };
    let Ok(envelope) = serde_json::from_slice::<PersistedPolicyEnvelope>(&plaintext) else {
        return Ok(None);
    };
    if envelope.origin != origin || envelope.user_id != user_id {
        return Ok(None);
    }
    Ok(Some(envelope.policy))
}

/// 策略由服务端下发，客户端不得自行放宽（§8.1）。
pub async fn fetch_policy(client: &ApiClient, token: &str) -> Result<DesktopPolicy> {
    let response = client
        .request(
            Method::GET,
            "/v1/sync/desktop-policy",
            Some(token),
            &[],
            Vec::new(),
        )
        .await?;
    if matches!(response.status, 401 | 403) {
        return Err(AppError::AuthRequired);
    }
    if response.status != 200 {
        return Err(AppError::Api(format!("策略读取失败：{}", response.status)));
    }
    serde_json::from_slice(&response.body)
        .map_err(|error| AppError::Api(format!("策略解析失败：{error}")))
}

/// GC 的存活集合从数据推导，不维护引用计数（§6.3）。必须保留未同步草稿、
/// 未解决冲突的双方版本、以及站点 release 资源。
pub fn live_blob_hashes(connection: &Connection) -> Result<HashSet<String>> {
    let queries = [
        "SELECT sha256 FROM revisions",
        "SELECT payload_sha256 FROM outbox WHERE payload_sha256 IS NOT NULL AND state <> 'done'",
        "SELECT local_sha256 FROM conflicts WHERE local_sha256 IS NOT NULL AND resolved_at IS NULL",
        "SELECT server_sha256 FROM conflicts WHERE server_sha256 IS NOT NULL AND resolved_at IS NULL",
        "SELECT content_sha256 FROM drafts",
        "SELECT sha256 FROM site_assets",
    ];
    let mut live = HashSet::new();
    for query in queries {
        let values: Vec<String> = connection
            .prepare(query)?
            .query_map([], |row| row.get(0))?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        live.extend(values.into_iter().map(|value| value.to_ascii_lowercase()));
    }
    Ok(live)
}

/// 严禁在 GC 或配额淘汰中被删掉的本地用户数据（未同步 outbox、未解决冲突、本地草稿）。
pub fn protected_blob_hashes(connection: &Connection) -> Result<HashSet<String>> {
    let queries = [
        "SELECT payload_sha256 FROM outbox WHERE payload_sha256 IS NOT NULL AND state <> 'done'",
        "SELECT local_sha256 FROM conflicts WHERE local_sha256 IS NOT NULL AND resolved_at IS NULL",
        "SELECT content_sha256 FROM drafts",
    ];
    let mut protected = HashSet::new();
    for query in queries {
        let values: Vec<String> = connection
            .prepare(query)?
            .query_map([], |row| row.get(0))?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        protected.extend(values.into_iter().map(|value| value.to_ascii_lowercase()));
    }
    Ok(protected)
}

/// 按策略 `cache_limit_bytes` 执行 LRU 配额淘汰，只淘汰已同步缓存 Blob，
/// 严格豁免所有未写回 outbox、未解决冲突与本地草稿。
pub fn evict_to_quota(
    connection: &Connection,
    store: &BlobStore,
    limit_bytes: i64,
) -> Result<usize> {
    if limit_bytes < 0 {
        return Ok(0);
    }
    let limit = limit_bytes as u64;
    let disk_entries = store.disk_bytes_by_hash()?;
    let mut total: u64 = disk_entries.iter().map(|(_, len)| *len).sum();
    if total <= limit {
        return Ok(0);
    }
    let protected = protected_blob_hashes(connection)?;
    let access_rows: Vec<(String, u64)> = connection
        .prepare(
            "SELECT sha256, CAST(COALESCE(last_access_at, created_at, '0') AS INTEGER) FROM blobs",
        )?
        .query_map([], |row| {
            Ok((
                row.get::<_, String>(0)?,
                row.get::<_, i64>(1)?.max(0) as u64,
            ))
        })?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    let mut access_map: HashMap<String, u64> = HashMap::new();
    for (hash, ts) in access_rows {
        access_map.insert(hash.to_ascii_lowercase(), ts);
    }

    let mut candidates: Vec<(u64, String, u64)> = disk_entries
        .into_iter()
        .filter(|(hash, _)| !protected.contains(&hash.to_ascii_lowercase()))
        .map(|(hash, len)| {
            let key = hash.to_ascii_lowercase();
            let ts = *access_map.get(&key).unwrap_or(&0);
            (ts, key, len)
        })
        .collect();
    candidates.sort_by(|a, b| a.0.cmp(&b.0).then_with(|| a.1.cmp(&b.1)));

    let mut evicted = 0usize;
    for (_, hash, len) in candidates {
        if total <= limit {
            break;
        }
        if store.remove(&hash)? {
            total = total.saturating_sub(len);
            evicted += 1;
        }
        connection.execute("DELETE FROM blobs WHERE sha256=?1", params![hash])?;
        connection.execute("DELETE FROM site_assets WHERE sha256=?1", params![hash])?;
        connection.execute(
            "UPDATE nodes SET local_state='online_only'
             WHERE current_revision_id IN (SELECT id FROM revisions WHERE sha256=?1)
               AND local_state='synced'
               AND id NOT IN (SELECT node_id FROM outbox WHERE state <> 'done' AND node_id IS NOT NULL)",
            params![hash],
        )?;
    }
    Ok(evicted)
}

pub fn collect_garbage(connection: &Connection, store: &BlobStore) -> Result<usize> {
    let live = live_blob_hashes(connection)?;
    let removed = store.gc(&live)?;
    let rows: Vec<(String, String)> = connection
        .prepare("SELECT sha256, created_at FROM blobs")?
        .query_map([], |row| Ok((row.get(0)?, row.get(1)?)))?
        .collect::<std::result::Result<Vec<_>, _>>()?;
    let now = crate::sync::now_seconds_public()
        .parse::<u64>()
        .unwrap_or(0);
    for (hash, created) in rows {
        if live.contains(&hash.to_ascii_lowercase()) {
            continue;
        }
        let age = now.saturating_sub(created.parse::<u64>().unwrap_or(now));
        if age < 600 {
            continue;
        }
        connection.execute("DELETE FROM blobs WHERE sha256=?1", params![hash])?;
    }
    Ok(removed)
}

pub fn remove_revoked_blobs(
    connection: &Connection,
    store: &BlobStore,
    hashes: &HashSet<String>,
) -> Result<()> {
    if hashes.is_empty() {
        return Ok(());
    }
    let live = live_blob_hashes(connection)?;
    for hash in hashes.iter().filter(|hash| !live.contains(*hash)) {
        store.remove(hash)?;
        connection.execute("DELETE FROM blobs WHERE sha256=?1", [hash])?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{auth::MemoryCredentials, db, test_support::MockServer};
    use std::time::{Duration, SystemTime};

    #[test]
    fn data_key_is_stable_per_account_and_isolated() {
        let credentials = MemoryCredentials::default();
        let dir = tempfile::tempdir().unwrap();
        let first = load_or_create_data_key(&credentials, "server|user-a", dir.path()).unwrap();
        let again = load_or_create_data_key(&credentials, "server|user-a", dir.path()).unwrap();
        let other = load_or_create_data_key(&credentials, "server|user-b", dir.path()).unwrap();
        assert_eq!(first, again);
        assert_ne!(first, other);
        assert_eq!(first.len(), 32);
    }

    #[test]
    fn missing_key_keeps_existing_encrypted_cache_recoverable() {
        let dir = tempfile::tempdir().unwrap();
        let credentials = MemoryCredentials::default();
        let account = "server|user-a";
        let key_account = format!("{account}|{DATA_KEY_ACCOUNT_SUFFIX}");
        let key = load_or_create_data_key(&credentials, account, dir.path()).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), Some(key)).unwrap();
        let blob = store.put(b"local edit", true).unwrap();
        let database = dir.path().join("knowledge.db");
        let sqlite_key = derive_sqlite_key(&key);
        drop(db::open_encrypted(&database, &sqlite_key).unwrap());
        let original = fs::read(&database).unwrap();
        credentials.delete(&key_account).unwrap();

        assert!(load_or_create_data_key(&credentials, account, dir.path()).is_err());
        assert!(credentials.get(&key_account).unwrap().is_none());
        assert_eq!(fs::read(&database).unwrap(), original);
        fs::remove_file(&database).unwrap();
        assert!(load_or_create_data_key(&credentials, account, dir.path()).is_err());

        fs::write(&database, original).unwrap();
        credentials.set(&key_account, &to_hex(&key)).unwrap();
        let restored = load_or_create_data_key(&credentials, account, dir.path()).unwrap();
        drop(db::open_encrypted(&database, &derive_sqlite_key(&restored)).unwrap());
        assert_eq!(store.get(&blob.sha256).unwrap(), b"local edit");
    }

    #[test]
    fn live_hashes_include_drafts_outbox_and_conflicts() {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        connection.execute(
            "INSERT INTO revisions (id,node_id,workspace_id,sha256,length,content_type,created_at,source)
             VALUES ('r1','n1','ws-1','aaa',1,'text/markdown','1','local')", [],
        ).unwrap();
        connection.execute(
            "INSERT INTO outbox (op_id,seq,workspace_id,op_type,payload_sha256,state,created_at,updated_at)
             VALUES ('o1',1,'ws-1','update_file','bbb','pending','1','1')", [],
        ).unwrap();
        connection
            .execute(
                "INSERT INTO drafts (node_id,content_sha256,updated_at) VALUES ('n1','ccc','1')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO conflicts (id,workspace_id,node_id,kind,local_sha256,created_at)
             VALUES ('c1','ws-1','n1','content','ddd','1')",
                [],
            )
            .unwrap();
        let live = live_blob_hashes(&connection).unwrap();
        for hash in ["aaa", "bbb", "ccc", "ddd"] {
            assert!(live.contains(hash), "missing {hash}");
        }
    }

    #[test]
    fn gc_keeps_live_blobs_and_removes_orphans() {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        let keep = store.put(b"kept", true).unwrap().sha256;
        let orphan = store.put(b"orphan", true).unwrap().sha256;
        connection.execute(
            "INSERT INTO revisions (id,node_id,workspace_id,sha256,length,content_type,created_at,source)
             VALUES ('r1','n1','ws-1',?1,4,'text/markdown','1','local')",
            params![keep],
        ).unwrap();
        connection
            .execute(
                "INSERT INTO blobs (sha256,size,compression,encryption,created_at)
             VALUES (?1,6,'zstd','none','1')",
                params![orphan],
            )
            .unwrap();
        let old =
            filetime::FileTime::from_system_time(SystemTime::now() - Duration::from_secs(660));
        filetime::set_file_mtime(store.root().join(&orphan[..2]).join(&orphan), old).unwrap();
        assert_eq!(collect_garbage(&connection, &store).unwrap(), 1);
        assert!(store.exists(&keep));
        assert!(!store.exists(&orphan));
        let rows: i64 = connection
            .query_row("SELECT COUNT(*) FROM blobs", [], |row| row.get(0))
            .unwrap();
        assert_eq!(rows, 0);
    }

    #[tokio::test]
    async fn policy_comes_from_server() {
        let server = MockServer::spawn(|_| {
            (
                200,
                r#"{"offlineLeaseDays":3,"cacheLimitBytes":1024,"allowSiteOffline":true,
                     "requireEncryption":true,"manifestMaxNodes":50,"manifestMaxBytes":4096,
                     "defaultOfflinePersonalWorkspace":false}"#
                    .into(),
                vec![],
            )
        });
        let url = url::Url::parse(&server.origin).unwrap();
        let client = ApiClient::new(url, reqwest::Client::builder().no_proxy().build().unwrap());
        let policy = fetch_policy(&client, "token").await.unwrap();
        assert_eq!(policy.offline_lease_days, 3);
        assert!(policy.allow_site_offline);
    }

    #[test]
    fn hkdf_sha256_matches_rfc5869_vectors() {
        // RFC 5869 Appendix A.1 (Test Case 1, first 32 bytes of OKM)
        let ikm = [0x0bu8; 22];
        let salt: [u8; 13] = [
            0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x0c,
        ];
        let info: [u8; 10] = [0xf0, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9];
        let okm = hkdf_sha256(&salt, &ikm, &info);
        assert_eq!(
            to_hex(&okm),
            "3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf"
        );

        // Domain-separated keys differ cleanly.
        let data_key = [0x5au8; 32];
        assert_ne!(derive_sqlite_key(&data_key), derive_policy_key(&data_key));
    }

    #[test]
    fn policy_snapshot_is_bound_to_origin_and_user() {
        let dir = tempfile::tempdir().unwrap();
        let data_key = [0x33u8; 32];
        let policy = DesktopPolicy {
            offline_lease_days: 1,
            cache_limit_bytes: 123_456,
            allow_site_offline: true,
            manifest_max_nodes: 500,
            manifest_max_bytes: 65_536,
            sync_segment_bytes: 1024,
            default_offline_personal_workspace: false,
            ..DesktopPolicy::default()
        };
        save_policy_snapshot(
            dir.path(),
            &data_key,
            "https://one.example",
            "user-a",
            &policy,
        )
        .unwrap();

        assert_eq!(
            load_policy_snapshot(dir.path(), &data_key, "https://one.example", "user-a").unwrap(),
            Some(policy.clone())
        );
        // Cross-origin, cross-user, or wrong key must fail verification (fail-closed -> None).
        assert_eq!(
            load_policy_snapshot(dir.path(), &data_key, "https://two.example", "user-a").unwrap(),
            None
        );
        assert_eq!(
            load_policy_snapshot(dir.path(), &data_key, "https://one.example", "user-b").unwrap(),
            None
        );
        assert_eq!(
            load_policy_snapshot(dir.path(), &[0x44u8; 32], "https://one.example", "user-a")
                .unwrap(),
            None
        );

        // Tamper 1 byte -> rejected.
        let policy_file = dir.path().join(POLICY_SNAPSHOT_FILE);
        let mut bytes = fs::read(&policy_file).unwrap();
        let last = bytes.len() - 1;
        bytes[last] ^= 0xff;
        fs::write(&policy_file, bytes).unwrap();
        assert_eq!(
            load_policy_snapshot(dir.path(), &data_key, "https://one.example", "user-a").unwrap(),
            None
        );
    }

    #[test]
    fn evict_to_quota_prunes_oldest_synced_blobs_and_preserves_unsynced_drafts() {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        let store = BlobStore::new(dir.path().join("blobs"), None).unwrap();

        let old_synced = store
            .put(b"oldest synced cached document content body AAAA", false)
            .unwrap()
            .sha256;
        let new_synced = store
            .put(b"newer synced cached document content body BBBB", false)
            .unwrap()
            .sha256;
        let outbox_draft = store
            .put(b"unsynced outbox draft content body MUST SURVIVE", false)
            .unwrap()
            .sha256;
        let local_draft = store
            .put(b"local draft table content body MUST SURVIVE", false)
            .unwrap()
            .sha256;

        connection.execute(
            "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind, current_revision_id, local_state)
             VALUES ('n-old','ws-1','root','old.md','OLD.MD',1,'rev-old','synced'),
                    ('n-new','ws-1','root','new.md','NEW.MD',1,'rev-new','synced')",
            [],
        ).unwrap();
        connection.execute(
            "INSERT INTO revisions (id, node_id, workspace_id, sha256, length, content_type, created_at)
             VALUES ('rev-old','n-old','ws-1',?1,44,'text/markdown','100'),
                    ('rev-new','n-new','ws-1',?2,44,'text/markdown','500')",
            params![old_synced, new_synced],
        ).unwrap();
        connection.execute(
            "INSERT INTO blobs (sha256, size, compression, encryption, created_at, last_access_at)
             VALUES (?1,44,'none','none','100','100'),
                    (?2,44,'none','none','500','500'),
                    (?3,46,'none','none','1','1'),
                    (?4,44,'none','none','2','2')",
            params![old_synced, new_synced, outbox_draft, local_draft],
        ).unwrap();
        connection.execute(
            "INSERT INTO outbox (op_id, seq, workspace_id, op_type, payload_sha256, state, created_at, updated_at)
             VALUES ('op-1',1,'ws-1','update_file',?1,'pending','1','1')",
            params![outbox_draft],
        ).unwrap();
        connection.execute(
            "INSERT INTO drafts (node_id, content_sha256, updated_at) VALUES ('n-draft',?1,'2')",
            params![local_draft],
        ).unwrap();

        let disk_all = store.total_disk_bytes().unwrap();
        let target_limit = (disk_all - 10) as i64;
        let evicted = evict_to_quota(&connection, &store, target_limit).unwrap();
        assert_eq!(evicted, 1, "应只淘汰最老的已同步缓存 Blob");
        assert!(!store.exists(&old_synced), "最老的已同步 Blob 应被淘汰");
        assert!(store.exists(&new_synced), "较新的已同步 Blob 应尽量保留");
        assert!(store.exists(&outbox_draft), "outbox 草稿绝对不得被配额淘汰");
        assert!(store.exists(&local_draft), "drafts 草稿绝对不得被配额淘汰");
        let old_state: String = connection
            .query_row("SELECT local_state FROM nodes WHERE id='n-old'", [], |r| {
                r.get(0)
            })
            .unwrap();
        assert_eq!(old_state, "online_only");

        // Even quota 0 must NEVER evict unsynced outbox / drafts.
        let _ = evict_to_quota(&connection, &store, 0).unwrap();
        assert!(store.exists(&outbox_draft));
        assert!(store.exists(&local_draft));
    }
}
