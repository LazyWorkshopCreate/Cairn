use std::{
    fs::{self, OpenOptions},
    hash::{BuildHasher, RandomState},
    io::Write,
    path::{Path, PathBuf},
    sync::atomic::{AtomicU64, Ordering},
    time::{Duration, SystemTime, UNIX_EPOCH},
};

use reqwest::header::{HeaderMap, HeaderName, HeaderValue, USER_AGENT};
use serde_json::{Value, json};

const MAX_LOCAL_DIAG_FILE_BYTES: u64 = 10 * 1024 * 1024;
const LOCAL_RETENTION_DAYS: u64 = 14;
const REDACTED: &str = "[REDACTED]";

static UUID_COUNTER: AtomicU64 = AtomicU64::new(1);

pub(crate) fn new_request_id() -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    let pid = u64::from(std::process::id());
    let seq = UUID_COUNTER.fetch_add(1, Ordering::Relaxed);
    let hi = RandomState::new().hash_one((nanos, pid, seq, 0x9e37_79b9_7f4a_7c15_u64));
    let lo =
        RandomState::new().hash_one((seq, nanos.rotate_left(17), pid, 0xbf58_476d_1ce4_e5b9_u64));
    let mut bytes = [0u8; 16];
    bytes[..8].copy_from_slice(&hi.to_be_bytes());
    bytes[8..].copy_from_slice(&lo.to_be_bytes());
    // RFC 4122 version 4 & variant 10xx
    bytes[6] = (bytes[6] & 0x0f) | 0x40;
    bytes[8] = (bytes[8] & 0x3f) | 0x80;
    format!(
        "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        bytes[0],
        bytes[1],
        bytes[2],
        bytes[3],
        bytes[4],
        bytes[5],
        bytes[6],
        bytes[7],
        bytes[8],
        bytes[9],
        bytes[10],
        bytes[11],
        bytes[12],
        bytes[13],
        bytes[14],
        bytes[15],
    )
}

pub(crate) fn default_headers(version: &str, command_label: &str, request_id: &str) -> HeaderMap {
    let mut map = HeaderMap::new();
    let ua = format!(
        "cairn-cli/{} ({}/{})",
        version,
        std::env::consts::OS,
        std::env::consts::ARCH
    );
    if let Ok(val) = HeaderValue::from_str(&ua) {
        map.insert(USER_AGENT, val);
    }
    map.insert(
        HeaderName::from_static("x-client-channel"),
        HeaderValue::from_static("cli"),
    );
    if let Ok(val) = HeaderValue::from_str(version) {
        map.insert(HeaderName::from_static("x-client-version"), val);
    }
    if let Ok(val) = HeaderValue::from_str(command_label) {
        map.insert(HeaderName::from_static("x-cli-command"), val);
    }
    if let Ok(val) = HeaderValue::from_str(request_id) {
        map.insert(HeaderName::from_static("x-request-id"), val);
    }
    map
}

pub(crate) fn record_cli_failure(
    version: &str,
    server: &str,
    command_label: &str,
    request_id: &str,
    status_code: Option<u16>,
    error_kind: &str,
    error_detail: Value,
) {
    if std::env::var("CAIRN_CLI_DIAGNOSTICS")
        .map(|v| matches!(v.trim(), "0" | "false" | "FALSE" | "off" | "OFF"))
        .unwrap_or(false)
    {
        return;
    }
    let Some(dir) = resolve_log_dir() else {
        return;
    };
    let _ = append_failure_to_dir(
        &dir,
        MAX_LOCAL_DIAG_FILE_BYTES,
        LOCAL_RETENTION_DAYS,
        version,
        server,
        command_label,
        request_id,
        status_code,
        error_kind,
        error_detail,
    );
}

fn resolve_log_dir() -> Option<PathBuf> {
    if let Ok(custom) = std::env::var("CAIRN_CLI_LOG_DIR") {
        let trimmed = custom.trim();
        if !trimmed.is_empty() {
            return Some(PathBuf::from(trimmed));
        }
    }
    #[cfg(windows)]
    {
        std::env::var_os("LOCALAPPDATA")
            .map(PathBuf::from)
            .map(|base| base.join("cairn").join("logs"))
    }
    #[cfg(not(windows))]
    {
        if let Some(state) = std::env::var_os("XDG_STATE_HOME").filter(|v| !v.is_empty()) {
            return Some(PathBuf::from(state).join("cairn").join("logs"));
        }
        std::env::var_os("HOME").map(|home| {
            PathBuf::from(home)
                .join(".local")
                .join("state")
                .join("cairn")
                .join("logs")
        })
    }
}

#[allow(clippy::too_many_arguments)]
fn append_failure_to_dir(
    dir: &Path,
    max_file_bytes: u64,
    retention_days: u64,
    version: &str,
    server: &str,
    command_label: &str,
    request_id: &str,
    status_code: Option<u16>,
    error_kind: &str,
    error_detail: Value,
) -> std::io::Result<PathBuf> {
    fs::create_dir_all(dir)?;
    let now = SystemTime::now();
    let epoch_secs = now
        .duration_since(UNIX_EPOCH)
        .unwrap_or(Duration::ZERO)
        .as_secs();
    let date_tag = utc_date_tag(epoch_secs);
    let active_path = dir.join(format!("cli-diagnostics-{date_tag}.jsonl"));

    let entry = json!({
        "occurredAtUnix": epoch_secs,
        "dateUtc": date_tag,
        "cliVersion": version,
        "os": std::env::consts::OS,
        "arch": std::env::consts::ARCH,
        "server": sanitize_text(server),
        "command": command_label,
        "requestId": request_id,
        "statusCode": status_code,
        "errorKind": error_kind,
        "detail": sanitize_value(error_detail),
    });
    let mut line = serde_json::to_string(&entry).unwrap_or_else(|_| "{}".to_string());
    line.push('\n');

    if let Ok(meta) = fs::metadata(&active_path)
        && meta.len() > 0
        && meta.len().saturating_add(line.len() as u64) > max_file_bytes
    {
        roll_active_file(dir, &active_path, &date_tag)?;
    }

    let mut file = OpenOptions::new()
        .create(true)
        .append(true)
        .open(&active_path)?;
    file.write_all(line.as_bytes())?;
    file.flush()?;

    let _ = cleanup_expired_files(dir, now, retention_days);
    Ok(active_path)
}

fn roll_active_file(dir: &Path, active_path: &Path, date_tag: &str) -> std::io::Result<()> {
    for seq in 1..=999u16 {
        let candidate = dir.join(format!("cli-diagnostics-{date_tag}.{seq:03}.jsonl"));
        if !candidate.exists() {
            fs::rename(active_path, candidate)?;
            return Ok(());
        }
    }
    Ok(())
}

fn cleanup_expired_files(dir: &Path, now: SystemTime, retention_days: u64) -> std::io::Result<()> {
    let max_age = Duration::from_secs(retention_days.saturating_mul(86_400));
    let Ok(entries) = fs::read_dir(dir) else {
        return Ok(());
    };
    for entry in entries.flatten() {
        let path = entry.path();
        let Some(name) = path.file_name().and_then(|s| s.to_str()) else {
            continue;
        };
        if !name.starts_with("cli-diagnostics-") || !name.ends_with(".jsonl") {
            continue;
        }
        if let Ok(meta) = entry.metadata()
            && let Ok(modified) = meta.modified()
            && let Ok(age) = now.duration_since(modified)
            && age > max_age
        {
            let _ = fs::remove_file(path);
        }
    }
    Ok(())
}

fn is_sensitive_key(key: &str) -> bool {
    let compact: String = key
        .chars()
        .filter(|c| c.is_ascii_alphanumeric())
        .map(|c| c.to_ascii_lowercase())
        .collect();
    compact == "k"
        || compact == "h"
        || compact == "handle"
        || compact == "devicehandle"
        || [
            "password",
            "passwd",
            "secret",
            "token",
            "apikey",
            "authorization",
            "cookie",
            "webhook",
            "otp",
            "code",
            "pepper",
            "credential",
            "ticket",
            "clientstate",
            "exchangecode",
            "codeverifier",
            "codechallenge",
            "pagetoken",
        ]
        .iter()
        .any(|needle| compact.contains(needle))
}

fn sanitize_value(value: Value) -> Value {
    match value {
        Value::Object(map) => {
            let mut out = serde_json::Map::with_capacity(map.len());
            for (k, v) in map {
                if is_sensitive_key(&k) {
                    out.insert(k, Value::String(REDACTED.to_string()));
                } else {
                    out.insert(k, sanitize_value(v));
                }
            }
            Value::Object(out)
        }
        Value::Array(items) => Value::Array(items.into_iter().map(sanitize_value).collect()),
        Value::String(s) => Value::String(sanitize_text(&s)),
        other => other,
    }
}

pub(crate) fn sanitize_text(input: &str) -> String {
    const SECRET_MARKERS: &[&str] = &[
        "bearer ",
        "key=",
        "?k=",
        "#k=",
        "&k=",
        "?h=",
        "#h=",
        "&h=",
        "handle=",
        "client_state=",
        "clientstate=",
        "exchange_code=",
        "exchangecode=",
        "code_verifier=",
        "codeverifier=",
        "code_challenge=",
        "codechallenge=",
        "page_token=",
        "pagetoken=",
        "pairing_code=",
        "pairingcode=",
        "access_code=",
        "accesscode=",
        "access_token=",
        "refresh_token=",
    ];
    let lowercase = input.to_ascii_lowercase();
    let has_standalone_h = lowercase.match_indices("h=").any(|(idx, _)| {
        idx == 0
            || !(lowercase.as_bytes()[idx - 1].is_ascii_alphanumeric()
                || lowercase.as_bytes()[idx - 1] == b'_')
    });
    if has_standalone_h
        || SECRET_MARKERS
            .iter()
            .any(|marker| lowercase.contains(marker))
    {
        return REDACTED.to_string();
    }
    input.chars().take(2048).collect()
}

fn utc_date_tag(epoch_secs: u64) -> String {
    // Civil date from Unix epoch days (Howard Hinnant's algorithm, zero external crates).
    let z = (epoch_secs / 86_400) as i64 + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146_096) / 365;
    let y = yoe as i64 + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = if m <= 2 { y + 1 } else { y };
    format!("{year:04}-{m:02}-{d:02}")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn redacts_secrets_and_rolls_over_when_size_exceeded() {
        let dir = std::env::temp_dir().join(format!(
            "cairn-cli-diag-test-{}",
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let detail = json!({
            "error": "validation_error",
            "password": "secret-password-123",
            "k": "pairing-fragment-test",
            "accessCode": "visitor-code-test",
            "next": "https://cairn.example.com/pair-web#k=abc123456789",
            "form": "pairing_code=pairing-form-test&refresh_token=refresh-form-test",
            "message": "Auth failed with Bearer eyJhbGciOiJIUzI1NiJ9.payload"
        });
        let path1 = append_failure_to_dir(
            &dir,
            200, // small threshold to force rollover on 2nd write
            14,
            "0.5.0",
            "https://cairn.example.com/",
            "request post",
            "req-1",
            Some(422),
            "http_error",
            detail.clone(),
        )
        .unwrap();
        let _path2 = append_failure_to_dir(
            &dir,
            200,
            14,
            "0.5.0",
            "https://cairn.example.com/",
            "request post",
            "req-2",
            Some(422),
            "http_error",
            detail,
        )
        .unwrap();

        let content = fs::read_to_string(&path1).unwrap();
        assert!(!content.contains("secret-password-123"));
        assert!(!content.contains("abc123456789"));
        assert!(!content.contains("eyJhbGciOiJIUzI1NiJ9"));
        assert!(!content.contains("pairing-fragment-test"));
        assert!(!content.contains("visitor-code-test"));
        assert!(!content.contains("pairing-form-test"));
        assert!(!content.contains("refresh-form-test"));
        assert!(content.contains("[REDACTED]"));

        let files: Vec<_> = fs::read_dir(&dir)
            .unwrap()
            .flatten()
            .filter(|e| e.file_name().to_string_lossy().ends_with(".jsonl"))
            .collect();
        assert_eq!(files.len(), 2, "Expected active file + rolled .001.jsonl");
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn builds_expected_diagnostic_headers() {
        let headers = default_headers("0.5.0", "shares list", "req-uuid-1");
        assert!(
            headers
                .get(USER_AGENT)
                .unwrap()
                .to_str()
                .unwrap()
                .starts_with("cairn-cli/0.5.0")
        );
        assert_eq!(headers.get("x-client-channel").unwrap(), "cli");
        assert_eq!(headers.get("x-client-version").unwrap(), "0.5.0");
        assert_eq!(headers.get("x-cli-command").unwrap(), "shares list");
        assert_eq!(headers.get("x-request-id").unwrap(), "req-uuid-1");
    }

    #[test]
    fn redacts_external_login_keys_without_overredacting_h_substrings() {
        assert!(is_sensitive_key("h"));
        assert!(is_sensitive_key("H"));
        assert!(!is_sensitive_key("hash"));
        assert!(!is_sensitive_key("host"));
        assert!(!is_sensitive_key("path"));
        assert!(!is_sensitive_key("handler"));
        assert!(is_sensitive_key("device_handle"));
        assert_eq!(sanitize_text("h=secret-val"), REDACTED);
        assert_eq!(sanitize_text("error h=secret-val"), REDACTED);
        assert_eq!(sanitize_text("\"h=secret-val\""), REDACTED);
        assert_eq!(sanitize_text("'h=secret-val'"), REDACTED);
        assert_eq!(sanitize_text("{h=secret-val}"), REDACTED);
        assert_eq!(
            sanitize_text("hash=abc path=/x host=y handler=z match_h=ok"),
            "hash=abc path=/x host=y handler=z match_h=ok"
        );

        for key in [
            "handle",
            "clientState",
            "client_state",
            "exchangeCode",
            "exchange_code",
            "codeVerifier",
            "code_verifier",
            "codeChallenge",
            "code_challenge",
            "pageToken",
            "page_token",
        ] {
            assert!(is_sensitive_key(key), "expected {key} to be sensitive");
        }

        let sanitized = sanitize_value(json!({
            "h": "secret-handle-value",
            "host": "cairn.example.com",
            "path": "/v1/auth/device-login/start",
            "client_state": "state-123",
            "codeVerifier": "verifier-456",
            "url": "https://cairn.example.com/v1/auth/oidc/device-authorize?h=abcdef",
            "msg": "exchangeCode=xyz&page_token=tok",
        }));
        assert_eq!(sanitized["h"], REDACTED);
        assert_eq!(sanitized["host"], "cairn.example.com");
        assert_eq!(sanitized["path"], "/v1/auth/device-login/start");
        assert_eq!(sanitized["client_state"], REDACTED);
        assert_eq!(sanitized["codeVerifier"], REDACTED);
        assert_eq!(sanitized["url"], REDACTED);
        assert_eq!(sanitized["msg"], REDACTED);
    }
}
