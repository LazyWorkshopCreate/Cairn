use std::{
    io::{self, Read, Write},
    path::{Path, PathBuf},
};

use clap::{Args, Subcommand, ValueEnum};
use reqwest::{Client, Method, Response, StatusCode, Url, header};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use crate::{ApiHttpError, Result, endpoint, failure, looks_like_uuid, send_authed};

const TEMPLATE_PATH: [&str; 2] = ["v1", "agent-rule-templates"];

#[derive(Clone, Copy, ValueEnum, Deserialize, Serialize)]
#[serde(rename_all = "lowercase")]
pub(crate) enum ResourceKind {
    Workspace,
    Project,
    Site,
}

impl ResourceKind {
    fn as_str(self) -> &'static str {
        match self {
            Self::Workspace => "workspace",
            Self::Project => "project",
            Self::Site => "site",
        }
    }

    fn collection(self) -> &'static str {
        match self {
            Self::Workspace => "workspaces",
            Self::Project => "projects",
            Self::Site => "sites",
        }
    }
}

#[derive(Subcommand)]
pub(crate) enum Action {
    /// Read the resource's Markdown; use --json to include project inheritance.
    Get {
        #[arg(value_enum)]
        kind: ResourceKind,
        id: String,
        #[command(flatten)]
        format: ReadFormat,
    },
    /// Write Markdown from a UTF-8 file or standard input (-).
    Set {
        #[arg(value_enum)]
        kind: ResourceKind,
        id: String,
        file: PathBuf,
        #[arg(long)]
        if_match: String,
    },
    /// Clear the resource's own rule using its current ETag.
    Clear {
        #[arg(value_enum)]
        kind: ResourceKind,
        id: String,
        #[arg(long)]
        if_match: String,
    },
    /// Browse and manage Agent rule templates.
    Templates {
        #[command(subcommand)]
        action: Box<TemplateAction>,
    },
}

#[derive(Args)]
pub(crate) struct ReadFormat {
    /// Include structured metadata instead of returning only Markdown.
    #[arg(long)]
    json: bool,
    /// Write the selected representation to a file instead of stdout.
    #[arg(long)]
    output: Option<PathBuf>,
}

#[derive(Args)]
pub(crate) struct TemplatePatch {
    #[arg(long)]
    name: Option<String>,
    #[arg(long)]
    category: Option<String>,
    #[arg(long)]
    description: Option<String>,
    #[arg(long)]
    file: Option<PathBuf>,
    #[arg(long, allow_negative_numbers = true)]
    sort_order: Option<i32>,
    #[arg(long, action = clap::ArgAction::Set)]
    enabled: Option<bool>,
}

#[derive(Subcommand)]
pub(crate) enum TemplateAction {
    /// List enabled templates or include disabled entries and built-in tombstones as a manager.
    List {
        #[arg(long, value_enum)]
        kind: Option<ResourceKind>,
        #[arg(long)]
        category: Option<String>,
        #[arg(long)]
        query: Option<String>,
        #[arg(long)]
        include_disabled: bool,
        #[arg(long)]
        include_deleted_built_ins: bool,
        #[arg(long, default_value_t = 1)]
        page: u32,
        #[arg(long, default_value_t = 50)]
        page_size: u32,
        #[arg(long)]
        json: bool,
    },
    /// Read a template's Markdown and print its ETag to stderr.
    Get {
        template_id: String,
        #[command(flatten)]
        format: ReadFormat,
    },
    /// Create a custom template from a UTF-8 file or standard input (-).
    Create {
        #[arg(long, value_enum)]
        kind: ResourceKind,
        #[arg(long)]
        category: String,
        #[arg(long)]
        name: String,
        #[arg(long)]
        file: PathBuf,
        #[arg(long, default_value = "")]
        description: String,
        #[arg(long, default_value_t = 100, allow_negative_numbers = true)]
        sort_order: i32,
        #[arg(long)]
        disabled: bool,
    },
    /// Read the current template and replace only the supplied fields using If-Match.
    Update {
        template_id: String,
        #[arg(long)]
        if_match: String,
        #[command(flatten)]
        patch: TemplatePatch,
    },
    /// Reset an active built-in template to its current baseline.
    Reset {
        template_id: String,
        #[arg(long)]
        if_match: String,
    },
    /// Restore a deleted built-in template using its tombstone's ETag.
    Restore {
        template_key: String,
        #[arg(long)]
        if_match: String,
    },
    /// Soft-delete a template using its current ETag.
    Delete {
        template_id: String,
        #[arg(long)]
        if_match: String,
    },
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct TemplateFields {
    resource_kind: ResourceKind,
    category: String,
    name: String,
    description: String,
    content: String,
    sort_order: i32,
    is_enabled: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct TemplateState {
    #[serde(flatten)]
    fields: TemplateFields,
    etag: String,
    version: u64,
}

impl TemplateFields {
    fn apply(&mut self, patch: TemplatePatch) -> Result<()> {
        if let Some(name) = patch.name {
            self.name = name;
        }
        if let Some(category) = patch.category {
            self.category = category;
        }
        if let Some(description) = patch.description {
            self.description = description;
        }
        if let Some(file) = patch.file {
            self.content = read_markdown(&file)?;
        }
        if let Some(order) = patch.sort_order {
            self.sort_order = order;
        }
        if let Some(enabled) = patch.enabled {
            self.is_enabled = enabled;
        }
        Ok(())
    }
}

pub(crate) fn action_label(action: &Action) -> &'static str {
    match action {
        Action::Get { .. } => "agent-rules get",
        Action::Set { .. } => "agent-rules set",
        Action::Clear { .. } => "agent-rules clear",
        Action::Templates { action } => match action.as_ref() {
            TemplateAction::List { .. } => "agent-rules templates list",
            TemplateAction::Get { .. } => "agent-rules templates get",
            TemplateAction::Create { .. } => "agent-rules templates create",
            TemplateAction::Update { .. } => "agent-rules templates update",
            TemplateAction::Reset { .. } => "agent-rules templates reset",
            TemplateAction::Restore { .. } => "agent-rules templates restore",
            TemplateAction::Delete { .. } => "agent-rules templates delete",
        },
    }
}

pub(crate) async fn run(client: &Client, server: &Url, action: Action) -> Result<()> {
    let result = match action {
        Action::Get { kind, id, format } => {
            let url = resource_endpoint(server, kind, &id)?;
            read_content(client, server, url, format).await
        }
        Action::Set {
            kind,
            id,
            file,
            if_match,
        } => {
            let url = resource_endpoint(server, kind, &id)?;
            put_rule(client, server, url, read_markdown(&file)?, &if_match).await
        }
        Action::Clear { kind, id, if_match } => {
            let url = resource_endpoint(server, kind, &id)?;
            put_rule(client, server, url, String::new(), &if_match).await
        }
        Action::Templates { action } => Box::pin(run_templates(client, server, *action)).await,
    };
    result.map_err(|mut error| {
        if let Some(http) = error.downcast_mut::<ApiHttpError>()
            && http.status == StatusCode::PRECONDITION_FAILED
        {
            http.body["recovery"] = json!("请重新读取当前规则或模板，核对版本后用新的 ETag 重试。");
        }
        error
    })
}

async fn run_templates(client: &Client, server: &Url, action: TemplateAction) -> Result<()> {
    match action {
        TemplateAction::List {
            kind,
            category,
            query,
            include_disabled,
            include_deleted_built_ins,
            page,
            page_size,
            json,
        } => {
            let mut url = endpoint(server, &TEMPLATE_PATH)?;
            {
                let mut params = url.query_pairs_mut();
                if let Some(kind) = kind {
                    params.append_pair("resourceKind", kind.as_str());
                }
                if let Some(category) = category {
                    params.append_pair("category", &category);
                }
                if let Some(query) = query {
                    params.append_pair("q", &query);
                }
                if include_disabled {
                    params.append_pair("includeDisabled", "true");
                }
                if include_deleted_built_ins {
                    params.append_pair("includeDeletedBuiltIns", "true");
                }
                params
                    .append_pair("page", &page.to_string())
                    .append_pair("pageSize", &page_size.to_string());
            }
            let value = send_json_request(client, server, Method::GET, url, None, None)
                .await?
                .json()
                .await?;
            if json {
                print_value(&value)?;
            } else {
                print_template_list(&value);
            }
        }
        TemplateAction::Get {
            template_id,
            format,
        } => {
            let url = template_endpoint(server, &template_id)?;
            read_content(client, server, url, format).await?;
        }
        TemplateAction::Create {
            kind,
            category,
            name,
            file,
            description,
            sort_order,
            disabled,
        } => {
            let fields = TemplateFields {
                resource_kind: kind,
                category,
                name,
                description,
                content: read_markdown(&file)?,
                sort_order,
                is_enabled: !disabled,
            };
            let url = endpoint(server, &TEMPLATE_PATH)?;
            let result = send_json_request(
                client,
                server,
                Method::POST,
                url,
                None,
                Some(serde_json::to_value(fields)?),
            )
            .await?;
            print_value(&read_json_and_emit_etag(result).await?)?;
        }
        TemplateAction::Update {
            template_id,
            if_match,
            patch,
        } => {
            let url = template_endpoint(server, &template_id)?;
            let TemplateState {
                mut fields,
                etag,
                version,
            } = send_json_request(client, server, Method::GET, url.clone(), None, None)
                .await?
                .json()
                .await?;
            if etag != if_match {
                return Err(ApiHttpError::from_reply(
                    StatusCode::PRECONDITION_FAILED,
                    json!({
                        "error": "version_conflict", "currentVersion": version, "currentEtag": etag
                    }),
                )
                .into());
            }
            fields.apply(patch)?;
            let response = send_json_request(
                client,
                server,
                Method::PUT,
                url,
                Some(&if_match),
                Some(serde_json::to_value(fields)?),
            )
            .await?;
            print_value(&read_json_and_emit_etag(response).await?)?;
        }
        TemplateAction::Reset {
            template_id,
            if_match,
        } => {
            require_uuid(&template_id)?;
            let url = endpoint(
                server,
                &["v1", "agent-rule-templates", &template_id, "reset"],
            )?;
            post_template_action(client, server, url, &if_match).await?;
        }
        TemplateAction::Restore {
            template_key,
            if_match,
        } => {
            let url = endpoint(
                server,
                &[
                    "v1",
                    "agent-rule-templates",
                    "built-in",
                    &template_key,
                    "restore",
                ],
            )?;
            post_template_action(client, server, url, &if_match).await?;
        }
        TemplateAction::Delete {
            template_id,
            if_match,
        } => {
            let url = template_endpoint(server, &template_id)?;
            let response =
                send_json_request(client, server, Method::DELETE, url, Some(&if_match), None)
                    .await?;
            emit_etag(&response);
        }
    }
    Ok(())
}

fn resource_endpoint(server: &Url, kind: ResourceKind, id: &str) -> Result<Url> {
    require_uuid(id)?;
    endpoint(server, &["v1", kind.collection(), id, "agent-instructions"])
}

fn template_endpoint(server: &Url, id: &str) -> Result<Url> {
    require_uuid(id)?;
    endpoint(server, &["v1", "agent-rule-templates", id])
}

fn require_uuid(id: &str) -> Result<()> {
    if !looks_like_uuid(id) {
        return Err(failure("ID 必须是合法的 UUID").into());
    }
    Ok(())
}

fn read_markdown(file: &Path) -> Result<String> {
    let mut content = String::new();
    if file.as_os_str() == "-" {
        io::stdin().lock().read_to_string(&mut content)?;
    } else {
        content = std::fs::read_to_string(file)?;
    }
    Ok(content)
}

async fn read_content(client: &Client, server: &Url, url: Url, format: ReadFormat) -> Result<()> {
    let response = send_json_request(client, server, Method::GET, url, None, None).await?;
    let document = read_json_and_emit_etag(response).await?;
    let bytes = if format.json {
        let mut json = serde_json::to_vec_pretty(&document)?;
        json.push(b'\n');
        json
    } else {
        document
            .get("content")
            .and_then(Value::as_str)
            .ok_or_else(|| failure("服务端未返回 Markdown 正文"))?
            .as_bytes()
            .to_vec()
    };
    if let Some(file) = format.output {
        tokio::fs::write(file, bytes).await?;
    } else {
        io::stdout().lock().write_all(&bytes)?;
    }
    Ok(())
}

async fn put_rule(
    client: &Client,
    server: &Url,
    url: Url,
    content: String,
    if_match: &str,
) -> Result<()> {
    let response = send_json_request(
        client,
        server,
        Method::PUT,
        url,
        Some(if_match),
        Some(json!({ "content": content })),
    )
    .await?;
    print_value(&read_json_and_emit_etag(response).await?)
}

async fn post_template_action(
    client: &Client,
    server: &Url,
    url: Url,
    if_match: &str,
) -> Result<()> {
    let response = send_json_request(
        client,
        server,
        Method::POST,
        url,
        Some(if_match),
        Some(json!({})),
    )
    .await?;
    print_value(&read_json_and_emit_etag(response).await?)
}

fn print_value(value: &Value) -> Result<()> {
    println!("{}", serde_json::to_string_pretty(value)?);
    Ok(())
}

fn print_template_list(page: &Value) {
    println!("第 {} 页 · 共 {} 套模板", page["page"], page["total"]);
    for item in page["items"].as_array().into_iter().flatten() {
        println!(
            "{}\t{}\t{}\t{}\t{}",
            field(item, "id"),
            field(item, "resourceKind"),
            field(item, "category"),
            field(item, "name"),
            if item["isEnabled"].as_bool() == Some(true) {
                "已启用"
            } else {
                "已停用"
            }
        );
    }
    if let Some(deleted) = page["deletedBuiltIns"]
        .as_array()
        .filter(|items| !items.is_empty())
    {
        println!("已删除内置模板");
        for item in deleted {
            println!(
                "{}\t{}\t{}",
                field(item, "templateKey"),
                field(item, "name"),
                field(item, "etag")
            );
        }
    }
}

fn field<'a>(item: &'a Value, key: &str) -> &'a str {
    item[key].as_str().unwrap_or_default()
}

async fn send_json_request(
    client: &Client,
    server: &Url,
    method: Method,
    url: Url,
    if_match: Option<&str>,
    body: Option<Value>,
) -> Result<Response> {
    let serialized = match body {
        Some(ref value) => Some(serde_json::to_vec(value)?),
        None => None,
    };
    send_authed(client, server, |token| {
        let mut req = client
            .request(method.clone(), url.clone())
            .bearer_auth(token);
        if let Some(etag) = if_match {
            req = req.header(header::IF_MATCH, etag);
        }
        if let Some(ref bytes) = serialized {
            req = req
                .header(header::CONTENT_TYPE, "application/json")
                .body(bytes.clone());
        }
        Ok(req)
    })
    .await
}

fn emit_etag(response: &Response) {
    if let Some(etag) = response.headers().get(header::ETAG)
        && let Ok(text) = etag.to_str()
    {
        eprintln!("ETag: {text}");
    }
}

async fn read_json_and_emit_etag(response: Response) -> Result<Value> {
    emit_etag(&response);
    Ok(response.json().await?)
}
