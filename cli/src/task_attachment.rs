use std::path::{Path, PathBuf};

use clap::Subcommand;
use reqwest::{Client, Url, header};

use crate::{
    Result, download, endpoint, failure, file_type, looks_like_uuid, print_json, raw_body,
    send_authed, send_authed_upload_async,
};

const MAX_UPLOAD_BYTES: u64 = 100 * 1024 * 1024;

#[derive(Subcommand)]
pub(crate) enum Action {
    /// Upload a file to project staging and return the JSON attachment metadata.
    Upload {
        #[arg(long)]
        project: String,
        #[arg(long)]
        file: PathBuf,
        /// Attachment file name (defaults to the source file's base name).
        #[arg(long)]
        name: Option<String>,
    },
    /// Download the raw attachment bytes to a local file, or - for stdout.
    Download {
        #[arg(long)]
        project: String,
        #[arg(long)]
        attachment: String,
        #[arg(long)]
        output: PathBuf,
    },
    /// Cancel a staged upload that has not been bound to a task or event.
    Delete {
        #[arg(long)]
        project: String,
        #[arg(long)]
        attachment: String,
    },
}

pub(crate) fn action_label(action: &Action) -> &'static str {
    match action {
        Action::Upload { .. } => "task-attachment upload",
        Action::Download { .. } => "task-attachment download",
        Action::Delete { .. } => "task-attachment delete",
    }
}

pub(crate) async fn run(
    client: &Client,
    upload_client: &Client,
    server: &Url,
    action: Action,
) -> Result<()> {
    match action {
        Action::Upload {
            project,
            file,
            name,
        } => {
            let name = name
                .as_deref()
                .or_else(|| file.file_name().and_then(|name| name.to_str()))
                .ok_or_else(|| failure("本地文件名无效，请提供 --name"))?
                .trim();
            if name.is_empty()
                || name.encode_utf16().count() > 200
                || name
                    .chars()
                    .any(|c| c.is_control() || matches!(c, '/' | '\\' | ':'))
            {
                return Err(failure("invalid_file_name: --name 必须是有效的文件名").into());
            }
            let content_type = file_type(Path::new(name))
                .ok()
                .filter(|_| !name.to_ascii_lowercase().ends_with(".htm"))
                .ok_or_else(|| failure("unsupported_format: 不支持此任务附件扩展名"))?;

            let mut url = attachment_url(server, &project, None)?;
            url.query_pairs_mut().append_pair("fileName", name);
            raw_body::validate_file(&file, Some(MAX_UPLOAD_BYTES)).await?;
            let response = send_authed_upload_async(upload_client, server, |token| {
                let request = upload_client
                    .post(url.clone())
                    .bearer_auth(token)
                    .header(header::CONTENT_TYPE, content_type);
                raw_body::stream_file_guarded(request, &file, Some(MAX_UPLOAD_BYTES))
            })
            .await?;
            print_json(response).await?;
        }
        Action::Download {
            project,
            attachment,
            output,
        } => {
            let mut url = attachment_url(server, &project, Some(&attachment))?;
            url.path_segments_mut()
                .map_err(|_| failure("无效的任务附件地址"))?
                .push("content");
            url.query_pairs_mut().append_pair("download", "true");
            let mut response = send_authed(client, server, |token| {
                Ok(client.get(url.clone()).bearer_auth(token))
            })
            .await?;

            // Leave an existing destination intact if the download is interrupted.
            download::stream_response_to_output(
                &mut response,
                download::OutputTarget::from_path(&output),
            )
            .await?;
        }
        Action::Delete {
            project,
            attachment,
        } => {
            let url = attachment_url(server, &project, Some(&attachment))?;
            send_authed(client, server, |token| {
                Ok(client.delete(url.clone()).bearer_auth(token))
            })
            .await?;
        }
    }
    Ok(())
}

fn attachment_url(server: &Url, project: &str, attachment: Option<&str>) -> Result<Url> {
    if !looks_like_uuid(project) || attachment.is_some_and(|id| !looks_like_uuid(id)) {
        return Err(failure("--project 和 --attachment 必须使用 UUID").into());
    }
    let mut segments = vec!["v1", "projects", project, "tasks", "attachments"];
    segments.extend(attachment);
    endpoint(server, &segments)
}
