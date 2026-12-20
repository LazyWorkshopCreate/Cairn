use std::{
    io::{Read, Write},
    net::TcpListener,
    sync::{Arc, Mutex},
    thread,
    time::Duration,
};

/// 测试用的极简 HTTP/1.1 服务器：每个连接读一个完整请求，按闭包返回响应。
/// 避免引入额外 mock crate，也方便精确计数某一类请求（刷新单飞、429 退避）。
pub struct MockServer {
    pub origin: String,
    requests: Arc<Mutex<Vec<String>>>,
}

impl MockServer {
    pub fn spawn<F>(handler: F) -> Self
    where
        F: Fn(&str) -> (u16, String, Vec<(String, String)>) + Send + Sync + 'static,
    {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let origin = format!("http://{}/", listener.local_addr().unwrap());
        let requests = Arc::new(Mutex::new(Vec::new()));
        let recorded = Arc::clone(&requests);
        let handler = Arc::new(handler);
        thread::spawn(move || {
            for stream in listener.incoming() {
                let mut socket = match stream {
                    Ok(socket) => socket,
                    Err(_) => break,
                };
                let _ = socket.set_read_timeout(Some(Duration::from_secs(5)));
                let mut buffer = Vec::new();
                let mut chunk = [0u8; 8192];
                loop {
                    let size = socket.read(&mut chunk).unwrap_or(0);
                    if size == 0 {
                        break;
                    }
                    buffer.extend_from_slice(&chunk[..size]);
                    let text = String::from_utf8_lossy(&buffer);
                    if let Some(header_end) = text.find("\r\n\r\n") {
                        let header = &text[..header_end];
                        let length = header
                            .lines()
                            .find_map(|line| {
                                line.to_ascii_lowercase()
                                    .strip_prefix("content-length:")
                                    .and_then(|value| value.trim().parse::<usize>().ok())
                            })
                            .unwrap_or(0);
                        if buffer.len() >= header_end + 4 + length {
                            break;
                        }
                    }
                }
                let request = String::from_utf8_lossy(&buffer).to_string();
                recorded.lock().unwrap().push(request.clone());
                let (status, body, headers) = handler(&request);
                let mut response = format!(
                    "HTTP/1.1 {status} OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n",
                    body.len()
                );
                for (name, value) in headers {
                    response.push_str(&format!("{name}: {value}\r\n"));
                }
                response.push_str("\r\n");
                response.push_str(&body);
                let _ = socket.write_all(response.as_bytes());
                let _ = socket.flush();
            }
        });
        Self { origin, requests }
    }

    pub fn count(&self, needle: &str) -> usize {
        self.requests
            .lock()
            .unwrap()
            .iter()
            .filter(|request| request.contains(needle))
            .count()
    }

    pub fn all(&self) -> Vec<String> {
        self.requests.lock().unwrap().clone()
    }
}
