use crate::error::{AppError, Result};
use rusqlite::Connection;
use std::{
    fs,
    path::{Path, PathBuf},
    time::Duration,
};

/// §6.2 的 schema 版本。降级（旧客户端打开新库）必须拒绝而不是猜读（§6.1）。
pub const SCHEMA_VERSION: i64 = 3;

const SCHEMA_CORE: &str = r#"
CREATE TABLE workspaces (
  id TEXT PRIMARY KEY, name TEXT NOT NULL, description TEXT NOT NULL DEFAULT '',
  tags TEXT NOT NULL DEFAULT '[]', kind INTEGER NOT NULL, role INTEGER NOT NULL,
  is_public INTEGER NOT NULL DEFAULT 0, metadata_version INTEGER NOT NULL DEFAULT 0,
  sync_mode TEXT NOT NULL DEFAULT 'none', last_synced_at TEXT, last_verified_at TEXT,
  manifest_etag TEXT, local_state TEXT NOT NULL DEFAULT 'synced'
);
CREATE TABLE nodes (
  id TEXT PRIMARY KEY, server_id TEXT UNIQUE, workspace_id TEXT NOT NULL, parent_id TEXT,
  name TEXT NOT NULL, normalized_name TEXT NOT NULL, kind INTEGER NOT NULL,
  description TEXT NOT NULL DEFAULT '', tags TEXT NOT NULL DEFAULT '[]',
  tree_version INTEGER NOT NULL DEFAULT 0, sort_order INTEGER NOT NULL DEFAULT 0,
  server_revision_id TEXT, current_revision_id TEXT, deleted_at TEXT,
  local_state TEXT NOT NULL DEFAULT 'synced'
);
-- 不用唯一索引：服务端快照的同名交换无法在 SQLite 中延迟校验（§6.2）。
CREATE INDEX nodes_children ON nodes(workspace_id, parent_id, sort_order);
CREATE INDEX nodes_name ON nodes(workspace_id, parent_id, normalized_name) WHERE deleted_at IS NULL;
CREATE TABLE revisions (
  id TEXT PRIMARY KEY, node_id TEXT NOT NULL, workspace_id TEXT NOT NULL,
  sha256 TEXT NOT NULL, length INTEGER NOT NULL, content_type TEXT NOT NULL,
  created_at TEXT NOT NULL, source TEXT NOT NULL DEFAULT 'server'
);
CREATE TABLE generated_metadata (
  node_id TEXT NOT NULL, revision_id TEXT NOT NULL, policy_version TEXT NOT NULL,
  summary TEXT, tags TEXT NOT NULL DEFAULT '[]', model TEXT,
  PRIMARY KEY (node_id, revision_id)
);
CREATE TABLE blobs (
  sha256 TEXT PRIMARY KEY, size INTEGER NOT NULL, compression TEXT NOT NULL DEFAULT 'zstd',
  encryption TEXT NOT NULL DEFAULT 'none', created_at TEXT NOT NULL, last_access_at TEXT
);
CREATE TABLE outbox (
  op_id TEXT PRIMARY KEY, seq INTEGER NOT NULL, workspace_id TEXT NOT NULL,
  op_type TEXT NOT NULL, node_id TEXT, base_revision_id TEXT, base_tree_version INTEGER,
  payload_sha256 TEXT, payload_json TEXT, depends_on TEXT,
  state TEXT NOT NULL DEFAULT 'pending', attempts INTEGER NOT NULL DEFAULT 0,
  next_attempt_at TEXT, last_status INTEGER, last_error TEXT,
  created_at TEXT NOT NULL, updated_at TEXT NOT NULL
);
CREATE INDEX outbox_ready ON outbox(workspace_id, state, seq);
CREATE TABLE conflicts (
  id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL, node_id TEXT NOT NULL, op_id TEXT,
  kind TEXT NOT NULL, base_revision_id TEXT, local_sha256 TEXT,
  server_revision_id TEXT, server_sha256 TEXT, detail_json TEXT,
  created_at TEXT NOT NULL, resolved_at TEXT, resolution TEXT
);
CREATE TABLE drafts (
  node_id TEXT PRIMARY KEY, base_revision_id TEXT, content_sha256 TEXT NOT NULL,
  updated_at TEXT NOT NULL
);
CREATE TABLE sites (
  id TEXT PRIMARY KEY, title TEXT NOT NULL, description TEXT NOT NULL DEFAULT '',
  tags TEXT NOT NULL DEFAULT '[]', role INTEGER NOT NULL,
  current_release_id TEXT, last_synced_at TEXT, last_verified_at TEXT,
  local_state TEXT NOT NULL DEFAULT 'synced'
);
CREATE TABLE site_assets (
  site_id TEXT NOT NULL, release_id TEXT NOT NULL, path TEXT NOT NULL,
  normalized_path TEXT NOT NULL, sha256 TEXT NOT NULL, content_type TEXT NOT NULL,
  length INTEGER NOT NULL, PRIMARY KEY (site_id, release_id, normalized_path)
);
CREATE TABLE sync_log (
  id INTEGER PRIMARY KEY AUTOINCREMENT, workspace_id TEXT,
  started_at TEXT NOT NULL, finished_at TEXT, result TEXT, message TEXT
);
"#;

const FTS_COLUMNS: &str =
    "node_id UNINDEXED, workspace_id UNINDEXED, name, description, tags, body";

const SYNC_RESUME_SCHEMA: &str = r#"
CREATE TABLE IF NOT EXISTS sync_read_segments (
  workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE, revision_id TEXT NOT NULL,
  byte_offset INTEGER NOT NULL, payload BLOB NOT NULL, saved_at INTEGER NOT NULL,
  PRIMARY KEY (workspace_id, revision_id, byte_offset)
);
CREATE TABLE IF NOT EXISTS sync_read_delays (
  workspace_id TEXT PRIMARY KEY REFERENCES workspaces(id) ON DELETE CASCADE, retry_at INTEGER NOT NULL
);
"#;

const EDITOR_RECOVERY_SCHEMA: &str = r#"
CREATE TABLE IF NOT EXISTS editor_buffers (
  instance_id TEXT NOT NULL, workspace_id TEXT NOT NULL, node_id TEXT NOT NULL,
  file_path TEXT NOT NULL, content TEXT NOT NULL, etag TEXT NOT NULL, updated_at TEXT NOT NULL,
  PRIMARY KEY (instance_id, workspace_id, node_id)
);
CREATE TABLE IF NOT EXISTS revision_acknowledgements (
  workspace_id TEXT NOT NULL, node_id TEXT NOT NULL, local_revision_id TEXT NOT NULL,
  server_revision_id TEXT NOT NULL, server_etag TEXT NOT NULL,
  PRIMARY KEY (workspace_id, node_id, local_revision_id)
);
"#;

/// 打开（或创建）某个「服务器 + 用户」的 SQLite 库。
/// 数据库只由 Rust 单进程访问，配合单实例插件避免并发写（§6.2）。
#[cfg(test)]
pub fn open(path: &Path) -> Result<Connection> {
    let mut connection = Connection::open(path)?;
    verify_and_upgrade_version(&mut connection)?;
    configure_pragmas(&connection)?;
    Ok(connection)
}

pub fn is_plaintext_sqlite(path: &Path) -> Result<bool> {
    if !path.try_exists()? {
        return Ok(false);
    }
    let mut file = fs::File::open(path)?;
    let mut header = [0u8; 16];
    let read = std::io::Read::read(&mut file, &mut header)?;
    Ok(read == 16 && &header == b"SQLite format 3\0")
}

#[cfg(test)]
pub fn is_encrypted_sqlite(path: &Path) -> Result<bool> {
    if !path.exists() {
        return Ok(false);
    }
    let len = fs::metadata(path)?.len();
    Ok(len >= 16 && !is_plaintext_sqlite(path)?)
}

fn apply_sqlcipher_key(connection: &Connection, key: &[u8; 32]) -> Result<()> {
    let hex_key = crate::config::to_hex(key);
    connection.pragma_update(None, "key", format!("x'{hex_key}'"))?;
    Ok(())
}

fn configure_pragmas(connection: &Connection) -> Result<()> {
    connection.busy_timeout(Duration::from_secs(5))?;
    connection.execute_batch(
        "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA temp_store=MEMORY; PRAGMA foreign_keys=ON; PRAGMA secure_delete=ON;",
    )?;
    Ok(())
}

fn remove_sqlite_sidecars(path: &Path) -> Result<()> {
    for suffix in ["-wal", "-shm", "-journal"] {
        let mut sidecar = path.as_os_str().to_owned();
        sidecar.push(suffix);
        match fs::remove_file(sidecar) {
            Ok(()) => (),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => (),
            Err(error) => return Err(error.into()),
        }
    }
    Ok(())
}

fn scrub_and_remove(path: &Path) -> Result<()> {
    if !path.try_exists()? {
        return Ok(());
    }
    if let Ok(len) = fs::metadata(path).map(|m| m.len()) {
        if len > 0 && len <= 64 * 1024 * 1024 {
            if let Ok(mut file) = fs::OpenOptions::new().write(true).open(path) {
                let zeros = vec![0u8; len.min(65_536) as usize];
                let mut remaining = len;
                while remaining > 0 {
                    let chunk = remaining.min(zeros.len() as u64) as usize;
                    let _ = std::io::Write::write_all(&mut file, &zeros[..chunk]);
                    remaining -= chunk as u64;
                }
                let _ = file.sync_all();
            }
        }
    }
    fs::remove_file(path)?;
    Ok(())
}

fn verify_and_upgrade_version(connection: &mut Connection) -> Result<()> {
    let existing: i64 = connection.pragma_query_value(None, "user_version", |row| row.get(0))?;
    if existing > SCHEMA_VERSION {
        return Err(AppError::Downgrade {
            found: existing,
            supported: SCHEMA_VERSION,
        });
    }
    if existing == 0 {
        let transaction = connection.unchecked_transaction()?;
        transaction.execute_batch(SCHEMA_CORE)?;
        create_search_table(&transaction)?;
        transaction.pragma_update(None, "user_version", SCHEMA_VERSION)?;
        transaction.commit()?;
    } else if existing == 1 {
        migrate_v1_to_v2(connection)?;
        migrate_v2_to_v3(connection)?;
    } else if existing == 2 {
        migrate_v2_to_v3(connection)?;
    }
    // Older version-2 clients can continue to use the core schema. They do not
    // need to read a partial transfer until a supported client resumes it.
    connection.execute_batch(SYNC_RESUME_SCHEMA)?;
    connection.execute_batch(EDITOR_RECOVERY_SCHEMA)?;
    Ok(())
}

fn migration_counts(connection: &Connection) -> Result<[i64; 7]> {
    let count = |table| {
        connection.query_row(&format!("SELECT COUNT(*) FROM {table}"), [], |row| {
            row.get(0)
        })
    };
    Ok([
        count("workspaces")?,
        count("nodes")?,
        count("search_fts")?,
        count("revisions")?,
        count("drafts")?,
        count("outbox")?,
        count("conflicts")?,
    ])
}

pub fn has_existing_database_or_backup(path: &Path) -> Result<bool> {
    if path.try_exists()? && fs::metadata(path)?.len() > 0 {
        return Ok(true);
    }
    if path.with_extension("plain.bak").try_exists()? {
        return Ok(true);
    }
    if let Some(parent) = path.parent() {
        if parent.try_exists()? && !prior_migration_backups(path)?.is_empty() {
            return Ok(true);
        }
    }
    Ok(false)
}

fn prior_migration_backups(path: &Path) -> Result<Vec<PathBuf>> {
    let Some(stem) = path.file_stem().and_then(|name| name.to_str()) else {
        return Ok(Vec::new());
    };
    let prefix = format!("{stem}.plain.");
    let mut backups = Vec::new();
    for entry in fs::read_dir(path.parent().unwrap_or_else(|| Path::new(".")))? {
        let entry = entry?;
        let name = entry.file_name();
        let id = name
            .to_str()
            .and_then(|name| name.strip_prefix(&prefix))
            .and_then(|name| name.strip_suffix(".bak"));
        if id.is_some_and(|id| uuid::Uuid::parse_str(id).is_ok()) && entry.file_type()?.is_file() {
            backups.push(entry.path());
        }
    }
    Ok(backups)
}

fn verify_legacy_backup(connection: &Connection, path: &Path) -> Result<()> {
    let mut source = url::Url::from_file_path(path)
        .map_err(|_| AppError::Storage("无法打开原始迁移备份。".into()))?;
    source.query_pairs_mut().append_pair("mode", "ro");
    connection.execute("ATTACH DATABASE ?1 AS original KEY ''", [source.as_str()])?;
    for table in [
        "workspaces",
        "nodes",
        "revisions",
        "generated_metadata",
        "blobs",
        "outbox",
        "conflicts",
        "drafts",
        "sites",
        "site_assets",
        "sync_log",
        "search_fts",
    ] {
        let columns = if table == "search_fts" {
            "rowid, *"
        } else {
            "*"
        };
        let different: bool = connection.query_row(
            &format!(
                "SELECT EXISTS(SELECT {columns} FROM original.{table} EXCEPT SELECT {columns} FROM main.{table})
                     OR EXISTS(SELECT {columns} FROM main.{table} EXCEPT SELECT {columns} FROM original.{table})"
            ),
            [],
            |row| row.get(0),
        )?;
        if different {
            return Err(AppError::Storage(
                "旧迁移备份与现有库内容不同，请保留两份数据等待恢复。".into(),
            ));
        }
    }
    connection.execute_batch("DETACH DATABASE original;")?;
    Ok(())
}

fn export_attached_database(source: &Connection) -> Result<()> {
    source.execute_batch(&format!(
        "SELECT sqlcipher_export('encrypted');
         PRAGMA encrypted.user_version = {SCHEMA_VERSION};
         DETACH DATABASE encrypted;"
    ))?;
    Ok(())
}

fn migrate_plaintext_to_sqlcipher(path: &Path, backup: &Path, key: &[u8; 32]) -> Result<()> {
    if backup.try_exists()? {
        return Err(AppError::Storage(
            "检测到未完成的数据库迁移，请保留原库和备份。".into(),
        ));
    }
    let temp_path = path.with_extension("enc.tmp");
    remove_sqlite_sidecars(&temp_path)?;
    if temp_path.try_exists()? {
        fs::remove_file(&temp_path)?;
    }

    let mut plain = Connection::open(path)?;
    plain.busy_timeout(Duration::from_secs(5))?;
    verify_and_upgrade_version(&mut plain)?;
    plain.execute_batch("PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;")?;
    let counts = migration_counts(&plain)?;
    let hex_key = crate::config::to_hex(key);
    let attach_sql = format!("ATTACH DATABASE ?1 AS encrypted KEY \"x'{hex_key}'\"");
    plain.execute(
        &attach_sql,
        rusqlite::params![temp_path.to_string_lossy().as_ref()],
    )?;
    export_attached_database(&plain)?;
    drop(plain);

    // 验证导出的加密库与 FTS5 虚表可正常解密读写后再原子替换原明文库。
    let verify = Connection::open(&temp_path)?;
    apply_sqlcipher_key(&verify, key)?;
    let ver: i64 = verify.pragma_query_value(None, "user_version", |row| row.get(0))?;
    if ver != SCHEMA_VERSION || migration_counts(&verify)? != counts {
        return Err(AppError::Storage("加密数据库迁移校验失败。".into()));
    }
    drop(verify);
    fs::File::options()
        .write(true)
        .open(&temp_path)?
        .sync_all()?;

    remove_sqlite_sidecars(path)?;
    fs::rename(path, backup)?;
    if let Err(error) = fs::rename(&temp_path, path) {
        fs::rename(backup, path)?;
        return Err(error.into());
    }
    Ok(())
}

pub fn open_encrypted(path: &Path, key: &[u8; 32]) -> Result<Connection> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    let backup = path.with_extension("plain.bak");
    // If the process stopped between renames, start again from the original database.
    let mut existing_backups = prior_migration_backups(path)?;
    if backup.try_exists()? {
        existing_backups.push(backup.clone());
    }
    let primary_has_content = path.try_exists()? && fs::metadata(path)?.len() > 0;
    if !primary_has_content {
        match existing_backups.as_slice() {
            [] => (),
            [original] if is_plaintext_sqlite(original)? => {
                if path.try_exists()? {
                    fs::remove_file(path)?;
                }
                fs::rename(original, path)?;
            }
            _ => {
                return Err(AppError::Storage(
                    "无法确认迁移前的数据库，请保留原始备份。".into(),
                ))
            }
        }
    } else if !existing_backups.is_empty() && is_plaintext_sqlite(path)? {
        return Err(AppError::Storage(
            "检测到多个明文数据库，请保留原始备份。".into(),
        ));
    }
    let needs_migration = is_plaintext_sqlite(path)?;
    if needs_migration {
        migrate_plaintext_to_sqlcipher(path, &backup, key)?;
    }

    let mut connection = Connection::open(path)?;
    apply_sqlcipher_key(&connection, key)?;
    verify_and_upgrade_version(&mut connection)?;
    configure_pragmas(&connection)?;
    if is_plaintext_sqlite(path)? {
        return Err(AppError::Storage("本地数据库加密校验失败。".into()));
    }
    for original in existing_backups
        .iter()
        .filter(|original| **original != backup || !needs_migration)
    {
        if original.try_exists()? {
            verify_legacy_backup(&connection, original)?;
        }
    }
    if !existing_backups.contains(&backup) {
        existing_backups.push(backup);
    }
    for original in existing_backups {
        remove_sqlite_sidecars(&original)?;
        scrub_and_remove(&original)?;
    }
    Ok(connection)
}

fn epoch_seconds_string() -> String {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
        .to_string()
}

/// D-05: Fail-closed legacy offline updates that lack a verified client CAS baseline.
fn migrate_v1_to_v2(connection: &mut Connection) -> Result<()> {
    let now = epoch_seconds_string();
    let transaction = connection.unchecked_transaction()?;
    let legacy_updates = {
        let mut statement = transaction.prepare(
            "SELECT op_id, workspace_id, node_id, base_revision_id, payload_sha256
             FROM outbox
             WHERE op_type='update_file'
               AND state IN ('pending','retry','auth_required','sending','blocked')",
        )?;
        let rows = statement
            .query_map([], |row| {
                Ok((
                    row.get::<_, String>(0)?,
                    row.get::<_, String>(1)?,
                    row.get::<_, Option<String>>(2)?,
                    row.get::<_, Option<String>>(3)?,
                    row.get::<_, Option<String>>(4)?,
                ))
            })?
            .collect::<std::result::Result<Vec<_>, _>>()?;
        rows
    };

    for (op_id, workspace_id, node_id, base_revision_id, local_sha) in legacy_updates {
        if let Some(ref node) = node_id {
            let existing: i64 = transaction.query_row(
                "SELECT COUNT(*) FROM conflicts WHERE node_id=?1 AND resolved_at IS NULL",
                rusqlite::params![node],
                |row| row.get(0),
            )?;
            if existing == 0 {
                let server_revision_id: Option<String> = transaction
                    .query_row(
                        "SELECT server_revision_id FROM nodes WHERE id=?1",
                        rusqlite::params![node],
                        |row| row.get(0),
                    )
                    .ok()
                    .flatten();
                let conflict_id = format!("legacy-{op_id}");
                transaction.execute(
                    "INSERT INTO conflicts (id, workspace_id, node_id, op_id, kind, base_revision_id,
                         local_sha256, server_revision_id, created_at)
                     VALUES (?1,?2,?3,?4,'legacy_ambiguous_baseline',?5,?6,?7,?8)",
                    rusqlite::params![
                        conflict_id,
                        workspace_id,
                        node,
                        op_id,
                        base_revision_id,
                        local_sha,
                        server_revision_id,
                        now
                    ],
                )?;
            }
            transaction.execute(
                "UPDATE nodes SET local_state='conflict' WHERE id=?1",
                rusqlite::params![node],
            )?;
        }
        transaction.execute(
            "UPDATE outbox SET state='conflict', last_error='legacy_ambiguous_baseline', updated_at=?2 WHERE op_id=?1",
            rusqlite::params![op_id, now],
        )?;
    }

    transaction.pragma_update(None, "user_version", 2)?;
    transaction.commit()?;
    Ok(())
}

/// 清除升级前遗留的旧版 Owner (`role = 3`) 缓存租约与清单 ETag，强制联网后刷新为 5 级角色 (`Admin=3 / Owner=4`)。
fn migrate_v2_to_v3(connection: &mut Connection) -> Result<()> {
    let transaction = connection.unchecked_transaction()?;
    transaction.execute(
        "UPDATE workspaces SET manifest_etag = NULL, last_verified_at = NULL WHERE role = 3",
        [],
    )?;
    transaction.execute(
        "UPDATE sites SET role = 0, last_verified_at = NULL WHERE role = 3",
        [],
    )?;
    transaction.pragma_update(None, "user_version", SCHEMA_VERSION)?;
    transaction.commit()?;
    Ok(())
}

/// trigram 支持中文子串（§6.4）；若 SQLite 构建不带 trigram/fts5，逐级回退，
/// 保证离线客户端仍可用（短查询走 §6.4 的 LIKE 回退）。
fn create_search_table(connection: &Connection) -> Result<()> {
    let trigram =
        format!("CREATE VIRTUAL TABLE search_fts USING fts5({FTS_COLUMNS}, tokenize='trigram');");
    if connection.execute_batch(&trigram).is_ok() {
        return Ok(());
    }
    let unicode =
        format!("CREATE VIRTUAL TABLE search_fts USING fts5({FTS_COLUMNS}, tokenize='unicode61');");
    if connection.execute_batch(&unicode).is_ok() {
        return Ok(());
    }
    connection.execute_batch(&format!("CREATE TABLE search_fts ({FTS_COLUMNS});"))?;
    Ok(())
}

pub fn journal_mode(connection: &Connection) -> Result<String> {
    Ok(connection.pragma_query_value(None, "journal_mode", |row| row.get(0))?)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn schema_is_created_and_idempotent() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("knowledge.db");
        {
            let connection = open(&path).unwrap();
            assert_eq!(journal_mode(&connection).unwrap(), "wal");
            let version: i64 = connection
                .pragma_query_value(None, "user_version", |row| row.get(0))
                .unwrap();
            assert_eq!(version, SCHEMA_VERSION);
            for table in [
                "workspaces",
                "nodes",
                "revisions",
                "generated_metadata",
                "blobs",
                "outbox",
                "conflicts",
                "drafts",
                "sites",
                "site_assets",
                "sync_log",
                "search_fts",
            ] {
                let exists: i64 = connection
                    .query_row(
                        "SELECT COUNT(*) FROM sqlite_master WHERE name = ?1",
                        [table],
                        |row| row.get(0),
                    )
                    .unwrap();
                assert_eq!(exists, 1, "missing table {table}");
            }
            connection
                .execute(
                    "INSERT INTO search_fts(node_id, workspace_id, name, description, tags, body) VALUES (?1,?2,?3,?4,?5,?6)",
                    rusqlite::params!["n1", "w1", "演练文档", "", "[]", "离线客户端正文"],
                )
                .unwrap();
        }
        // 重新打开必须复用现有 schema，不得重复建表。
        let reopened = open(&path).unwrap();
        let count: i64 = reopened
            .query_row("SELECT COUNT(*) FROM search_fts", [], |row| row.get(0))
            .unwrap();
        assert_eq!(count, 1);
    }

    #[test]
    fn refuses_to_open_a_newer_database() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("knowledge.db");
        let connection = Connection::open(&path).unwrap();
        connection
            .pragma_update(None, "user_version", SCHEMA_VERSION + 1)
            .unwrap();
        drop(connection);
        assert!(matches!(open(&path), Err(AppError::Downgrade { .. })));
    }

    #[test]
    fn v1_to_v2_migration_marks_legacy_unverified_updates_as_conflicts() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("legacy.db");
        {
            let conn = Connection::open(&path).unwrap();
            conn.execute_batch(SCHEMA_CORE).unwrap();
            create_search_table(&conn).unwrap();
            conn.execute(
                "INSERT INTO workspaces (id, name, kind, role, sync_mode, last_verified_at)
                 VALUES ('ws-1','个人','0',3,'full','1')",
                [],
            )
            .unwrap();
            conn.execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind,
                     tree_version, current_revision_id, server_revision_id, local_state)
                 VALUES ('n-upd','ws-1',NULL,'a.md','A.MD',1,1,'rev-local','rev-srv','queued')",
                [],
            )
            .unwrap();
            conn.execute(
                "INSERT INTO nodes (id, workspace_id, parent_id, name, normalized_name, kind,
                     tree_version, current_revision_id, server_revision_id, local_state)
                 VALUES ('n-new','ws-1',NULL,'b.md','B.MD',1,0,'rev-new',NULL,'queued')",
                [],
            )
            .unwrap();
            conn.execute(
                "INSERT INTO outbox (op_id,seq,workspace_id,op_type,node_id,base_revision_id,payload_sha256,state,created_at,updated_at)
                 VALUES ('o-upd',1,'ws-1','update_file','n-upd','rev-srv','abc','pending','1','1')",
                [],
            )
            .unwrap();
            conn.execute(
                "INSERT INTO outbox (op_id,seq,workspace_id,op_type,node_id,payload_sha256,state,created_at,updated_at)
                 VALUES ('o-new',2,'ws-1','create_file','n-new','def','pending','1','1')",
                [],
            )
            .unwrap();
            conn.execute(
                "INSERT INTO outbox (op_id,seq,workspace_id,op_type,node_id,base_revision_id,payload_sha256,state,created_at,updated_at)
                 VALUES ('o-done',3,'ws-1','update_file','n-upd','rev-0','000','done','1','1')",
                [],
            )
            .unwrap();
            conn.pragma_update(None, "user_version", 1).unwrap();
        }
        let reopened = open(&path).unwrap();
        let version: i64 = reopened
            .pragma_query_value(None, "user_version", |row| row.get(0))
            .unwrap();
        assert_eq!(version, SCHEMA_VERSION);
        let upd_state: String = reopened
            .query_row("SELECT state FROM outbox WHERE op_id='o-upd'", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(upd_state, "conflict");
        let new_state: String = reopened
            .query_row("SELECT state FROM outbox WHERE op_id='o-new'", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(new_state, "pending");
        let done_state: String = reopened
            .query_row("SELECT state FROM outbox WHERE op_id='o-done'", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(done_state, "done");
        let node_state: String = reopened
            .query_row(
                "SELECT local_state FROM nodes WHERE id='n-upd'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(node_state, "conflict");
        let conflict_kind: String = reopened
            .query_row(
                "SELECT kind FROM conflicts WHERE node_id='n-upd' AND resolved_at IS NULL",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(conflict_kind, "legacy_ambiguous_baseline");
    }

    #[test]
    fn migrates_v2_legacy_role_3_cache_on_upgrade_to_v3() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("v2-upgrade.db");
        {
            let conn = Connection::open(&path).unwrap();
            conn.execute_batch(SCHEMA_CORE).unwrap();
            conn.execute_batch(
                "CREATE TABLE search_fts (node_id, workspace_id, name, description, tags, body);",
            )
            .unwrap();
            conn.execute(
                "INSERT INTO workspaces (id, name, kind, role, manifest_etag, last_verified_at)
                 VALUES ('w3', 'Legacy Owner', 1, 3, 'W/\"m1\"', '999'),
                        ('w2', 'Writer Space', 1, 2, 'W/\"m2\"', '999')",
                [],
            )
            .unwrap();
            conn.execute(
                "INSERT INTO sites (id, title, role, last_verified_at)
                 VALUES ('s3', 'Legacy Site Owner', 3, '999'),
                        ('s1', 'Reader Site', 1, '999')",
                [],
            )
            .unwrap();
            conn.pragma_update(None, "user_version", 2).unwrap();
        }
        let reopened = open(&path).unwrap();
        let version: i64 = reopened
            .pragma_query_value(None, "user_version", |row| row.get(0))
            .unwrap();
        assert_eq!(version, SCHEMA_VERSION);
        let (w3_etag, w3_verified): (Option<String>, Option<String>) = reopened
            .query_row(
                "SELECT manifest_etag, last_verified_at FROM workspaces WHERE id='w3'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert!(w3_etag.is_none());
        assert!(w3_verified.is_none());
        let (w2_etag, w2_verified): (Option<String>, Option<String>) = reopened
            .query_row(
                "SELECT manifest_etag, last_verified_at FROM workspaces WHERE id='w2'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(w2_etag.as_deref(), Some("W/\"m2\""));
        assert_eq!(w2_verified.as_deref(), Some("999"));
        let (s3_role, s3_verified): (i64, Option<String>) = reopened
            .query_row(
                "SELECT role, last_verified_at FROM sites WHERE id='s3'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(s3_role, 0);
        assert!(s3_verified.is_none());
        let (s1_role, s1_verified): (i64, Option<String>) = reopened
            .query_row(
                "SELECT role, last_verified_at FROM sites WHERE id='s1'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .unwrap();
        assert_eq!(s1_role, 1);
        assert_eq!(s1_verified.as_deref(), Some("999"));
    }

    #[test]
    fn secure_delete_is_enabled_and_scrubs_deleted_content() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("secure.db");
        let sentinel = "CONFIDENTIAL_FTS_BODY_MARKER_948271";
        {
            let connection = open(&path).unwrap();
            let secure: i64 = connection
                .pragma_query_value(None, "secure_delete", |row| row.get(0))
                .unwrap();
            assert_eq!(secure, 1, "必须启用 PRAGMA secure_delete=ON");
            connection
                .execute(
                    "INSERT INTO search_fts(node_id, workspace_id, name, description, tags, body)
                     VALUES ('n1','ws-1','doc.md','','[]',?1)",
                    rusqlite::params![sentinel],
                )
                .unwrap();
            connection
                .execute("DELETE FROM search_fts WHERE node_id='n1'", [])
                .unwrap();
            connection
                .execute_batch("PRAGMA wal_checkpoint(TRUNCATE); VACUUM;")
                .unwrap();
        }
        let bytes = fs::read(&path).unwrap();
        assert!(
            !bytes
                .windows(sentinel.len())
                .any(|w| w == sentinel.as_bytes()),
            "删除并整理后磁盘数据库文件中不得残留明文"
        );
    }

    #[test]
    fn sqlcipher_migration_encrypts_plaintext_keeps_fts5_and_blocks_downgrade() {
        let dir = tempfile::tempdir().unwrap();
        let db_path = dir.path().join("knowledge.db");
        let sentinel = "CONFIDENTIAL_SQLCIPHER_BODY_88421";
        {
            let conn = open(&db_path).unwrap();
            conn.execute(
                "INSERT INTO workspaces (id, name, kind, role, sync_mode, local_state, last_verified_at)
                 VALUES ('ws-1', '个人', 0, 3, 'full', 'synced', ?1)",
                rusqlite::params![epoch_seconds_string()],
            )
            .unwrap();
            conn.execute(
                "INSERT INTO nodes (id, server_id, workspace_id, parent_id, name, normalized_name, kind, tree_version)
                 VALUES ('n1', 'n1', 'ws-1', NULL, 'doc.md', 'DOC.MD', 1, 1)",
                [],
            )
            .unwrap();
            conn.execute(
                "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
                 VALUES ('n1', 'ws-1', 'doc.md', '', '[]', ?1)",
                rusqlite::params![sentinel],
            )
            .unwrap();
        }
        assert!(is_plaintext_sqlite(&db_path).unwrap());

        let db_key = [0x42u8; 32];
        {
            let encrypted = open_encrypted(&db_path, &db_key).unwrap();
            let ver: i64 = encrypted
                .pragma_query_value(None, "user_version", |r| r.get(0))
                .unwrap();
            assert_eq!(ver, SCHEMA_VERSION);
            let secure: i64 = encrypted
                .pragma_query_value(None, "secure_delete", |r| r.get(0))
                .unwrap();
            assert_eq!(secure, 1);
            let hits = crate::search::search(&encrypted, "SQLCIPHER_BODY", 10, 7).unwrap();
            assert_eq!(hits.len(), 1);
            assert_eq!(hits[0].node_id, "n1");
        }

        assert!(is_encrypted_sqlite(&db_path).unwrap());
        assert!(!is_plaintext_sqlite(&db_path).unwrap());
        let raw = fs::read(&db_path).unwrap();
        assert!(!raw.starts_with(b"SQLite format 3\0"));
        assert!(!raw
            .windows(sentinel.len())
            .any(|w| w == sentinel.as_bytes()));

        // No key or wrong key must fail to open the encrypted database.
        assert!(open(&db_path).is_err());
        assert!(open_encrypted(&db_path, &[0x99u8; 32]).is_err());

        // Reopening an encrypted database keeps the same key.
        {
            let reopened = open_encrypted(&db_path, &db_key).unwrap();
            let name: String = reopened
                .query_row("SELECT name FROM nodes WHERE id='n1'", [], |r| r.get(0))
                .unwrap();
            assert_eq!(name, "doc.md");
        }
        assert!(is_encrypted_sqlite(&db_path).unwrap());
    }

    fn check_migration_recovers_original(backup_extension: &str, empty_primary: bool) {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("knowledge.db");
        let backup = path.with_extension(backup_extension);
        let staging = path.with_extension("enc.tmp");
        let plain = open(&path).unwrap();
        plain
            .execute(
                "INSERT INTO workspaces (id, name, kind, role, sync_mode, local_state)
             VALUES ('ws-1', 'recover me', 0, 3, 'full', 'synced')",
                [],
            )
            .unwrap();
        drop(plain);
        fs::rename(&path, &backup).unwrap();
        if empty_primary {
            fs::File::create(&path).unwrap();
        }
        fs::write(&staging, b"partial export").unwrap();

        let recovered = open_encrypted(&path, &[0x42; 32]).unwrap();
        let name: String = recovered
            .query_row("SELECT name FROM workspaces WHERE id='ws-1'", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(name, "recover me");
        assert!(is_encrypted_sqlite(&path).unwrap());
        assert!(!backup.exists());
        assert!(!staging.exists());
    }

    #[test]
    fn migration_recovers_original_after_interrupted_replacement() {
        check_migration_recovers_original("plain.bak", false);
        check_migration_recovers_original(&format!("plain.{}.bak", uuid::Uuid::now_v7()), true);
    }

    fn check_backup_is_only_scrubbed_after_verification(backup_extension: &str) {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("knowledge.db");
        let backup = path.with_extension(backup_extension);
        let key = [0x42; 32];
        let plain = open(&backup).unwrap();
        plain.execute(
            "INSERT INTO drafts (node_id,content_sha256,updated_at) VALUES ('only-copy','draft','1')",
            [],
        )
        .unwrap();
        drop(plain);
        let mut empty = Connection::open(&path).unwrap();
        apply_sqlcipher_key(&empty, &key).unwrap();
        verify_and_upgrade_version(&mut empty).unwrap();
        drop(empty);
        assert!(open_encrypted(&path, &key).is_err());
        assert!(backup.exists());

        let encrypted = Connection::open(&path).unwrap();
        apply_sqlcipher_key(&encrypted, &key).unwrap();
        encrypted
            .execute(
                "INSERT INTO drafts (node_id,content_sha256,updated_at) VALUES ('only-copy','draft','1')",
                [],
            )
            .unwrap();
        drop(encrypted);
        drop(open_encrypted(&path, &key).unwrap());
        assert!(!backup.exists());
    }

    #[test]
    fn preexisting_backups_are_verified_even_after_a_rollback() {
        check_backup_is_only_scrubbed_after_verification("plain.bak");
        check_backup_is_only_scrubbed_after_verification(&format!(
            "plain.{}.bak",
            uuid::Uuid::now_v7()
        ));
    }

    #[test]
    fn source_survives_staging_io_failure_and_retries() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("knowledge.db");
        drop(open(&path).unwrap());
        let original = fs::read(&path).unwrap();
        let staging = path.with_extension("enc.tmp");
        fs::create_dir(&staging).unwrap();

        assert!(open_encrypted(&path, &[0x42; 32]).is_err());
        assert_eq!(fs::read(&path).unwrap(), original);
        fs::remove_dir(&staging).unwrap();
        drop(open_encrypted(&path, &[0x42; 32]).unwrap());
        assert!(is_encrypted_sqlite(&path).unwrap());
    }

    #[test]
    fn sqlite_full_during_export_preserves_drafts_and_retries() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("knowledge.db");
        let stage = path.with_extension("enc.tmp");
        let key = [0x42; 32];
        let plain = open(&path).unwrap();
        plain
            .execute(
                "INSERT INTO drafts (node_id,content_sha256,updated_at) VALUES ('n1','draft','1')",
                [],
            )
            .unwrap();
        let key_hex = crate::config::to_hex(&key);
        plain
            .execute(
                &format!("ATTACH DATABASE ?1 AS encrypted KEY \"x'{key_hex}'\""),
                [stage.to_str().unwrap()],
            )
            .unwrap();
        plain
            .execute_batch("PRAGMA encrypted.max_page_count=1;")
            .unwrap();
        let failure = export_attached_database(&plain).unwrap_err().to_string();
        assert!(failure.contains("full"), "{failure}");
        drop(plain);

        assert!(is_plaintext_sqlite(&path).unwrap());
        let reopened = open_encrypted(&path, &key).unwrap();
        let draft: String = reopened
            .query_row(
                "SELECT content_sha256 FROM drafts WHERE node_id='n1'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(draft, "draft");
        assert!(!stage.exists());
    }
}
