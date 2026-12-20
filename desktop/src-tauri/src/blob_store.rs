use crate::{
    config::to_hex,
    error::{AppError, Result},
};
use chacha20poly1305::{
    aead::{Aead, KeyInit, Payload},
    XChaCha20Poly1305, XNonce,
};
use sha2::{Digest, Sha256};
use std::{
    collections::HashSet,
    fs,
    io::{Read, Write},
    path::{Path, PathBuf},
    time::Duration,
};

const FLAG_ZSTD: u8 = 0x01;
const FLAG_ENCRYPTED: u8 = 0x02;
const NONCE_LENGTH: usize = 24;

pub fn contains_encrypted_blobs(root: &Path) -> Result<bool> {
    if !root.try_exists()? {
        return Ok(false);
    }
    for shard in fs::read_dir(root)? {
        let shard = shard?;
        if !shard.file_type()?.is_dir() {
            continue;
        }
        for entry in fs::read_dir(shard.path())? {
            let entry = entry?;
            if entry.file_type()?.is_file() {
                let mut flags = [0; 1];
                if fs::File::open(entry.path())?.read(&mut flags)? == 1
                    && flags[0] & FLAG_ENCRYPTED != 0
                {
                    return Ok(true);
                }
            }
        }
    }
    Ok(false)
}

#[derive(Debug, Clone, serde::Serialize)]
pub struct BlobMeta {
    pub sha256: String,
    pub size: i64,
    pub compression: String,
    pub encryption: String,
}

/// 内容寻址 Blob 仓（§6.3）：键永远是**明文原始字节**的 SHA-256，
/// 压缩/加密不改变键；写入走临时文件 + fsync + 原子 rename。
pub struct BlobStore {
    root: PathBuf,
    key: Option<[u8; 32]>,
}

impl BlobStore {
    pub fn new(root: PathBuf, key: Option<[u8; 32]>) -> Result<Self> {
        fs::create_dir_all(&root)?;
        Ok(Self { root, key })
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    fn path_for(&self, hash: &str) -> PathBuf {
        self.root.join(&hash[..2]).join(hash)
    }

    pub fn exists(&self, hash: &str) -> bool {
        valid_hash(hash) && self.path_for(hash).exists()
    }

    /// `is_text` 决定是否 zstd 压缩；图片按原字节存（§6.3）。
    pub fn put(&self, bytes: &[u8], is_text: bool) -> Result<BlobMeta> {
        let hash = to_hex(&Sha256::digest(bytes));
        let path = self.path_for(&hash);
        let compression = if is_text { "zstd" } else { "none" };
        let encryption = if self.key.is_some() {
            "xchacha20poly1305"
        } else {
            "none"
        };
        if path.exists() {
            return Ok(BlobMeta {
                sha256: hash,
                size: bytes.len() as i64,
                compression: compression.into(),
                encryption: encryption.into(),
            });
        }
        let payload = if is_text {
            zstd::encode_all(bytes, 3).map_err(|e| AppError::Storage(e.to_string()))?
        } else {
            bytes.to_vec()
        };
        let mut flags = if is_text { FLAG_ZSTD } else { 0 };
        let mut body = Vec::with_capacity(payload.len() + NONCE_LENGTH + 17);
        if let Some(key) = &self.key {
            flags |= FLAG_ENCRYPTED;
            let mut nonce = [0u8; NONCE_LENGTH];
            getrandom::fill(&mut nonce)
                .map_err(|e| AppError::Storage(format!("随机数不可用：{e}")))?;
            let cipher = XChaCha20Poly1305::new_from_slice(key)
                .map_err(|e| AppError::Storage(format!("密钥无效：{e}")))?;
            let encrypted = cipher
                .encrypt(
                    XNonce::from_slice(&nonce),
                    Payload {
                        msg: &payload,
                        aad: hash.as_bytes(),
                    },
                )
                .map_err(|_| AppError::Storage("Blob 加密失败。".into()))?;
            body.extend_from_slice(&nonce);
            body.extend_from_slice(&encrypted);
        } else {
            body.extend_from_slice(&payload);
        }
        let mut file_bytes = Vec::with_capacity(body.len() + 1);
        file_bytes.push(flags);
        file_bytes.extend_from_slice(&body);

        fs::create_dir_all(path.parent().unwrap())?;
        let temporary = path.with_extension(format!("{}.tmp", uuid::Uuid::now_v7()));
        {
            let mut file = fs::File::create(&temporary)?;
            file.write_all(&file_bytes)?;
            file.sync_all()?;
        }
        match fs::rename(&temporary, &path) {
            Ok(()) => {}
            Err(error) => {
                let _ = fs::remove_file(&temporary);
                // 另一个进程刚写入同一内容：视为成功。
                if !path.exists() {
                    return Err(error.into());
                }
            }
        }
        Ok(BlobMeta {
            sha256: hash,
            size: bytes.len() as i64,
            compression: compression.into(),
            encryption: encryption.into(),
        })
    }

    pub fn get(&self, hash: &str) -> Result<Vec<u8>> {
        if !valid_hash(hash) {
            return Err(AppError::Validation("Blob 键格式无效。".into()));
        }
        let raw = fs::read(self.path_for(hash))
            .map_err(|_| AppError::Storage("Blob 缺失，需要重新下载。".into()))?;
        let (flags, rest) = raw
            .split_first()
            .ok_or_else(|| AppError::Storage("Blob 已损坏。".into()))?;
        let mut payload: Vec<u8>;
        let mut cursor = rest;
        if flags & FLAG_ENCRYPTED != 0 {
            let key = self
                .key
                .as_ref()
                .ok_or_else(|| AppError::Storage("数据密钥不可用，需要重新授权。".into()))?;
            if cursor.len() < NONCE_LENGTH {
                return Err(AppError::Storage("Blob 已损坏。".into()));
            }
            let (nonce, ciphertext) = cursor.split_at(NONCE_LENGTH);
            let cipher = XChaCha20Poly1305::new_from_slice(key)
                .map_err(|e| AppError::Storage(format!("密钥无效：{e}")))?;
            payload = cipher
                .decrypt(
                    XNonce::from_slice(nonce),
                    Payload {
                        msg: ciphertext,
                        aad: hash.as_bytes(),
                    },
                )
                .map_err(|_| AppError::Storage("Blob 解密失败，可能已被替换。".into()))?;
            cursor = &payload;
        }
        payload = if flags & FLAG_ZSTD != 0 {
            zstd::decode_all(cursor).map_err(|_| AppError::Storage("Blob 解压失败。".into()))?
        } else {
            cursor.to_vec()
        };
        // 读取时校验 hash：不一致视为损坏并触发重新下载（§6.3）。
        if to_hex(&Sha256::digest(&payload)) != hash {
            return Err(AppError::Storage("Blob 校验失败。".into()));
        }
        Ok(payload)
    }

    /// mark-and-sweep GC（§6.3）：从调用方给出的存活集合推导，跳过最近 10 分钟
    /// 创建的 Blob，避免误删正在提交的数据。
    pub fn gc(&self, live: &HashSet<String>) -> Result<usize> {
        let mut removed = 0usize;
        if !self.root.exists() {
            return Ok(0);
        }
        for shard in fs::read_dir(&self.root)? {
            let shard = shard?;
            if !shard.file_type()?.is_dir() {
                continue;
            }
            for entry in fs::read_dir(shard.path())? {
                let entry = entry?;
                if !entry.file_type()?.is_file() {
                    continue;
                }
                let name = entry.file_name().to_string_lossy().into_owned();
                if !valid_hash(&name) || live.contains(&name) {
                    continue;
                }
                let age = entry
                    .metadata()?
                    .modified()?
                    .elapsed()
                    .unwrap_or(Duration::ZERO);
                if age < Duration::from_secs(600) {
                    continue;
                }
                fs::remove_file(entry.path())?;
                removed += 1;
            }
        }
        Ok(removed)
    }

    pub fn disk_bytes_by_hash(&self) -> Result<Vec<(String, u64)>> {
        let mut entries = Vec::new();
        if !self.root.exists() {
            return Ok(entries);
        }
        for shard in fs::read_dir(&self.root)? {
            let shard = shard?;
            if !shard.file_type()?.is_dir() {
                continue;
            }
            for entry in fs::read_dir(shard.path())? {
                let entry = entry?;
                if !entry.file_type()?.is_file() {
                    continue;
                }
                let name = entry.file_name().to_string_lossy().into_owned();
                if !valid_hash(&name) {
                    continue;
                }
                entries.push((name, entry.metadata()?.len()));
            }
        }
        Ok(entries)
    }

    pub fn total_disk_bytes(&self) -> Result<u64> {
        Ok(self
            .disk_bytes_by_hash()?
            .into_iter()
            .map(|(_, len)| len)
            .sum())
    }

    pub fn remove(&self, hash: &str) -> Result<bool> {
        if !valid_hash(hash) {
            return Ok(false);
        }
        let path = self.path_for(hash);
        match fs::remove_file(&path) {
            Ok(()) => {
                if let Some(parent) = path.parent() {
                    let _ = fs::remove_dir(parent);
                }
                Ok(true)
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(false),
            Err(error) => Err(error.into()),
        }
    }
}

fn valid_hash(hash: &str) -> bool {
    hash.len() == 64 && hash.bytes().all(|b| b.is_ascii_hexdigit())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::SystemTime;

    fn store(dir: &tempfile::TempDir, encrypted: bool) -> BlobStore {
        let key = encrypted.then_some([7u8; 32]);
        BlobStore::new(dir.path().join("blobs"), key).unwrap()
    }

    #[test]
    fn text_round_trip_is_deduplicated_and_hash_verified() {
        let dir = tempfile::tempdir().unwrap();
        let store = store(&dir, false);
        let body = "# 离线客户端\n\n中文正文".as_bytes();
        let meta = store.put(body, true).unwrap();
        assert_eq!(meta.sha256.len(), 64);
        assert_eq!(meta.compression, "zstd");
        assert_eq!(store.get(&meta.sha256).unwrap(), body);
        assert_eq!(store.put(body, true).unwrap().sha256, meta.sha256);
        assert!(store.exists(&meta.sha256));
    }

    #[test]
    fn encrypted_round_trip_and_tamper_detection() {
        let dir = tempfile::tempdir().unwrap();
        let store = store(&dir, true);
        let body = b"secret".as_slice();
        let meta = store.put(body, true).unwrap();
        assert_eq!(meta.encryption, "xchacha20poly1305");
        assert_eq!(store.get(&meta.sha256).unwrap(), body);
        let path = store.path_for(&meta.sha256);
        let mut bytes = fs::read(&path).unwrap();
        let last = bytes.len() - 1;
        bytes[last] ^= 0x01;
        fs::write(&path, bytes).unwrap();
        assert!(store.get(&meta.sha256).is_err());
        // 加密 Blob 不能用无密钥实例解密。
        let plain = BlobStore::new(dir.path().join("blobs"), None).unwrap();
        assert!(plain.get(&meta.sha256).is_err());
    }

    #[test]
    fn gc_preserves_live_blobs_and_recent_files() {
        let dir = tempfile::tempdir().unwrap();
        let store = store(&dir, false);
        let keep = store.put(b"keep", true).unwrap().sha256;
        let drop = store.put(b"drop", true).unwrap().sha256;
        // 把待删 Blob 的 mtime 推到 11 分钟前，进入可 GC 窗口。
        let path = store.path_for(&drop);
        let old =
            filetime::FileTime::from_system_time(SystemTime::now() - Duration::from_secs(660));
        filetime::set_file_mtime(&path, old).unwrap();
        let mut live = HashSet::new();
        live.insert(keep.clone());
        assert_eq!(store.gc(&live).unwrap(), 1);
        assert!(store.exists(&keep));
        assert!(!store.exists(&drop));
    }
}
