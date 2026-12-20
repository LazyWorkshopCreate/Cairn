//! Exercise the shipped command and Windows credential store against an isolated loopback service.
#![cfg(windows)]

use std::{
    io::{BufRead, BufReader, Read, Write},
    net::TcpListener,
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

struct Reply {
    method: &'static str,
    path: &'static str,
    tag: Option<&'static str>,
    request: Option<Value>,
    status: &'static str,
    headers: &'static str,
    body: Value,
}

fn invoke(
    server: &str,
    method: &str,
    path: &str,
    tag: Option<&str>,
    body: Option<&Value>,
) -> Output {
    let mut cmd = Command::new(env!("CARGO_BIN_EXE_cairn"));
    cmd.args([
        "--server",
        server,
        "request",
        method,
        path,
        "--response-meta",
    ])
    .stdin(Stdio::piped())
    .stdout(Stdio::piped())
    .stderr(Stdio::piped());
    if let Some(etag) = tag {
        cmd.args(["--if-match", etag]);
    }
    if body.is_some() {
        cmd.args(["--body-file", "-"]);
    }
    let mut process = cmd.spawn().unwrap();
    if let Some(document) = body {
        process
            .stdin
            .take()
            .unwrap()
            .write_all(&serde_json::to_vec(document).unwrap())
            .unwrap();
    }
    process.wait_with_output().unwrap()
}

#[test]
fn cli_json_stdout_error_and_metadata_cover_task_and_report_commands() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let server = format!("http://{}/", listener.local_addr().unwrap());
    let credential = LocalCredential(Entry::new("cairn-cli", &server).unwrap());
    assert!(matches!(
        credential.0.get_password(),
        Err(keyring::Error::NoEntry)
    ));
    let expires = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_secs()
        + 3600;
    credential.0.set_password(&json!({"access_token":"local-test-access","refresh_token":"local-test-refresh","expires_at":expires,"instance_id":INSTANCE_ID}).to_string()).unwrap();

    let collection = "/v1/projects/18f332ef-492d-4a11-9ab4-7e961f40db63/tasks";
    let state = "/v1/projects/18f332ef-492d-4a11-9ab4-7e961f40db63/tasks/7dbf937c-797d-4691-9871-bd85f27143a2/state";
    let report = "/v1/projects/all/analytics/reports/41d18e75-87f1-4ab7-8f4e-a09e39f17c5a";
    let delete = "/v1/projects/all/analytics/reports/41d18e75-87f1-4ab7-8f4e-a09e39f17c5a?clientRequestId=556f3e43-a51b-4b02-8159-3443dbcb99a1";
    let create = json!({"clientRequestId":"db0a5c10-f6bd-47b0-b84e-cf71468114dc","title":"Meeting follow-up","dueDate":"2026-11-20"});
    let edit = json!({"clientRequestId":"50b6b66b-76dd-4677-abf2-91764463e45c","kind":"transition","to":"done"});
    let invalid = json!({"clientRequestId":"186f5521-daf2-4c49-bb53-976334803ceb","kind":"edit","fields":{"dueDate":"bad"}});
    let rename = json!({"clientRequestId":"1cc80acc-ca32-4af2-aff0-87d6527e23ad","name":"Updated","spec":{}});
    let route = [
        Reply {
            method: "POST",
            path: collection,
            tag: None,
            request: Some(create.clone()),
            status: "201 Created",
            headers: "",
            body: json!({"etag":"\"t1\""}),
        },
        Reply {
            method: "PATCH",
            path: state,
            tag: Some("\"t1\""),
            request: Some(edit.clone()),
            status: "412 Precondition Failed",
            headers: "",
            body: json!({"error":"version_conflict","field":"ifMatch","message":"Reload before retrying."}),
        },
        Reply {
            method: "GET",
            path: state,
            tag: None,
            request: None,
            status: "200 OK",
            headers: "ETag: \"t2\"\r\n",
            body: json!({"version":2}),
        },
        Reply {
            method: "PATCH",
            path: state,
            tag: Some("\"t2\""),
            request: Some(edit.clone()),
            status: "200 OK",
            headers: "",
            body: json!({"appliedVersion":3}),
        },
        Reply {
            method: "PATCH",
            path: state,
            tag: Some("\"t3\""),
            request: Some(invalid.clone()),
            status: "422 Unprocessable Entity",
            headers: "",
            body: json!({"error":"invalid_date","field":"dueDate","details":{"allowed":"YYYY-MM-DD","access_token":"dummy-sensitive-value"},"message":"Invalid\ndate."}),
        },
        Reply {
            method: "GET",
            path: report,
            tag: None,
            request: None,
            status: "200 OK",
            headers: "ETag: \"r1\"\r\nLink: </tasks/all/analytics/reports/example>; rel=\"alternate\"\r\n",
            body: json!({"name":"Original"}),
        },
        Reply {
            method: "PUT",
            path: report,
            tag: Some("\"r1\""),
            request: Some(rename.clone()),
            status: "200 OK",
            headers: "ETag: \"r2\"\r\n",
            body: json!({"appliedVersion":2}),
        },
        Reply {
            method: "DELETE",
            path: delete,
            tag: Some("\"r2\""),
            request: None,
            status: "204 No Content",
            headers: "",
            body: Value::Null,
        },
    ];
    let mock = std::thread::spawn(move || {
        let mut route = route.into_iter().peekable();
        while route.peek().is_some() {
            let (mut socket, _) = listener.accept().unwrap();
            socket
                .set_read_timeout(Some(Duration::from_secs(15)))
                .unwrap();
            let mut reader = BufReader::new(socket.try_clone().unwrap());
            let mut first = String::new();
            reader.read_line(&mut first).unwrap();
            let mut length = 0;
            let mut tag = None;
            let mut authorized = false;
            loop {
                let mut line = String::new();
                reader.read_line(&mut line).unwrap();
                if line == "\r\n" {
                    break;
                }
                let (name, value) = line.split_once(':').unwrap();
                match name.to_ascii_lowercase().as_str() {
                    "content-length" => length = value.trim().parse().unwrap(),
                    "if-match" => tag = Some(value.trim().to_string()),
                    "authorization" => authorized = value.trim() == "Bearer local-test-access",
                    _ => {}
                }
            }
            if first.starts_with("GET /v1/auth/config ") {
                assert!(!authorized);
                let body = json!({"instanceId": INSTANCE_ID}).to_string();
                write!(socket, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}", body.len()).unwrap();
                continue;
            }
            let reply = route.next().unwrap();
            assert_eq!(
                first,
                format!("{} {} HTTP/1.1\r\n", reply.method, reply.path)
            );
            assert!(authorized);
            assert_eq!(tag.as_deref(), reply.tag);
            let mut data = vec![0; length];
            reader.read_exact(&mut data).unwrap();
            assert_eq!(
                if data.is_empty() {
                    None
                } else {
                    Some(serde_json::from_slice::<Value>(&data).unwrap())
                },
                reply.request
            );
            let body = if reply.body.is_null() {
                String::new()
            } else {
                reply.body.to_string()
            };
            write!(socket,"HTTP/1.1 {}\r\nContent-Type: application/json\r\n{}Content-Length: {}\r\nConnection: close\r\n\r\n{body}",
                reply.status, reply.headers, body.len()).unwrap();
        }
    });

    let success = |output: Output, status| {
        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
        let metadata: Value = serde_json::from_slice(&output.stderr).unwrap();
        assert_eq!(metadata["status"], status);
        let body = if output.stdout.is_empty() {
            Value::Null
        } else {
            serde_json::from_slice(&output.stdout).unwrap()
        };
        (metadata, body)
    };
    let error = |output: Output, status| {
        assert!(!output.status.success());
        assert!(output.stdout.is_empty());
        let text = String::from_utf8(output.stderr).unwrap();
        assert_eq!(text.lines().count(), 1);
        assert!(!text.contains("dummy-sensitive-value"));
        let error: Value = serde_json::from_str(&text).unwrap();
        assert_eq!(error["status"], status);
        error
    };
    let (_, created) = success(
        invoke(&server, "POST", collection, None, Some(&create)),
        201,
    );
    let tag = created["etag"].as_str().unwrap();
    assert_eq!(
        error(invoke(&server, "PATCH", state, Some(tag), Some(&edit)), 412)["error"],
        "version_conflict"
    );
    let (read, _) = success(invoke(&server, "GET", state, None, None), 200);
    success(
        invoke(&server, "PATCH", state, read["etag"].as_str(), Some(&edit)),
        200,
    );
    let bad = error(
        invoke(&server, "PATCH", state, Some("\"t3\""), Some(&invalid)),
        422,
    );
    assert_eq!(bad["field"], "dueDate");
    assert_eq!(bad["details"]["allowed"], "YYYY-MM-DD");
    let (definition, _) = success(invoke(&server, "GET", report, None, None), 200);
    assert!(definition["link"].as_str().unwrap().contains("alternate"));
    let (updated, _) = success(
        invoke(
            &server,
            "PUT",
            report,
            definition["etag"].as_str(),
            Some(&rename),
        ),
        200,
    );
    assert!(
        success(
            invoke(&server, "DELETE", delete, updated["etag"].as_str(), None),
            204
        )
        .1
        .is_null()
    );
    mock.join().unwrap();
}
