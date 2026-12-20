use std::{
    io,
    path::{Path, PathBuf},
    pin::Pin,
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering},
    },
    task::{Context, Poll},
    time::Duration,
};

use reqwest::{Body, Client, RequestBuilder, Response, StatusCode};
use tokio::io::{AsyncRead, AsyncWriteExt, ReadBuf};
use tokio::time::Instant;
use tokio_util::io::ReaderStream;

use crate::{Result, diagnostics, failure};

/// Destination of a streamed response body: a local file (written atomically) or stdout.
pub(crate) enum OutputTarget {
    Stdout,
    File(PathBuf),
}

impl OutputTarget {
    /// `-` streams to stdout; every other value is an atomic local file write.
    pub(crate) fn from_path(path: &Path) -> Self {
        if path.as_os_str() == "-" {
            Self::Stdout
        } else {
            Self::File(path.to_path_buf())
        }
    }
}

/// Download client: bounded connect/read-idle timeouts without an overall request deadline.
pub(crate) fn build_stream_client(command_label: &str, request_id: &str) -> Result<Client> {
    Ok(crate::transport::client_builder()
        .connect_timeout(Duration::from_secs(15))
        .read_timeout(Duration::from_secs(60))
        .default_headers(diagnostics::default_headers(
            crate::CLI_VERSION,
            command_label,
            request_id,
        ))
        .build()?)
}

/// Upload client: no transport-wide read timeout, because reqwest starts it before response
/// headers and would kill a healthy multi-minute upload. Uploads guard stalls and post-EOF waits
/// explicitly through [`upload_body`] and [`send_upload_request`].
pub(crate) fn build_upload_client(command_label: &str, request_id: &str) -> Result<Client> {
    Ok(crate::transport::client_builder()
        .connect_timeout(Duration::from_secs(15))
        .default_headers(diagnostics::default_headers(
            crate::CLI_VERSION,
            command_label,
            request_id,
        ))
        .build()?)
}

const UPLOAD_STALL_TIMEOUT: Duration = Duration::from_secs(60);
const RESPONSE_AFTER_EOF_TIMEOUT: Duration = Duration::from_secs(60);
pub(crate) const RESPONSE_BODY_IDLE_TIMEOUT: Duration = Duration::from_secs(60);

/// Cross-thread upload progress snapshot. The watchdog reads this independently of hyper polling,
/// so TCP backpressure that stops body polling still trips the stall deadline.
const NOT_EOF: u64 = u64::MAX;

pub(crate) struct UploadTracker {
    started: Instant,
    last_progress_ms: AtomicU64,
    eof_at_ms: AtomicU64,
}

impl UploadTracker {
    fn new(length: Option<u64>) -> Arc<Self> {
        Arc::new(Self {
            started: Instant::now(),
            last_progress_ms: AtomicU64::new(0),
            eof_at_ms: AtomicU64::new(if length == Some(0) { 0 } else { NOT_EOF }),
        })
    }

    fn elapsed_ms(&self) -> u64 {
        self.started.elapsed().as_millis().min(u64::MAX as u128) as u64
    }

    fn mark_progress(&self) {
        self.last_progress_ms
            .store(self.elapsed_ms(), Ordering::Release);
    }

    fn mark_eof(&self) {
        // One atomic publish: readers can never observe EOF without its timestamp.
        let now = self.elapsed_ms().min(NOT_EOF - 1);
        let _ = self
            .eof_at_ms
            .compare_exchange(NOT_EOF, now, Ordering::AcqRel, Ordering::Acquire);
    }

    #[cfg(test)]
    pub(crate) fn is_eof(&self) -> bool {
        self.eof_elapsed().is_some()
    }

    pub(crate) fn eof_elapsed(&self) -> Option<Duration> {
        let at = self.eof_at_ms.load(Ordering::Acquire);
        if at == NOT_EOF {
            return None;
        }
        Some(Duration::from_millis(self.elapsed_ms().saturating_sub(at)))
    }

    fn time_since_progress(&self) -> Duration {
        let now = self.elapsed_ms();
        let last = self.last_progress_ms.load(Ordering::Acquire);
        Duration::from_millis(now.saturating_sub(last))
    }
}

/// Bounds an upload source to exactly `length` bytes, rejects early EOF, and probes one extra byte
/// after the limit so a source that grew mid-read is reported instead of silently truncated.
pub(crate) struct ExactLengthReader<R> {
    inner: R,
    remaining: u64,
    verified_eof: bool,
    pending_tail: Vec<u8>,
    tail_offset: usize,
}

impl<R> ExactLengthReader<R> {
    pub(crate) fn new(inner: R, length: u64) -> Self {
        Self {
            inner,
            remaining: length,
            verified_eof: false,
            pending_tail: Vec::new(),
            tail_offset: 0,
        }
    }
}

impl<R: AsyncRead + Unpin> AsyncRead for ExactLengthReader<R> {
    fn poll_read(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        if self.remaining > 0 {
            let max_read = buf
                .remaining()
                .min(self.remaining.min(usize::MAX as u64) as usize);
            if max_read == 0 {
                return Poll::Ready(Ok(()));
            }
            let mut scratch = vec![0u8; max_read];
            let mut limited = ReadBuf::new(&mut scratch);
            match Pin::new(&mut self.inner).poll_read(cx, &mut limited) {
                Poll::Ready(Ok(())) => {
                    let read = limited.filled().len();
                    if read == 0 {
                        return Poll::Ready(Err(io::Error::new(
                            io::ErrorKind::UnexpectedEof,
                            "file_changed: 上传源在预期长度前提前结束",
                        )));
                    }
                    self.remaining -= read as u64;
                    if self.remaining > 0 {
                        buf.put_slice(&scratch[..read]);
                        return Poll::Ready(Ok(()));
                    }
                    // Hold the final bytes until the 1-byte growth probe has completed, so a
                    // Content-Length-satisfied HTTP/1 body can never be delivered before we know
                    // the source did not grow.
                    self.pending_tail.extend_from_slice(&scratch[..read]);
                }
                other => return other,
            }
        }

        if !self.verified_eof {
            let mut probe = [0u8; 1];
            let mut probe_buf = ReadBuf::new(&mut probe);
            match Pin::new(&mut self.inner).poll_read(cx, &mut probe_buf) {
                Poll::Ready(Ok(())) if probe_buf.filled().is_empty() => self.verified_eof = true,
                Poll::Ready(Ok(())) => {
                    self.pending_tail.clear();
                    self.tail_offset = 0;
                    return Poll::Ready(Err(io::Error::new(
                        io::ErrorKind::InvalidData,
                        "file_changed: 上传源在读取过程中增大",
                    )));
                }
                Poll::Pending => return Poll::Pending,
                Poll::Ready(Err(error)) => return Poll::Ready(Err(error)),
            }
        }

        if self.tail_offset < self.pending_tail.len() {
            let take = buf
                .remaining()
                .min(self.pending_tail.len() - self.tail_offset);
            buf.put_slice(&self.pending_tail[self.tail_offset..self.tail_offset + take]);
            self.tail_offset += take;
            return Poll::Ready(Ok(()));
        }
        self.pending_tail.clear();
        self.tail_offset = 0;
        Poll::Ready(Ok(()))
    }
}

/// Tracks progress and EOF for the external upload watchdog.
struct UploadReader<R> {
    inner: R,
    tracker: Arc<UploadTracker>,
    remaining: Option<u64>,
    saw_zero_eof: bool,
}

impl<R: AsyncRead + Unpin> AsyncRead for UploadReader<R> {
    fn poll_read(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        let before = buf.filled().len();
        match Pin::new(&mut self.inner).poll_read(cx, buf) {
            Poll::Ready(Ok(())) => {
                let read = buf.filled().len().saturating_sub(before) as u64;
                if read == 0 {
                    self.saw_zero_eof = true;
                    self.tracker.mark_eof();
                } else {
                    self.tracker.mark_progress();
                    if let Some(remaining) = self.remaining.as_mut() {
                        *remaining = remaining.saturating_sub(read);
                    }
                }
                Poll::Ready(Ok(()))
            }
            Poll::Ready(Err(error)) => Poll::Ready(Err(error)),
            Poll::Pending => Poll::Pending,
        }
    }
}

impl<R> Drop for UploadReader<R> {
    fn drop(&mut self) {
        // Hyper releases the body after it has flushed the request body; only then does "waiting
        // for the server response" begin. A partially drained body stays stall-guarded.
        if self.saw_zero_eof || self.remaining == Some(0) {
            self.tracker.mark_eof();
        }
    }
}

/// Exact-length upload body; `length` is the full wire body length (for multipart, prefix + file +
/// suffix), so EOF is not declared until the closing boundary has been emitted.
pub(crate) fn upload_body_exact<R>(inner: R, length: u64) -> (Body, Arc<UploadTracker>)
where
    R: AsyncRead + Unpin + Send + 'static,
{
    upload_body_with_length(inner, Some(length))
}

#[cfg(test)]
pub(crate) fn upload_body_exact_with_stall<R>(inner: R, length: u64) -> (Body, Arc<UploadTracker>)
where
    R: AsyncRead + Unpin + Send + 'static,
{
    upload_body_with_length(inner, Some(length))
}

fn upload_body_with_length<R>(inner: R, remaining: Option<u64>) -> (Body, Arc<UploadTracker>)
where
    R: AsyncRead + Unpin + Send + 'static,
{
    let tracker = UploadTracker::new(remaining);
    let reader = UploadReader {
        inner,
        tracker: tracker.clone(),
        remaining,
        saw_zero_eof: false,
    };
    (Body::wrap_stream(ReaderStream::new(reader)), tracker)
}

/// Sends an upload and runs a watchdog independent of hyper body polling.
pub(crate) async fn send_upload_request(
    request: RequestBuilder,
    tracker: Arc<UploadTracker>,
) -> Result<Response> {
    send_upload_request_with_timeouts(
        request,
        tracker,
        UPLOAD_STALL_TIMEOUT,
        RESPONSE_AFTER_EOF_TIMEOUT,
    )
    .await
}

pub(crate) async fn send_upload_request_with_timeouts(
    request: RequestBuilder,
    tracker: Arc<UploadTracker>,
    stall_timeout: Duration,
    response_wait: Duration,
) -> Result<Response> {
    let mut sending = Box::pin(request.send());
    let tick = Duration::from_millis(10);
    loop {
        tokio::select! {
            response = &mut sending => return Ok(response?),
            () = tokio::time::sleep(tick) => {
                if let Some(eof_elapsed) = tracker.eof_elapsed() {
                    if eof_elapsed >= response_wait {
                        return Err(failure("response_timeout: 上传完成后等待服务端响应超时").into());
                    }
                } else if tracker.time_since_progress() >= stall_timeout {
                    return Err(failure("upload_stalled: 上传在 60 秒内没有取得进展").into());
                }
            }
        }
    }
}

async fn next_chunk_idle(response: &mut Response, idle: Duration) -> Result<Option<Vec<u8>>> {
    match tokio::time::timeout(idle, response.chunk()).await {
        Ok(Ok(chunk)) => Ok(chunk.map(|chunk| chunk.to_vec())),
        Ok(Err(error)) => Err(error.into()),
        Err(_) => Err(failure("response_timeout: 读取服务端响应体超时").into()),
    }
}

pub(crate) async fn read_response_body_idle(
    mut response: Response,
    idle: Duration,
) -> Result<Vec<u8>> {
    let mut body = Vec::new();
    while let Some(chunk) = next_chunk_idle(&mut response, idle).await? {
        body.extend_from_slice(&chunk);
    }
    Ok(body)
}

pub(crate) async fn read_response_body(response: Response) -> Result<Vec<u8>> {
    read_response_body_idle(response, RESPONSE_BODY_IDLE_TIMEOUT).await
}

/// Streams a successful response body to `target` and returns the number of bytes written.
///
/// The destination is never created or clobbered when the response is not a 2xx or is an empty
/// `204 No Content`; file writes go through a same-directory temporary file and are atomically
/// persisted only after a complete flush. Every chunk read is idle-timeout protected.
pub(crate) async fn stream_response_to_output(
    response: &mut Response,
    target: OutputTarget,
) -> Result<u64> {
    let status = response.status();
    if !status.is_success() {
        let mut body = Vec::new();
        while let Some(chunk) = next_chunk_idle(response, RESPONSE_BODY_IDLE_TIMEOUT).await? {
            body.extend_from_slice(&chunk);
        }
        let reply: serde_json::Value =
            serde_json::from_slice(&body).unwrap_or(serde_json::Value::Null);
        return Err(crate::ApiHttpError::from_reply(status, reply).into());
    }
    if status == StatusCode::NO_CONTENT {
        return Err(failure("empty_response: 服务端返回 204 No Content，无可写入的响应体").into());
    }

    match target {
        OutputTarget::Stdout => {
            let mut written = 0u64;
            while let Some(chunk) = next_chunk_idle(response, RESPONSE_BODY_IDLE_TIMEOUT).await? {
                io::Write::write_all(&mut io::stdout().lock(), &chunk)?;
                written += chunk.len() as u64;
            }
            io::Write::flush(&mut io::stdout().lock())?;
            Ok(written)
        }
        OutputTarget::File(path) => write_response_atomically(response, &path).await,
    }
}

async fn write_response_atomically(response: &mut Response, path: &Path) -> Result<u64> {
    if path.is_dir() {
        return Err(failure(format!("output_is_directory: {} 是目录", path.display())).into());
    }
    let directory = path
        .parent()
        .filter(|parent| !parent.as_os_str().is_empty())
        .unwrap_or(Path::new("."));
    if !directory.is_dir() {
        return Err(failure(format!(
            "output_directory_missing: {} 不存在",
            directory.display()
        ))
        .into());
    }

    let temporary = tempfile::NamedTempFile::new_in(directory)?;
    let mut written = 0u64;
    let mut file = tokio::fs::File::from_std(temporary.reopen()?);
    while let Some(chunk) = next_chunk_idle(response, RESPONSE_BODY_IDLE_TIMEOUT).await? {
        file.write_all(&chunk).await?;
        written += chunk.len() as u64;
    }
    file.flush().await?;
    drop(file);
    temporary.persist(path).map_err(|error| error.error)?;
    Ok(written)
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::io::AsyncReadExt;
    use tokio::time::Sleep;

    #[test]
    fn output_target_treats_dash_as_stdout_only() {
        assert!(matches!(
            OutputTarget::from_path(Path::new("-")),
            OutputTarget::Stdout
        ));
        assert!(matches!(
            OutputTarget::from_path(Path::new("report.bin")),
            OutputTarget::File(ref path) if path == Path::new("report.bin")
        ));
    }

    #[test]
    fn stream_and_upload_clients_build_with_hardened_defaults() {
        let _ = build_stream_client("test", "req").unwrap();
        let _ = build_upload_client("test", "req").unwrap();
    }

    struct PendingReader;

    impl AsyncRead for PendingReader {
        fn poll_read(
            self: Pin<&mut Self>,
            _cx: &mut Context<'_>,
            _buf: &mut ReadBuf<'_>,
        ) -> Poll<io::Result<()>> {
            Poll::Pending
        }
    }

    struct SlowReader {
        remaining: usize,
        sleep: Pin<Box<Sleep>>,
    }

    impl AsyncRead for SlowReader {
        fn poll_read(
            mut self: Pin<&mut Self>,
            cx: &mut Context<'_>,
            buf: &mut ReadBuf<'_>,
        ) -> Poll<io::Result<()>> {
            if self.remaining == 0 {
                return Poll::Ready(Ok(()));
            }
            if self.sleep.as_mut().poll(cx).is_pending() {
                return Poll::Pending;
            }
            self.sleep
                .as_mut()
                .reset(Instant::now() + Duration::from_millis(20));
            self.remaining -= 1;
            buf.put_slice(b"abc");
            Poll::Ready(Ok(()))
        }
    }

    fn read_request(stream: &mut std::net::TcpStream) -> (String, String, Vec<u8>) {
        use std::io::{BufRead, BufReader, Read};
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
            if let Some((key, value)) = line.split_once(':')
                && key.eq_ignore_ascii_case("content-length")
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

    #[tokio::test]
    async fn upload_stall_and_post_eof_server_hang_time_out() {
        use std::io::Write;

        // No body progress: the stall guard must fail while the upload is still in flight.
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        let server = std::thread::spawn(move || {
            let (stream, _) = listener.accept().unwrap();
            std::thread::sleep(Duration::from_millis(250));
            drop(stream);
        });
        let client = build_upload_client("test", "stall").unwrap();
        let (body, eof) = upload_body_exact_with_stall(PendingReader, 10);
        let request = client
            .post(reqwest::Url::parse(&format!("http://{address}/v1/upload")).unwrap())
            .body(body);
        let error = send_upload_request_with_timeouts(
            request,
            eof,
            Duration::from_millis(60),
            Duration::from_millis(100),
        )
        .await
        .unwrap_err();
        assert!(format!("{error:?}").contains("upload_stalled"), "{error:?}");
        server.join().unwrap();

        // Server reads the complete body (EOF) but never responds: response wait must expire.
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        let server = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let _ = read_request(&mut stream);
            std::thread::sleep(Duration::from_millis(300));
            let _ = stream
                .write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        });
        let client = build_upload_client("test", "hang").unwrap();
        let (body, eof) = upload_body_exact_with_stall(&b"payload"[..], 7);
        let request = client
            .post(reqwest::Url::parse(&format!("http://{address}/v1/upload")).unwrap())
            .header(reqwest::header::CONTENT_LENGTH, 7)
            .body(body);
        let error = send_upload_request_with_timeouts(
            request,
            eof,
            Duration::from_secs(1),
            Duration::from_millis(80),
        )
        .await
        .unwrap_err();
        assert!(error.to_string().contains("response_timeout"), "{error}");
        server.join().unwrap();
    }

    #[tokio::test]
    async fn continuous_slow_upload_is_not_falsely_killed() {
        use std::io::Write;

        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        let server = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let (_, _, body) = read_request(&mut stream);
            assert_eq!(body.len(), 15);
            let _ = stream.write_all(b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 11\r\nConnection: close\r\n\r\n{\"ok\":true}");
        });
        let client = build_upload_client("test", "slow").unwrap();
        let reader = SlowReader {
            remaining: 5,
            sleep: Box::pin(tokio::time::sleep(Duration::from_millis(20))),
        };
        let (body, eof) = upload_body_exact_with_stall(reader, 15);
        let request = client
            .post(reqwest::Url::parse(&format!("http://{address}/v1/upload")).unwrap())
            .header(reqwest::header::CONTENT_LENGTH, 15)
            .body(body);
        let response = send_upload_request_with_timeouts(
            request,
            eof,
            Duration::from_millis(80),
            Duration::from_secs(2),
        )
        .await
        .unwrap();
        assert_eq!(response.status(), reqwest::StatusCode::OK);
        server.join().unwrap();
    }

    struct InfiniteReader;

    impl AsyncRead for InfiniteReader {
        fn poll_read(
            self: Pin<&mut Self>,
            _cx: &mut Context<'_>,
            buf: &mut ReadBuf<'_>,
        ) -> Poll<io::Result<()>> {
            let take = buf.remaining().min(8192);
            buf.put_slice(&vec![0u8; take]);
            Poll::Ready(Ok(()))
        }
    }

    #[tokio::test]
    async fn exact_length_reader_rejects_short_and_grown_sources() {
        let mut exact = ExactLengthReader::new(&b"abc"[..], 3);
        let mut chunk = [0u8; 8];
        let read = exact.read(&mut chunk).await.unwrap();
        assert_eq!(&chunk[..read], b"abc");
        assert_eq!(exact.read(&mut chunk).await.unwrap(), 0);

        let mut short = ExactLengthReader::new(&b"abc"[..], 4);
        let error = short.read_to_end(&mut Vec::new()).await.unwrap_err();
        assert!(error.to_string().contains("file_changed"), "{error}");

        let mut grown = ExactLengthReader::new(&b"abcd"[..], 3);
        let mut bytes = Vec::new();
        let error = grown.read_to_end(&mut bytes).await.unwrap_err();
        assert!(error.to_string().contains("file_changed"), "{error}");
    }

    #[tokio::test]
    async fn tcp_backpressure_stall_trips_external_watchdog() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        let server = std::thread::spawn(move || {
            let (stream, _) = listener.accept().unwrap();
            std::thread::sleep(Duration::from_millis(500));
            drop(stream);
        });
        let client = build_upload_client("test", "backpressure").unwrap();
        let (body, tracker) = upload_body_exact(InfiniteReader, 64 * 1024 * 1024);
        let request = client
            .post(reqwest::Url::parse(&format!("http://{address}/v1/upload")).unwrap())
            .header(reqwest::header::CONTENT_LENGTH, 64 * 1024 * 1024)
            .body(body);
        let started = Instant::now();
        let error = send_upload_request_with_timeouts(
            request,
            tracker,
            Duration::from_millis(100),
            Duration::from_secs(2),
        )
        .await
        .unwrap_err();
        assert!(error.to_string().contains("upload_stalled"), "{error}");
        assert!(started.elapsed() < Duration::from_secs(2));
        server.join().unwrap();
    }

    #[tokio::test]
    async fn zero_length_upload_waits_then_times_out_for_silent_server() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        let server = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let _ = read_request(&mut stream);
            std::thread::sleep(Duration::from_millis(400));
            drop(stream);
        });
        let client = build_upload_client("test", "zero").unwrap();
        let (body, tracker) = upload_body_exact(&b""[..], 0);
        assert!(tracker.is_eof());
        let request = client
            .post(reqwest::Url::parse(&format!("http://{address}/v1/upload")).unwrap())
            .header(reqwest::header::CONTENT_LENGTH, 0)
            .body(body);
        let error = send_upload_request_with_timeouts(
            request,
            tracker,
            Duration::from_secs(2),
            Duration::from_millis(100),
        )
        .await
        .unwrap_err();
        assert!(error.to_string().contains("response_timeout"), "{error}");
        server.join().unwrap();
    }

    #[tokio::test]
    async fn response_body_idle_timeout_stops_stalled_json() {
        use std::io::Write;

        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        let server = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let _ = read_request(&mut stream);
            stream
                .write_all(b"HTTP/1.1 500 Internal Server Error\r\nContent-Type: application/json\r\nContent-Length: 100\r\nConnection: close\r\n\r\n{")
                .unwrap();
            stream.flush().unwrap();
            std::thread::sleep(Duration::from_millis(400));
        });
        let client = build_upload_client("test", "body-idle").unwrap();
        let response = client
            .get(reqwest::Url::parse(&format!("http://{address}/v1/data")).unwrap())
            .send()
            .await
            .unwrap();
        let error = read_response_body_idle(response, Duration::from_millis(100))
            .await
            .unwrap_err();
        assert!(error.to_string().contains("response_timeout"), "{error}");
        server.join().unwrap();
    }

    #[tokio::test]
    async fn exact_reader_blocks_http1_growth_before_content_length_completes() {
        use std::io::{BufRead, BufReader, Read, Write};

        fn server(expect_body: bool) -> (std::net::SocketAddr, std::thread::JoinHandle<usize>) {
            let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
            let address = listener.local_addr().unwrap();
            let handle = std::thread::spawn(move || {
                let (mut stream, _) = listener.accept().unwrap();
                let mut reader = BufReader::new(stream.try_clone().unwrap());
                let mut first = String::new();
                let _ = reader.read_line(&mut first);
                let mut content_length = 0usize;
                loop {
                    let mut line = String::new();
                    if reader.read_line(&mut line).unwrap_or(0) == 0 || line == "\r\n" {
                        break;
                    }
                    if let Some((key, value)) = line.split_once(':')
                        && key.eq_ignore_ascii_case("content-length")
                    {
                        content_length = value.trim().parse().unwrap_or(0);
                    }
                }
                let mut body = vec![0u8; content_length];
                let complete = reader.read_exact(&mut body).is_ok();
                if complete && expect_body {
                    let _ = stream.write_all(
                        b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok",
                    );
                }
                body.len()
            });
            (address, handle)
        }

        let client = build_upload_client("test", "exact-growth").unwrap();
        let (address, handle) = server(false);
        let (body, tracker) = upload_body_exact(ExactLengthReader::new(&b"abcd"[..], 3), 3);
        let request = client
            .post(reqwest::Url::parse(&format!("http://{address}/v1/upload")).unwrap())
            .header(reqwest::header::CONTENT_LENGTH, 3)
            .body(body);
        let error = send_upload_request_with_timeouts(
            request,
            tracker,
            Duration::from_secs(1),
            Duration::from_secs(1),
        )
        .await
        .unwrap_err();
        assert!(format!("{error:?}").contains("file_changed"), "{error:?}");
        let delivered = handle.join().unwrap();
        assert!(delivered < 3, "server received {delivered} body bytes");

        let (address, handle) = server(true);
        let (body, tracker) = upload_body_exact(ExactLengthReader::new(&b"abc"[..], 3), 3);
        let request = client
            .post(reqwest::Url::parse(&format!("http://{address}/v1/upload")).unwrap())
            .header(reqwest::header::CONTENT_LENGTH, 3)
            .body(body);
        let response = send_upload_request_with_timeouts(
            request,
            tracker,
            Duration::from_secs(1),
            Duration::from_secs(1),
        )
        .await
        .unwrap();
        assert_eq!(response.status(), reqwest::StatusCode::OK);
        assert_eq!(handle.join().unwrap(), 3);
    }

    #[tokio::test]
    async fn tracker_publishes_eof_timestamp_atomically_after_long_upload() {
        let tracker = UploadTracker::new(Some(10));
        tokio::time::sleep(Duration::from_millis(60)).await;
        tracker.mark_eof();
        let elapsed = tracker.eof_elapsed().expect("eof must have a timestamp");
        assert!(elapsed < Duration::from_millis(30), "{elapsed:?}");
        assert!(tracker.is_eof());
    }

    #[tokio::test]
    async fn final_chunk_backpressure_prefers_stall_over_response_timeout() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        let server = std::thread::spawn(move || {
            let (stream, _) = listener.accept().unwrap();
            std::thread::sleep(Duration::from_millis(500));
            drop(stream);
        });
        let data: &'static [u8] = Box::leak(vec![7u8; 4 * 1024 * 1024].into_boxed_slice());
        let client = build_upload_client("test", "final-chunk").unwrap();
        let (body, tracker) = upload_body_exact(
            ExactLengthReader::new(data, data.len() as u64),
            data.len() as u64,
        );
        let request = client
            .post(reqwest::Url::parse(&format!("http://{address}/v1/upload")).unwrap())
            .header(reqwest::header::CONTENT_LENGTH, data.len() as u64)
            .body(body);
        let error = send_upload_request_with_timeouts(
            request,
            tracker,
            Duration::from_millis(100),
            Duration::from_secs(3),
        )
        .await
        .unwrap_err();
        assert!(error.to_string().contains("upload_stalled"), "{error}");
        server.join().unwrap();
    }
}
