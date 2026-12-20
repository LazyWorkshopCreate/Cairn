#![cfg(windows)]

use std::{
    io::{BufRead, BufReader, Read, Write},
    net::{TcpListener, TcpStream},
    process::{Command, Output, Stdio},
    time::{Duration, SystemTime, UNIX_EPOCH},
};

use keyring::Entry;
use serde_json::{Value, json};

const INSTANCE_ID: &str = "34e29c6b-c7ed-42ce-84bf-e9b0cf6baa98";

struct LocalCredential(Entry);
impl Drop for LocalCredential {
    fn drop(&mut self) {
        let _ = self.0.delete_credential();
    }
}

fn command(server: &str) -> Command {
    let mut command = Command::new(env!("CARGO_BIN_EXE_cairn"));
    command
        .args(["--server", server])
        .env("CAIRN_NO_UPDATE_CHECK", "1");
    command
}

fn read_request(listener: &TcpListener) -> (TcpStream, String, Vec<u8>) {
    loop {
        let (stream, headers, body) = accept_request(listener);
        if !headers.starts_with("get /v1/auth/config ") {
            return (stream, headers, body);
        }
        assert!(!headers.contains("authorization:"));
        respond(
            stream,
            "200 OK",
            &json!({"instanceId": INSTANCE_ID}).to_string(),
        );
    }
}

fn accept_request(listener: &TcpListener) -> (TcpStream, String, Vec<u8>) {
    let (stream, _) = listener.accept().unwrap();
    stream
        .set_read_timeout(Some(Duration::from_secs(10)))
        .unwrap();
    let mut reader = BufReader::new(&stream);
    let mut headers = String::new();
    loop {
        let mut line = String::new();
        assert_ne!(reader.read_line(&mut line).unwrap(), 0);
        if line == "\r\n" {
            break;
        }
        headers.push_str(&line);
    }
    let length = headers
        .lines()
        .find_map(|line| {
            let (name, value) = line.split_once(':')?;
            name.eq_ignore_ascii_case("content-length")
                .then(|| value.trim().parse().unwrap())
        })
        .unwrap_or(0);
    let mut body = vec![0; length];
    reader.read_exact(&mut body).unwrap();
    (stream, headers.to_ascii_lowercase(), body)
}

fn respond(mut stream: TcpStream, status: &str, body: &str) {
    write!(stream, "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nETag: \"test\"\r\nLink: </v1/example>\r\nConnection: close\r\n\r\n{body}", body.len()).unwrap();
}

fn successful_json(output: Output) -> Value {
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    serde_json::from_slice(&output.stdout).unwrap()
}

#[test]
fn agent_rule_template_update_sends_full_body_with_original_if_match() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let server = format!("http://{}/", listener.local_addr().unwrap());
    let credential = LocalCredential(Entry::new("cairn-cli", &server).unwrap());
    let expires_at = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_secs()
        + 3600;
    credential
        .0
        .set_password(
            &json!({
                "access_token": "template-test",
                "refresh_token": "template-test-refresh",
                "expires_at": expires_at,
                "instance_id": INSTANCE_ID
            })
            .to_string(),
        )
        .unwrap();
    let id = "11111111-1111-4111-8111-111111111111";
    let observed = format!("\"art-{id}-1\"");
    let canonical = {
        let original = observed.clone();
        std::thread::spawn(move || {
            let path = format!("/v1/agent-rule-templates/{id}");
            let (stream, headers, _) = read_request(&listener);
            assert!(headers.starts_with(&format!("get {path} http/1.1\r\n")));
            respond(
                stream,
                "200 OK",
                &json!({
                    "id": id, "isBuiltIn": false, "resourceKind": "site", "category": "发布",
                    "name": "原名", "description": "适用场景", "content": "原正文 👩‍💻",
                    "sortOrder": 0, "isEnabled": true, "etag": original, "version": 1
                })
                .to_string(),
            );
            let (stream, headers, bytes) = read_request(&listener);
            assert!(headers.starts_with(&format!("put {path} http/1.1\r\n")));
            assert!(headers.contains(&format!("if-match: {original}\r\n")));
            assert_eq!(
                serde_json::from_slice::<Value>(&bytes).unwrap(),
                json!({
                    "resourceKind": "site", "category": "发布", "name": "改名",
                    "description": "适用场景", "content": "原正文 👩‍💻", "sortOrder": 0, "isEnabled": false
                })
            );
            respond(
                stream,
                "412 Precondition Failed",
                &json!({
                    "error": "version_conflict",
                    "currentVersion": 2,
                    "currentEtag": format!("\"art-{id}-2\"")
                })
                .to_string(),
            );
            let (stream, headers, _) = read_request(&listener);
            assert!(headers.starts_with(&format!("get {path} http/1.1\r\n")));
            respond(stream, "200 OK", &json!({
                "resourceKind": "site", "category": "发布", "name": "刚更新",
                "description": "最新适用场景", "content": "最新正文",
                "sortOrder": 2, "isEnabled": true, "etag": format!("\"art-{id}-2\""), "version": 2
            }).to_string());
        })
    };
    let output = command(&server)
        .args([
            "agent-rules",
            "templates",
            "update",
            id,
            "--if-match",
            &observed,
            "--name",
            "改名",
            "--enabled",
            "false",
        ])
        .output()
        .unwrap();
    assert!(!output.status.success());
    assert!(output.stdout.is_empty());
    let error = String::from_utf8(output.stderr).unwrap();
    assert!(error.contains("412") && error.contains("currentEtag") && error.contains("ETag"));
    let mismatch = command(&server)
        .args([
            "agent-rules",
            "templates",
            "update",
            id,
            "--if-match",
            &observed,
            "--name",
            "无须提交",
        ])
        .output()
        .unwrap();
    canonical.join().unwrap();
    assert!(!mismatch.status.success());
    assert!(mismatch.stdout.is_empty());
    let error: Value = serde_json::from_slice(&mismatch.stderr).unwrap();
    assert_eq!(error["status"], 412);
    assert_eq!(error["currentEtag"], format!("\"art-{id}-2\""));
}

#[test]
fn request_streams_file_and_replays_binary_stdin_after_unauthorized() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let server = format!("http://{}/", listener.local_addr().unwrap());
    let credential = LocalCredential(Entry::new("cairn-cli", &server).unwrap());
    let expiry = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_secs()
        + 3600;
    credential.0.set_password(&json!({"access_token":"expired-server-side","refresh_token":"old-refresh","expires_at":expiry,"instance_id":INSTANCE_ID}).to_string()).unwrap();

    let bytes = [0x89, b'P', b'N', b'G', 0x00, 0xff, b'\r', b'\n'];
    let thread = std::thread::spawn(move || {
        for (token, status, reply) in [
            (
                "expired-server-side",
                "401 Unauthorized",
                r#"{"error":"invalid_token"}"#,
            ),
            (
                "fresh-access",
                "201 Created",
                r#"{"attachmentId":"from-stdin"}"#,
            ),
        ] {
            if token == "fresh-access" {
                let (stream, headers, _) = read_request(&listener);
                assert!(headers.starts_with("post /connect/token http/1.1\r\n"));
                respond(
                    stream,
                    "200 OK",
                    r#"{"access_token":"fresh-access","refresh_token":"new-refresh","expires_in":3600}"#,
                );
            }
            let (stream, headers, body) = read_request(&listener);
            assert!(
                headers.starts_with(
                    "post /v1/projects/p/tasks/attachments?filename=x.png http/1.1\r\n"
                )
            );
            assert!(headers.contains(&format!("authorization: bearer {token}\r\n")));
            assert!(headers.contains("content-type: image/png\r\n"));
            assert!(headers.contains("if-match: \"v1\"\r\n"));
            assert!(headers.contains("if-none-match: \"v2\"\r\n"));
            assert_eq!(body, bytes);
            respond(stream, status, reply);
        }
        let (stream, headers, body) = read_request(&listener);
        assert!(headers.starts_with("put /v1/raw http/1.1\r\n"));
        assert!(headers.contains("content-type: application/octet-stream\r\n"));
        assert_eq!(body, bytes);
        respond(stream, "200 OK", r#"{"ok":true}"#);
    });

    let mut stdin_command = command(&server)
        .args([
            "request",
            "post",
            "/v1/projects/p/tasks/attachments?fileName=x.png",
            "--body-file-raw",
            "-",
            "--content-type",
            "image/png",
            "--if-match",
            "\"v1\"",
            "--if-none-match",
            "\"v2\"",
            "--response-meta",
        ])
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .unwrap();
    stdin_command
        .stdin
        .take()
        .unwrap()
        .write_all(&bytes)
        .unwrap();
    let output = stdin_command.wait_with_output().unwrap();
    let meta: Value = serde_json::from_slice(&output.stderr).unwrap();
    assert_eq!(
        meta,
        json!({
            "status": 201,
            "etag": "\"test\"",
            "link": "</v1/example>",
            "contentType": "application/json",
            "contentLength": 29,
            "contentDisposition": null
        })
    );
    assert_eq!(successful_json(output)["attachmentId"], "from-stdin");

    let mut file = tempfile::NamedTempFile::new().unwrap();
    file.write_all(&bytes).unwrap();
    let output = command(&server)
        .args(["request", "put", "/v1/raw", "--body-file-raw"])
        .arg(file.path())
        .output()
        .unwrap();
    assert_eq!(successful_json(output)["ok"], true);
    thread.join().unwrap();
}

#[test]
fn request_rejects_conflicting_bodies_and_content_type_without_raw_input() {
    for (arguments, error) in [
        (
            vec![
                "--body-file",
                "existing.json",
                "--body-file-raw",
                "data.bin",
            ],
            "cannot be used with",
        ),
        (vec!["--content-type", "image/png"], "--body-file-raw"),
    ] {
        let output = command("http://127.0.0.1:1/")
            .args(["request", "post", "/v1/raw"])
            .args(arguments)
            .output()
            .unwrap();
        assert_eq!(output.status.code(), Some(2));
        assert!(String::from_utf8_lossy(&output.stderr).contains(error));
    }
}

#[test]
fn task_attachment_commands_use_the_staging_and_content_routes() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let server = format!("http://{}/", listener.local_addr().unwrap());
    let credential = LocalCredential(Entry::new("cairn-cli", &server).unwrap());
    let expiry = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_secs()
        + 3600;
    credential
        .0
        .set_password(
            &json!({"access_token":"test-access","refresh_token":"unused","expires_at":expiry,"instance_id":INSTANCE_ID})
                .to_string(),
        )
        .unwrap();

    let project = "18f332ef-492d-4a11-9ab4-7e961f40db63";
    let attachment = "7dbf937c-797d-4691-9871-bd85f27143a2";
    let route = format!("/v1/projects/{project}/tasks/attachments");
    let bytes = b"%PDF-1.7\r\nraw\x00\xff";
    let thread = std::thread::spawn(move || {
        let (stream, headers, body) = read_request(&listener);
        assert!(headers.starts_with(&format!(
            "post {route}?filename=%e6%94%af%e6%8c%81+%26%23%3f.pdf http/1.1\r\n"
        )));
        assert!(headers.contains("content-type: application/pdf\r\n"));
        assert!(headers.contains("authorization: bearer test-access\r\n"));
        assert_eq!(body, bytes);
        respond(stream, "201 Created", &json!({"attachmentId":attachment,"previewable":false,"contentPath":format!("{route}/{attachment}/content")}).to_string());

        for extra_bytes in [0, 1] {
            let (mut stream, headers, _) = read_request(&listener);
            assert!(headers.starts_with(&format!(
                "get {route}/{attachment}/content?download=true http/1.1\r\n"
            )));
            write!(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", bytes.len() + extra_bytes).unwrap();
            stream.write_all(bytes).unwrap();
        }

        let (mut stream, headers, _) = read_request(&listener);
        assert!(headers.starts_with(&format!("delete {route}/{attachment} http/1.1\r\n")));
        stream
            .write_all(b"HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n")
            .unwrap();
    });

    let directory = tempfile::tempdir().unwrap();
    let source = directory.path().join("source.bin");
    let destination = directory.path().join("destination.pdf");
    std::fs::write(&source, bytes).unwrap();
    let output = command(&server)
        .args([
            "task-attachment",
            "upload",
            "--project",
            project,
            "--name",
            "支持 &#?.pdf",
            "--file",
        ])
        .arg(&source)
        .output()
        .unwrap();
    assert_eq!(successful_json(output)["attachmentId"], attachment);

    std::fs::write(&destination, b"old destination").unwrap();
    let download = || {
        command(&server)
            .args([
                "task-attachment",
                "download",
                "--project",
                project,
                "--attachment",
                attachment,
                "--output",
            ])
            .arg(&destination)
            .output()
            .unwrap()
    };
    let complete = download();
    assert!(
        complete.status.success(),
        "{}",
        String::from_utf8_lossy(&complete.stderr)
    );
    assert_eq!(std::fs::read(&destination).unwrap(), bytes);
    assert!(!download().status.success());
    assert_eq!(std::fs::read(&destination).unwrap(), bytes);
    assert_eq!(std::fs::read_dir(directory.path()).unwrap().count(), 2);

    let result = command(&server)
        .args([
            "task-attachment",
            "delete",
            "--project",
            project,
            "--attachment",
            attachment,
        ])
        .output()
        .unwrap();
    assert!(result.status.success());
    assert!(result.stdout.is_empty());
    thread.join().unwrap();
}
