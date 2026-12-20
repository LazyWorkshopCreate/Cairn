use std::{fs, net::TcpListener, process::Command};

#[test]
fn generic_request_requires_memory_only_stdin_for_visitor_codes() {
    let fixture = tempfile::tempdir().unwrap();
    let file = fixture.path().join("body.json");
    fs::write(&file, r#"{"\u0041ccessCode":null}"#).unwrap();
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let server = format!("http://{}", listener.local_addr().unwrap());
    let id = "34e29c6b-c7ed-42ce-84bf-e9b0cf6baa98";
    let routes = [
        ("POST", format!("/v1/workspaces/{id}/shares")),
        (
            "POST",
            format!("/v1/workspaces/{id}/files/nodes/{id}/shares"),
        ),
        ("PUT", format!("/v1/shares/{id}/state")),
        ("POST", format!("/v1/sites/{id}/PUBLIC%2dLINKS/?flag=1")),
        ("PUT", format!("/v1/sites/{id}/sharing")),
    ];

    for (method, route) in routes {
        for (argument, source) in [
            ("--body-file", file.as_os_str()),
            ("--body-file-raw", file.as_os_str()),
            ("--body-file-raw", "-".as_ref()),
        ] {
            let output = Command::new(env!("CARGO_BIN_EXE_cairn"))
                .args(["--server", &server, "request", method, &route, argument])
                .arg(source)
                .env("CAIRN_CONFIG_DIR", fixture.path())
                .env("CAIRN_NO_UPDATE_CHECK", "1")
                .env("CAIRN_CLI_DIAGNOSTICS", "0")
                .output()
                .unwrap();
            assert!(!output.status.success());
            assert!(
                String::from_utf8_lossy(&output.stderr).contains("--access-code-stdin"),
                "{method} {route} {argument} should report the visitor-code input restriction"
            );
        }
    }
    assert_eq!(
        listener.accept().unwrap_err().kind(),
        std::io::ErrorKind::WouldBlock
    );
}
