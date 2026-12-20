use std::{io, path::Path, path::PathBuf, sync::Arc};

use reqwest::{RequestBuilder, header};
use tempfile::NamedTempFile;

use crate::{Result, download, failure};

pub(crate) enum RawBody {
    File(PathBuf),
    Stdin(NamedTempFile),
}

impl RawBody {
    pub(crate) async fn from_argument(source: PathBuf) -> Result<Self> {
        if source.as_os_str() != "-" {
            return Ok(Self::File(source));
        }

        // Keep memory bounded and preserve the exact input for the 401 refresh retry.
        tokio::task::spawn_blocking(|| {
            let mut spool = NamedTempFile::new()?;
            io::copy(&mut io::stdin().lock(), &mut spool)?;
            Ok(Self::Stdin(spool))
        })
        .await?
    }

    pub(crate) fn path(&self) -> &Path {
        match self {
            Self::File(path) => path,
            Self::Stdin(spool) => spool.path(),
        }
    }
}

pub(crate) async fn stream_file_guarded(
    request: RequestBuilder,
    path: &Path,
    max_bytes: Option<u64>,
) -> Result<(RequestBuilder, Arc<download::UploadTracker>)> {
    validate_file(path, max_bytes).await?;
    let file = tokio::fs::File::open(path).await?;
    let length = validate_metadata(&file.metadata().await?, max_bytes)?;
    let reader = download::ExactLengthReader::new(file, length);
    let (body, eof) = download::upload_body_exact(reader, length);
    Ok((
        request.header(header::CONTENT_LENGTH, length).body(body),
        eof,
    ))
}

pub(crate) async fn validate_file(path: &Path, max_bytes: Option<u64>) -> Result<()> {
    validate_metadata(&tokio::fs::metadata(path).await?, max_bytes)?;
    Ok(())
}

fn validate_metadata(metadata: &std::fs::Metadata, max_bytes: Option<u64>) -> Result<u64> {
    if !metadata.is_file() {
        return Err(failure("上传源必须是普通文件").into());
    }
    let length = metadata.len();
    if let Some(max_bytes) = max_bytes
        && length > max_bytes
    {
        return Err(failure(format!(
            "file_too_large: 文件共 {length} 字节，上限为 {max_bytes} 字节"
        ))
        .into());
    }
    Ok(length)
}
