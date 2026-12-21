use crate::{
    config,
    pairing::{self, PairingPreview, PairingRequest},
    AppError, Result,
};
use serde::Deserialize;
use std::{
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
    time::Duration,
};
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use uuid::Uuid;
use zeroize::Zeroizing;

/// The launch handlers and desktop state share this queue even before Tauri manages the state.
#[derive(Clone, Default)]
pub struct PairingQueue(pub(crate) Arc<Mutex<PendingPairing>>);

#[derive(Default)]
pub(crate) struct PendingPairing {
    pub request: Option<PairingRequest>,
    generation: u64,
}

impl PairingQueue {
    pub fn set(&self, request: PairingRequest) -> PairingPreview {
        let preview = request.preview();
        let mut pending = self.0.lock().unwrap();
        pending.generation += 1;
        pending.request = Some(request);
        preview
    }

    pub fn capture_launch(&self, args: impl IntoIterator<Item = String>) -> Option<PairingPreview> {
        pairing::capture(args).map(|request| self.set(request))
    }

    pub(crate) fn bootstrap_generation(&self) -> Option<u64> {
        self.0.lock().unwrap().bootstrap_generation()
    }
}

impl PendingPairing {
    pub(crate) fn bootstrap_generation(&self) -> Option<u64> {
        self.request.is_none().then_some(self.generation)
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LocalServer {
    pub instance_id: Uuid,
    pub port: u16,
}

#[derive(Deserialize)]
struct Reply {
    ok: bool,
    result: Option<Ticket>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Ticket {
    instance_id: Uuid,
    port: u16,
    code: String,
}

impl LocalServer {
    pub fn data_dir() -> Option<PathBuf> {
        if let Some(path) = std::env::var_os("CAIRN_DATA_DIR").filter(|path| !path.is_empty()) {
            return Some(path.into());
        }
        #[cfg(target_os = "windows")]
        return std::env::var_os("LOCALAPPDATA").map(|path| PathBuf::from(path).join("Cairn"));
        #[cfg(target_os = "macos")]
        return std::env::home_dir().map(|path| path.join("Library/Application Support/Cairn"));
        #[cfg(target_os = "linux")]
        return std::env::var_os("XDG_DATA_HOME")
            .map(PathBuf::from)
            .filter(|path| path.is_absolute())
            .or_else(|| std::env::home_dir().map(|path| path.join(".local/share")))
            .map(|path| linux_default_path(&path));
    }

    pub fn discover(directory: &Path) -> Result<Option<Self>> {
        let file = match std::fs::read(directory.join("server.json")) {
            Ok(file) => file,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(None),
            Err(error) => return Err(error.into()),
        };
        let server: Self = serde_json::from_slice(&file)?;
        if server.instance_id.is_nil() || server.port == 0 {
            return Err(AppError::InstanceMismatch);
        }
        Ok(Some(server))
    }

    pub fn origin(&self) -> String {
        format!("http://127.0.0.1:{}", self.port)
    }

    pub async fn request(&self, directory: &Path) -> Result<PairingRequest> {
        let ticket = tokio::time::timeout(Duration::from_secs(3), async {
            #[cfg(unix)]
            let stream = connect_unix(directory).await?;
            #[cfg(windows)]
            let stream = {
                let _ = directory;
                windows::connect(self.instance_id)?
            };
            exchange(stream, self.instance_id).await
        })
        .await
        .map_err(|_| unavailable())??;
        let code = Zeroizing::new(ticket.code);
        if ticket.instance_id != self.instance_id || ticket.port != self.port {
            return Err(AppError::InstanceMismatch);
        }
        PairingRequest::manual(&self.origin(), code)
    }
}

#[cfg(target_os = "linux")]
fn linux_default_path(parent: &Path) -> PathBuf {
    fn populated(root: &Path) -> bool {
        root.join("server.json").is_file()
            || ["keys", "blobs", "pgdata"].iter().any(|name| {
                std::fs::read_dir(root.join(name))
                    .ok()
                    .and_then(|mut entries| entries.next())
                    .is_some()
            })
    }
    let legacy = parent.join("Cairn");
    let preview = parent.join("cairn");
    if populated(&legacy) || !populated(&preview) {
        legacy
    } else {
        preview
    }
}

fn unavailable() -> AppError {
    AppError::Config("本机 Cairn 服务端配对入口不可用。".into())
}

fn block_path(root: &Path, instance: Uuid) -> PathBuf {
    root.join("bootstrap-blocked").join(instance.to_string())
}

pub(crate) fn is_blocked(root: &Path, instance: Uuid) -> Result<bool> {
    Ok(block_path(root, instance).try_exists()?)
}

pub(crate) fn block(root: &Path, instance: &str) -> Result<()> {
    if let Ok(instance) = Uuid::parse_str(instance) {
        let path = block_path(root, instance);
        std::fs::create_dir_all(path.parent().unwrap())?;
        config::atomic_write(&path, &[])?;
    }
    Ok(())
}

async fn exchange(
    mut stream: impl AsyncRead + AsyncWrite + Unpin,
    instance: Uuid,
) -> Result<Ticket> {
    let payload = serde_json::to_vec(&serde_json::json!({
        "command": "desktop-bootstrap", "value": instance
    }))?;
    stream.write_u32(payload.len() as u32).await?;
    stream.write_all(&payload).await?;
    let length = stream.read_u32().await? as usize;
    if !(1..=4096).contains(&length) {
        return Err(unavailable());
    }
    let mut bytes = Zeroizing::new(vec![0; length]);
    stream.read_exact(&mut bytes).await?;
    let reply: Reply = serde_json::from_slice(&bytes)?;
    reply.result.filter(|_| reply.ok).ok_or_else(unavailable)
}

#[cfg(unix)]
async fn connect_unix(directory: &Path) -> Result<tokio::net::UnixStream> {
    use std::os::unix::ffi::OsStrExt;
    use tokio::net::UnixStream;

    // Resolve relative inputs without following symlinks, matching Path.GetFullPath.
    let absolute = std::path::absolute(directory)?;
    let mut directory = PathBuf::new();
    for component in absolute.components() {
        if component == std::path::Component::ParentDir {
            directory.pop();
        } else {
            directory.push(component);
        }
    }
    let direct = directory.join("cairn-server.sock");
    let path = if direct.as_os_str().as_bytes().len() < 100 {
        direct
    } else {
        let pointer = directory.join("cairn-server.sock.path");
        let target = std::fs::read_to_string(&pointer).map_err(|_| unavailable())?;
        let candidate = PathBuf::from(target.trim());
        if !candidate.is_absolute() {
            return Err(unavailable());
        }
        candidate
    };
    let stream = UnixStream::connect(path).await?;
    let (same_user, _peer) = UnixStream::pair()?;
    if stream.peer_cred()?.uid() != same_user.peer_cred()?.uid() {
        return Err(unavailable());
    }
    Ok(stream)
}

#[cfg(windows)]
mod windows {
    use super::*;
    use std::{ffi::c_void, os::windows::io::AsRawHandle, ptr};
    use tokio::net::windows::named_pipe::{ClientOptions, NamedPipeClient};

    type Handle = *mut c_void;
    type Sid = *mut c_void;
    #[link(name = "advapi32")]
    unsafe extern "system" {
        fn GetSecurityInfo(
            handle: Handle,
            object_type: u32,
            info: u32,
            owner: *mut Sid,
            group: *mut Sid,
            dacl: *mut Handle,
            sacl: *mut Handle,
            descriptor: *mut Handle,
        ) -> u32;
        fn OpenProcessToken(process: Handle, access: u32, token: *mut Handle) -> i32;
        fn GetTokenInformation(
            token: Handle,
            class: u32,
            data: Handle,
            size: u32,
            needed: *mut u32,
        ) -> i32;
        fn EqualSid(first: Sid, second: Sid) -> i32;
    }
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetCurrentProcess() -> Handle;
        fn CloseHandle(handle: Handle) -> i32;
        fn LocalFree(memory: Handle) -> Handle;
    }

    pub(super) fn connect(instance: Uuid) -> Result<NamedPipeClient> {
        let pipe = ClientOptions::new()
            .security_qos_flags(0x0001_0000) // SECURITY_IDENTIFICATION
            .open(format!(r"\\.\pipe\cairn-server-{instance}"))?;
        // The server requires CurrentUserOnly. The client checks ownership before sending a frame.
        unsafe {
            let mut owner = ptr::null_mut();
            let mut descriptor = ptr::null_mut();
            let status = GetSecurityInfo(
                pipe.as_raw_handle(),
                6,
                1,
                &mut owner,
                ptr::null_mut(),
                ptr::null_mut(),
                ptr::null_mut(),
                &mut descriptor,
            );
            if status != 0 {
                return Err(unavailable());
            }
            let mut token = ptr::null_mut();
            let allowed = if OpenProcessToken(GetCurrentProcess(), 8, &mut token) != 0 {
                let mut length = 0;
                GetTokenInformation(token, 1, ptr::null_mut(), 0, &mut length);
                let mut buffer = vec![0usize; (length as usize).div_ceil(size_of::<usize>())];
                let valid = length > 0
                    && GetTokenInformation(
                        token,
                        1,
                        buffer.as_mut_ptr().cast(),
                        length,
                        &mut length,
                    ) != 0
                    && !owner.is_null()
                    && EqualSid(owner, buffer[0] as Sid) != 0;
                CloseHandle(token);
                valid
            } else {
                false
            };
            LocalFree(descriptor);
            if !allowed {
                return Err(unavailable());
            }
        }
        Ok(pipe)
    }
}
