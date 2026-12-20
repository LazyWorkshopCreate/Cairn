//! Exercise multi-process refresh serialization and server URL fallback against isolated loopback servers.
#![cfg(windows)]

use std::{
    fs,
    io::{self, BufRead, BufReader, Read, Write},
    net::{TcpListener, TcpStream},
    path::PathBuf,
    process::{Command, Stdio},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicUsize, Ordering},
    },
    thread,
    time::{Duration, SystemTime, UNIX_EPOCH},
};

use keyring::Entry;
use serde_json::{Value, json};

// Keep the two fixtures from changing the same Windows credential store concurrently.
// The refresh fixture still runs its CLI child processes in parallel.
const INSTANCE_ID: &str = "34e29c6b-c7ed-42ce-84bf-e9b0cf6baa98";

static CREDENTIAL_STORE: Mutex<()> = Mutex::new(());

struct LocalCredential(Entry);
impl Drop for LocalCredential {
    fn drop(&mut self) {
        let _ = self.0.delete_credential();
    }
}

struct TempDir(PathBuf);
impl TempDir {
    fn new(prefix: &str) -> Self {
        let dir = std::env::temp_dir().join(format!(
            "{prefix}-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(&dir).unwrap();
        Self(dir)
    }
}
impl Drop for TempDir {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

fn read_http_request(stream: &mut TcpStream) -> (String, String, Vec<u8>) {
    stream
        .set_read_timeout(Some(Duration::from_secs(10)))
        .unwrap();
    let mut reader = BufReader::new(stream.try_clone().unwrap());
    let mut first = String::new();
    reader.read_line(&mut first).unwrap();
    let mut headers = String::new();
    let mut content_length = 0usize;
    loop {
        let mut line = String::new();
        reader.read_line(&mut line).unwrap();
        if line == "\r\n" || line.is_empty() {
            break;
        }
        if let Some((name, value)) = line.split_once(':')
            && name.eq_ignore_ascii_case("content-length")
        {
            content_length = value.trim().parse().unwrap_or(0);
        }
        headers.push_str(&line.to_ascii_lowercase());
    }
    let mut body = vec![0u8; content_length];
    if content_length > 0 {
        reader.read_exact(&mut body).unwrap();
    }
    (first, headers, body)
}

fn answer_config(stream: &mut TcpStream, headers: &str) {
    assert!(!headers.contains("authorization:"));
    let reply = json!({"instanceId": INSTANCE_ID}).to_string();
    write!(
        stream,
        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{reply}",
        reply.len()
    ).unwrap();
}

#[test]
fn concurrent_cli_processes_single_flight_refresh_without_replay_revocation() {
    let _credential_store = CREDENTIAL_STORE.lock().unwrap_or_else(|e| e.into_inner());
    let temp = TempDir::new("cairn-cli-mp-refresh");
    let config_dir = temp.0.join("cfg");
    fs::create_dir_all(&config_dir).unwrap();

    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let server = format!("http://{}/", listener.local_addr().unwrap());

    let credential = LocalCredential(Entry::new("cairn-cli", &server).unwrap());
    let expired = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_secs()
        .saturating_sub(10);
    credential
        .0
        .set_password(
            &json!({
                "access_token": "stale-access",
                "refresh_token": "old-refresh-90d",
                "expires_at": expired,
                "instance_id": INSTANCE_ID
            })
            .to_string(),
        )
        .unwrap();

    let refresh_calls = Arc::new(AtomicUsize::new(0));
    let me_calls = Arc::new(AtomicUsize::new(0));
    let done = Arc::new(AtomicBool::new(false));

    let refresh_counter = Arc::clone(&refresh_calls);
    let me_counter = Arc::clone(&me_calls);
    let done_flag = Arc::clone(&done);
    let server_thread = thread::spawn(move || {
        let mut handlers = Vec::new();
        while !done_flag.load(Ordering::SeqCst) {
            match listener.accept() {
                Ok((mut stream, _)) => {
                    let refresh_counter = Arc::clone(&refresh_counter);
                    let me_counter = Arc::clone(&me_counter);
                    handlers.push(thread::spawn(move || {
                        stream.set_nonblocking(false).unwrap();
                        let (first, headers, body) = read_http_request(&mut stream);
                        if first.starts_with("GET /v1/auth/config ") {
                            answer_config(&mut stream, &headers);
                        } else if first.starts_with("POST /connect/token ") {
                            let form = String::from_utf8_lossy(&body);
                            let seq = refresh_counter.fetch_add(1, Ordering::SeqCst);
                            if seq == 0 && form.contains("refresh_token=old-refresh-90d") {
                                thread::sleep(Duration::from_millis(150));
                                let reply = r#"{"access_token":"fresh-access-6h","refresh_token":"rotated-refresh-90d","expires_in":21600}"#;
                                let resp = format!(
                                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{reply}",
                                    reply.len()
                                );
                                stream.write_all(resp.as_bytes()).unwrap();
                            } else {
                                let err = r#"{"error":"invalid_grant"}"#;
                                let resp = format!(
                                    "HTTP/1.1 400 Bad Request\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{err}",
                                    err.len()
                                );
                                stream.write_all(resp.as_bytes()).unwrap();
                            }
                        } else if first.starts_with("GET /v1/auth/me ")
                            && headers.contains("authorization: bearer fresh-access-6h\r\n")
                        {
                            me_counter.fetch_add(1, Ordering::SeqCst);
                            let reply = r#"{"id":"u-1","displayName":"Test User"}"#;
                            let resp = format!(
                                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{reply}",
                                reply.len()
                            );
                            stream.write_all(resp.as_bytes()).unwrap();
                        } else {
                            let err = r#"{"error":"invalid_token"}"#;
                            let resp = format!(
                                "HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{err}",
                                err.len()
                            );
                            stream.write_all(resp.as_bytes()).unwrap();
                        }
                    }));
                }
                Err(err) if err.kind() == io::ErrorKind::WouldBlock => {
                    thread::sleep(Duration::from_millis(10));
                }
                Err(err) => panic!("accept failed: {err}"),
            }
        }
        for handle in handlers {
            handle.join().unwrap();
        }
    });

    let mut children = Vec::new();
    for index in 0..3 {
        // Separate configuration directories still use one Windows credential lock.
        let config_dir = config_dir.join(index.to_string());
        let child = Command::new(env!("CARGO_BIN_EXE_cairn"))
            .args(["--server", &server, "auth", "status"])
            .env("CAIRN_CONFIG_DIR", &config_dir)
            .env("CAIRN_NO_UPDATE_CHECK", "1")
            .env("CAIRN_CLI_DIAGNOSTICS", "0")
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .unwrap();
        children.push(child);
    }

    let outputs: Vec<_> = children
        .into_iter()
        .map(|child| child.wait_with_output().unwrap())
        .collect();
    done.store(true, Ordering::SeqCst);
    server_thread.join().unwrap();

    for output in &outputs {
        assert!(
            output.status.success(),
            "stdout={}, stderr={}",
            String::from_utf8_lossy(&output.stdout),
            String::from_utf8_lossy(&output.stderr)
        );
        let parsed: Value = serde_json::from_slice(&output.stdout).unwrap();
        assert_eq!(parsed["id"], "u-1");
    }
    assert_eq!(refresh_calls.load(Ordering::SeqCst), 1);
    assert_eq!(me_calls.load(Ordering::SeqCst), 3);

    let stored: Value = serde_json::from_str(&credential.0.get_password().unwrap()).unwrap();
    assert_eq!(stored["access_token"], "fresh-access-6h");
    assert_eq!(stored["refresh_token"], "rotated-refresh-90d");
    assert_eq!(stored["instance_id"], INSTANCE_ID);
}

#[test]
fn unset_or_blank_cairn_url_falls_back_to_saved_config_and_reports_local_fallback() {
    let _credential_store = CREDENTIAL_STORE.lock().unwrap_or_else(|e| e.into_inner());
    let temp = TempDir::new("cairn-cli-server-fallback");
    let config_dir = temp.0.join("cfg");
    fs::create_dir_all(&config_dir).unwrap();

    // (a) With no CAIRN_URL and empty config dir, CLI falls back to 127.0.0.1:18760 and gives an actionable hint.
    let default_entry = Entry::new("cairn-cli", "http://127.0.0.1:18760/").unwrap();
    if matches!(default_entry.get_password(), Err(keyring::Error::NoEntry)) {
        let output = Command::new(env!("CARGO_BIN_EXE_cairn"))
            .args(["auth", "status"])
            .env_remove("CAIRN_URL")
            .env("CAIRN_CONFIG_DIR", &config_dir)
            .env("CAIRN_NO_UPDATE_CHECK", "1")
            .env("CAIRN_CLI_DIAGNOSTICS", "0")
            .output()
            .unwrap();
        assert!(!output.status.success());
        let stderr = String::from_utf8_lossy(&output.stderr);
        assert!(stderr.contains("尚未授权"), "stderr={stderr}");
        assert!(
            stderr.contains("http://127.0.0.1:18760/"),
            "stderr={stderr}"
        );
        assert!(stderr.contains("CAIRN_URL"), "stderr={stderr}");
    }

    // (b) With config.json containing defaultServer, both unset and blank CAIRN_URL use saved config.
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let server = format!("http://{}/", listener.local_addr().unwrap());
    let credential = LocalCredential(Entry::new("cairn-cli", &server).unwrap());
    let valid_until = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_secs()
        + 3600;
    credential
        .0
        .set_password(
            &json!({
                "access_token": "saved-server-token",
                "refresh_token": "saved-server-refresh",
                "expires_at": valid_until,
                "instance_id": INSTANCE_ID
            })
            .to_string(),
        )
        .unwrap();

    fs::write(
        config_dir.join("config.json"),
        serde_json::to_string_pretty(&json!({ "defaultServer": server })).unwrap(),
    )
    .unwrap();

    let server_thread = thread::spawn(move || {
        for _ in 0..2 {
            let (mut config, _) = listener.accept().unwrap();
            let (first, headers, _) = read_http_request(&mut config);
            assert!(first.starts_with("GET /v1/auth/config "));
            answer_config(&mut config, &headers);
            let (mut stream, _) = listener.accept().unwrap();
            let (first, headers, _) = read_http_request(&mut stream);
            assert!(first.starts_with("GET /v1/auth/me "));
            assert!(headers.contains("authorization: bearer saved-server-token\r\n"));
            let reply = r#"{"id":"saved-user"}"#;
            let resp = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{reply}",
                reply.len()
            );
            stream.write_all(resp.as_bytes()).unwrap();
        }
    });

    let unset_out = Command::new(env!("CARGO_BIN_EXE_cairn"))
        .args(["auth", "status"])
        .env_remove("CAIRN_URL")
        .env("CAIRN_CONFIG_DIR", &config_dir)
        .env("CAIRN_NO_UPDATE_CHECK", "1")
        .env("CAIRN_CLI_DIAGNOSTICS", "0")
        .output()
        .unwrap();
    assert!(
        unset_out.status.success(),
        "{}",
        String::from_utf8_lossy(&unset_out.stderr)
    );
    let parsed_unset: Value = serde_json::from_slice(&unset_out.stdout).unwrap();
    assert_eq!(parsed_unset["id"], "saved-user");

    let blank_out = Command::new(env!("CARGO_BIN_EXE_cairn"))
        .args(["auth", "status"])
        .env("CAIRN_URL", "")
        .env("CAIRN_CONFIG_DIR", &config_dir)
        .env("CAIRN_NO_UPDATE_CHECK", "1")
        .env("CAIRN_CLI_DIAGNOSTICS", "0")
        .output()
        .unwrap();
    assert!(
        blank_out.status.success(),
        "{}",
        String::from_utf8_lossy(&blank_out.stderr)
    );
    let parsed_blank: Value = serde_json::from_slice(&blank_out.stdout).unwrap();
    assert_eq!(parsed_blank["id"], "saved-user");

    server_thread.join().unwrap();
}
