//! Owner-granted vault management. Values flow only from local sources to the server; no command
//! ever receives a value, length or digest back.

use std::collections::BTreeSet;
use std::io::{self, Read};
use std::path::{Path, PathBuf};

use clap::{Args, Subcommand, ValueEnum};
use reqwest::{Client, Method, Url};
use serde_json::{Map, Value, json};
use zeroize::Zeroizing;

use crate::{Result, endpoint, failure, looks_like_uuid, send_authed};

const MAX_VALUE: usize = 16 * 1024;
const BATCH: usize = 100;

#[derive(Clone, Copy, Debug, PartialEq, Eq, ValueEnum)]
pub(crate) enum Kind {
    Password,
    Token,
    Text,
}

impl Kind {
    fn as_api(self) -> &'static str {
        match self {
            Self::Password => "password",
            Self::Token => "token",
            Self::Text => "text",
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, ValueEnum)]
pub(crate) enum SourceKind {
    Token,
    Text,
}

#[derive(Args, Default)]
pub(crate) struct ValueSource {
    /// Read the secret value from standard input (until EOF, one trailing newline removed).
    #[arg(long, group = "value_source")]
    value_stdin: bool,
    /// Read the secret value from this environment variable.
    #[arg(long, group = "value_source")]
    value_env: Option<String>,
    /// Read the secret value from this file (one trailing newline removed).
    #[arg(long, group = "value_source")]
    value_file: Option<PathBuf>,
    /// Generate a random value locally; it is never printed. Reveal it in the Web vault if needed.
    #[arg(long, group = "value_source")]
    generate: bool,
    #[arg(long, requires = "generate", value_parser = clap::value_parser!(u16).range(16..=128), default_value_t = 32)]
    length: u16,
}

#[derive(Args)]
pub(crate) struct DotenvSource {
    /// A dotenv file with KEY=VALUE lines. Each key becomes an item titled with the key name.
    #[arg(long)]
    from_dotenv: PathBuf,
    /// Only use these keys (repeatable).
    #[arg(long = "key")]
    keys: Vec<String>,
    /// Folder for every entry.
    #[arg(long)]
    folder: Option<String>,
    #[arg(long = "type", value_enum, ignore_case = true, default_value_t = SourceKind::Token)]
    kind: SourceKind,
}

#[derive(Subcommand)]
pub(crate) enum VaultAction {
    /// Show whether this device holds an active owner grant.
    Status,
    /// List items (metadata only).
    List {
        #[arg(long)]
        query: Option<String>,
        #[arg(long)]
        folder: Option<String>,
        #[arg(long)]
        tag: Option<String>,
        #[arg(long)]
        trashed: bool,
        #[arg(long, value_parser = clap::value_parser!(u32).range(1..=100000), default_value_t = 1)]
        page: u32,
    },
    /// Show item metadata and version history.
    Show {
        item: String,
    },
    /// Show which fields changed between a version and the current (or --target) version.
    Diff {
        item: String,
        version: u32,
        #[arg(long)]
        target: Option<u32>,
    },
    /// Create an item. The secret value must come from --value-stdin/--value-env/--value-file/--generate.
    Create {
        #[arg(long = "type", value_enum, ignore_case = true)]
        kind: Kind,
        #[arg(long)]
        title: String,
        #[arg(long)]
        folder: Option<String>,
        #[arg(long = "tag")]
        tags: Vec<String>,
        #[arg(long)]
        username: Option<String>,
        #[arg(long)]
        url: Option<String>,
        #[command(flatten)]
        value: ValueSource,
    },
    /// Update metadata and/or replace the secret value (appends a version).
    Update {
        item: String,
        #[arg(long)]
        title: Option<String>,
        #[arg(long)]
        folder: Option<String>,
        #[arg(long = "tag", conflicts_with = "clear_tags")]
        tags: Vec<String>,
        #[arg(long)]
        clear_tags: bool,
        #[arg(long)]
        username: Option<String>,
        #[arg(long)]
        url: Option<String>,
        #[command(flatten)]
        value: ValueSource,
    },
    Disable {
        item: String,
    },
    Enable {
        item: String,
    },
    /// Move an item to the trash (restorable for 30 days).
    Trash {
        item: String,
    },
    Restore {
        item: String,
    },
    /// Upsert dotenv entries by type, title (key) and folder. Unchanged values write nothing.
    Import {
        #[command(flatten)]
        source: DotenvSource,
        #[arg(long = "tag")]
        tags: Vec<String>,
        /// Report what would change without writing (uses compare).
        #[arg(long)]
        dry_run: bool,
    },
    /// Compare local dotenv values with the vault: match, drift or missing. Values are never returned.
    Compare {
        #[command(flatten)]
        source: DotenvSource,
    },
    /// Inspect a dotenv file locally: key names and empty flags only. Sends nothing.
    InspectSource {
        #[arg(long)]
        from_dotenv: PathBuf,
    },
}

pub(crate) fn action_label(action: &VaultAction) -> &'static str {
    match action {
        VaultAction::Status => "vault status",
        VaultAction::List { .. } => "vault list",
        VaultAction::Show { .. } => "vault show",
        VaultAction::Diff { .. } => "vault diff",
        VaultAction::Create { .. } => "vault create",
        VaultAction::Update { .. } => "vault update",
        VaultAction::Disable { .. } => "vault disable",
        VaultAction::Enable { .. } => "vault enable",
        VaultAction::Trash { .. } => "vault trash",
        VaultAction::Restore { .. } => "vault restore",
        VaultAction::Import { .. } => "vault import",
        VaultAction::Compare { .. } => "vault compare",
        VaultAction::InspectSource { .. } => "vault inspect-source",
    }
}

fn id(value: &str) -> Result<&str> {
    if !looks_like_uuid(value) {
        return Err(failure("条目 ID 必须是 UUID").into());
    }
    Ok(value)
}

fn url(server: &Url, segments: &[&str]) -> Result<Url> {
    endpoint(server, &[&["v1", "vault", "cli"], segments].concat())
}

fn operation_key() -> Result<String> {
    let mut b = [0u8; 16];
    getrandom::fill(&mut b).map_err(|_| failure("无法生成安全随机数"))?;
    b[6] = (b[6] & 0x0f) | 0x40;
    b[8] = (b[8] & 0x3f) | 0x80;
    let hex: String = b.iter().map(|x| format!("{x:02x}")).collect();
    Ok(format!(
        "{}-{}-{}-{}-{}",
        &hex[..8],
        &hex[8..12],
        &hex[12..16],
        &hex[16..20],
        &hex[20..]
    ))
}

fn generate(length: usize) -> Result<Zeroizing<String>> {
    const ALPHABET: &[u8] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    let mut bytes = Zeroizing::new(vec![0u8; length]);
    getrandom::fill(&mut bytes).map_err(|_| failure("无法生成安全随机数"))?;
    Ok(Zeroizing::new(
        bytes
            .iter()
            .map(|b| ALPHABET[(b & 63) as usize] as char)
            .collect(),
    ))
}

fn strip_newline(mut value: Zeroizing<String>) -> Zeroizing<String> {
    if value.ends_with('\n') {
        value.pop();
        if value.ends_with('\r') {
            value.pop();
        }
    }
    value
}

impl ValueSource {
    fn read(&self, input: impl Read) -> Result<Option<Zeroizing<String>>> {
        let value = if self.value_stdin {
            let mut text = Zeroizing::new(String::new());
            input
                .take(MAX_VALUE as u64 + 3)
                .read_to_string(&mut text)
                .map_err(|_| failure("无法读取标准输入中的机密值"))?;
            strip_newline(text)
        } else if let Some(name) = &self.value_env {
            Zeroizing::new(
                std::env::var(name)
                    .map_err(|_| failure(format!("环境变量 {name} 未设置或不是 UTF-8")))?,
            )
        } else if let Some(path) = &self.value_file {
            strip_newline(Zeroizing::new(
                std::fs::read_to_string(path).map_err(|_| failure("无法读取机密值文件"))?,
            ))
        } else if self.generate {
            generate(self.length as usize)?
        } else {
            return Ok(None);
        };
        if value.is_empty() || value.len() > MAX_VALUE {
            return Err(failure("机密值为空或超过 16 KiB").into());
        }
        Ok(Some(value))
    }
}

/// Parses KEY=VALUE lines. Supports `export`, comments, single/double quotes and `\n` in double quotes.
pub(crate) fn parse_dotenv(text: &str) -> Result<Vec<(String, Zeroizing<String>)>> {
    let mut entries: Vec<(String, Zeroizing<String>)> = Vec::new();
    for (number, raw) in text.lines().enumerate() {
        let line = raw.trim();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let line = line
            .strip_prefix("export ")
            .map(str::trim_start)
            .unwrap_or(line);
        let Some((key, rest)) = line.split_once('=') else {
            return Err(failure(format!("第 {} 行不是 KEY=VALUE", number + 1)).into());
        };
        let key = key.trim();
        if key.is_empty()
            || key.len() > 120
            || !key
                .chars()
                .all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '.' || c == '-')
        {
            return Err(failure(format!("第 {} 行的键名无效", number + 1)).into());
        }
        let rest = rest.trim_start();
        let value = if let Some(body) = rest.strip_prefix('"') {
            let Some(end) = body.rfind('"') else {
                return Err(failure(format!("第 {} 行的引号未闭合", number + 1)).into());
            };
            Zeroizing::new(body[..end].replace("\\n", "\n").replace("\\\"", "\""))
        } else if let Some(body) = rest.strip_prefix('\'') {
            let Some(end) = body.rfind('\'') else {
                return Err(failure(format!("第 {} 行的引号未闭合", number + 1)).into());
            };
            Zeroizing::new(body[..end].to_string())
        } else {
            let end = rest.find(" #").unwrap_or(rest.len());
            Zeroizing::new(rest[..end].trim_end().to_string())
        };
        if let Some(existing) = entries.iter_mut().find(|(k, _)| k == key) {
            existing.1 = value;
        } else {
            entries.push((key.to_string(), value));
        }
    }
    Ok(entries)
}

fn read_dotenv(path: &Path) -> Result<Vec<(String, Zeroizing<String>)>> {
    let text =
        Zeroizing::new(std::fs::read_to_string(path).map_err(|_| failure("无法读取 dotenv 文件"))?);
    parse_dotenv(&text)
}

fn entries(source: &DotenvSource, tags: &[String]) -> Result<(Vec<Value>, Vec<String>)> {
    let mut parsed = read_dotenv(&source.from_dotenv)?;
    if !source.keys.is_empty() {
        let wanted: BTreeSet<_> = source.keys.iter().collect();
        let found: BTreeSet<_> = parsed.iter().map(|(k, _)| k).collect();
        if let Some(missing) = wanted.iter().find(|k| !found.contains(**k)) {
            return Err(failure(format!("dotenv 文件中没有键 {missing}")).into());
        }
        parsed.retain(|(k, _)| wanted.contains(k));
    }
    let kind = match source.kind {
        SourceKind::Token => "token",
        SourceKind::Text => "text",
    };
    let mut skipped = Vec::new();
    let mut result = Vec::new();
    for (key, value) in parsed {
        if value.is_empty() || value.len() > MAX_VALUE {
            skipped.push(key);
            continue;
        }
        let mut fields = Map::new();
        fields.insert(kind.into(), Value::String(value.to_string()));
        let mut entry =
            json!({ "type": kind, "title": key, "folder": source.folder, "fields": fields });
        if !tags.is_empty() {
            entry["tags"] = json!(tags);
        }
        result.push(entry);
    }
    Ok((result, skipped))
}

async fn send(
    client: &Client,
    server: &Url,
    method: Method,
    url: Url,
    body: Option<&Value>,
    revision: Option<i64>,
) -> Result<Option<Value>> {
    let key = if method == Method::GET {
        None
    } else {
        Some(operation_key()?)
    };
    let response = send_authed(client, server, |token| {
        let mut request = client
            .request(method.clone(), url.clone())
            .bearer_auth(token);
        if let Some(key) = &key {
            request = request.header("Idempotency-Key", key);
        }
        if let Some(revision) = revision {
            request = request.header("If-Match", format!("\"{revision}\""));
        }
        if let Some(body) = body {
            request = request.json(body);
        }
        Ok(request)
    })
    .await
    .map_err(|error| match error.downcast_ref::<crate::ApiHttpError>() {
        // Request bodies may carry values; report only the status and the server's error code.
        Some(http) => vault_error(
            http.status.as_u16(),
            http.body["code"].as_str().unwrap_or(""),
        ),
        None => error,
    })?;
    if response.status() == reqwest::StatusCode::NO_CONTENT {
        return Ok(None);
    }
    Ok(Some(
        response
            .json()
            .await
            .map_err(|_| failure("机密库响应无效"))?,
    ))
}

fn vault_error(status: u16, code: &str) -> Box<dyn std::error::Error + Send + Sync> {
    let hint = match (status, code) {
        (_, "vault_cli_grant_required") => {
            "此设备没有有效的机密库授权。请机主在 Web「机密库 → Agent 与 CLI」中授权此设备后重试。"
        }
        (_, "https_required") => "机密库 CLI 只接受 HTTPS 或本机直连。",
        (409 | 412, _) => "条目已被修改或状态冲突，请重新读取后再试。",
        (404, _) => "条目不存在或不可用。",
        (429, _) => "请求过于频繁，请稍后再试。",
        (400, _) => "请求无效：检查类型、标题、目录、标签和值的长度（单批最多 100 条）。",
        _ => "机密库请求失败。",
    };
    let code = if code.is_empty() {
        String::new()
    } else {
        format!("，{code}")
    };
    failure(format!("{hint}（HTTP {status}{code}）")).into()
}

fn print(value: &Value) -> Result<()> {
    println!("{}", serde_json::to_string_pretty(value)?);
    Ok(())
}

async fn current_revision(client: &Client, server: &Url, item: &str) -> Result<i64> {
    let value = send(
        client,
        server,
        Method::GET,
        url(server, &["items", id(item)?])?,
        None,
        None,
    )
    .await?
    .unwrap_or_default();
    value["revision"]
        .as_i64()
        .ok_or_else(|| failure("机密库响应无效").into())
}

fn fields(
    kind: &str,
    value: Option<Zeroizing<String>>,
    username: Option<String>,
    link: Option<String>,
) -> Result<Map<String, Value>> {
    let mut map = Map::new();
    if let Some(value) = value {
        map.insert(kind.into(), Value::String(value.to_string()));
    }
    if username.is_some() || link.is_some() {
        if kind != "password" {
            return Err(failure("--username 和 --url 只适用于 password 类型").into());
        }
        if let Some(username) = username {
            map.insert("username".into(), Value::String(username));
        }
        if let Some(link) = link {
            map.insert("url".into(), Value::String(link));
        }
    }
    Ok(map)
}

pub(crate) async fn run(client: &Client, server: &Url, action: VaultAction) -> Result<()> {
    match action {
        VaultAction::Status => print(
            &send(
                client,
                server,
                Method::GET,
                url(server, &["status"])?,
                None,
                None,
            )
            .await?
            .unwrap_or_default(),
        ),
        VaultAction::List {
            query,
            folder,
            tag,
            trashed,
            page,
        } => {
            let body = json!({ "query": query, "folder": folder, "tag": tag, "page": page, "pageSize": 100,
                "state": if trashed { "trashed" } else { "active" } });
            print(
                &send(
                    client,
                    server,
                    Method::POST,
                    url(server, &["items", "search"])?,
                    Some(&body),
                    None,
                )
                .await?
                .unwrap_or_default(),
            )
        }
        VaultAction::Show { item } => {
            let item = id(&item)?;
            let detail = send(
                client,
                server,
                Method::GET,
                url(server, &["items", item])?,
                None,
                None,
            )
            .await?;
            let versions = send(
                client,
                server,
                Method::GET,
                url(server, &["items", item, "versions"])?,
                None,
                None,
            )
            .await?;
            print(&json!({ "item": detail, "versions": versions }))
        }
        VaultAction::Diff {
            item,
            version,
            target,
        } => {
            let mut address = url(
                server,
                &[
                    "items",
                    id(&item)?,
                    "versions",
                    &version.to_string(),
                    "diff",
                ],
            )?;
            if let Some(target) = target {
                address
                    .query_pairs_mut()
                    .append_pair("target", &target.to_string());
            }
            print(
                &send(client, server, Method::GET, address, None, None)
                    .await?
                    .unwrap_or_default(),
            )
        }
        VaultAction::Create {
            kind,
            title,
            folder,
            tags,
            username,
            url: link,
            value,
        } => {
            let secret = value.read(io::stdin().lock())?.ok_or_else(|| {
                failure("需要 --value-stdin、--value-env、--value-file 或 --generate 之一")
            })?;
            let body = json!({ "type": kind.as_api(), "title": title, "folder": folder, "tags": tags,
                "fields": fields(kind.as_api(), Some(secret), username, link)? });
            print(
                &send(
                    client,
                    server,
                    Method::POST,
                    url(server, &["items"])?,
                    Some(&body),
                    None,
                )
                .await?
                .unwrap_or_default(),
            )
        }
        VaultAction::Update {
            item,
            title,
            folder,
            tags,
            clear_tags,
            username,
            url: link,
            value,
        } => {
            let item = id(&item)?;
            let detail = send(
                client,
                server,
                Method::GET,
                url(server, &["items", item])?,
                None,
                None,
            )
            .await?
            .unwrap_or_default();
            let kind = detail["type"]
                .as_str()
                .ok_or_else(|| failure("机密库响应无效"))?
                .to_string();
            let revision = detail["revision"]
                .as_i64()
                .ok_or_else(|| failure("机密库响应无效"))?;
            let mut body = Map::new();
            if let Some(title) = title {
                body.insert("title".into(), json!(title));
            }
            if let Some(folder) = folder {
                body.insert("folder".into(), json!(folder));
            }
            if clear_tags || !tags.is_empty() {
                body.insert("tags".into(), json!(tags));
            }
            let fields = fields(&kind, value.read(io::stdin().lock())?, username, link)?;
            if !fields.is_empty() {
                body.insert("fields".into(), Value::Object(fields));
            }
            if body.is_empty() {
                return Err(failure("没有需要更新的内容").into());
            }
            let body = Value::Object(body);
            print(
                &send(
                    client,
                    server,
                    Method::PATCH,
                    url(server, &["items", item])?,
                    Some(&body),
                    Some(revision),
                )
                .await?
                .unwrap_or_default(),
            )
        }
        action @ (VaultAction::Disable { .. }
        | VaultAction::Enable { .. }
        | VaultAction::Trash { .. }
        | VaultAction::Restore { .. }) => {
            let (item, method, suffix) = match &action {
                VaultAction::Disable { item } => (item, Method::POST, Some("disable")),
                VaultAction::Enable { item } => (item, Method::POST, Some("enable")),
                VaultAction::Trash { item } => (item, Method::DELETE, None),
                VaultAction::Restore { item } => (item, Method::POST, Some("restore")),
                _ => unreachable!(),
            };
            let item = id(item)?;
            let revision = current_revision(client, server, item).await?;
            let mut segments = vec!["items", item];
            segments.extend(suffix);
            print(
                &send(
                    client,
                    server,
                    method,
                    url(server, &segments)?,
                    None,
                    Some(revision),
                )
                .await?
                .unwrap_or_default(),
            )
        }
        VaultAction::Import {
            source,
            tags,
            dry_run,
        } => {
            let (entries, skipped) = entries(&source, &tags)?;
            let path = if dry_run { "compare" } else { "import" };
            let mut results = Vec::new();
            for chunk in entries.chunks(BATCH) {
                let body = json!({ "entries": chunk });
                let reply = send(
                    client,
                    server,
                    Method::POST,
                    url(server, &[path])?,
                    Some(&body),
                    None,
                )
                .await?
                .unwrap_or_default();
                results.extend(reply["results"].as_array().cloned().unwrap_or_default());
            }
            if dry_run {
                for row in &mut results {
                    let planned = match row["status"].as_str() {
                        Some("missing") => "would_create",
                        Some("drift") => "would_update",
                        Some("match") => "unchanged",
                        other => other.unwrap_or("unknown"),
                    };
                    row["status"] = json!(planned);
                    if let Some(map) = row.as_object_mut() {
                        map.remove("fields");
                    }
                }
            }
            print(&json!({ "dryRun": dry_run, "results": results, "skippedEmpty": skipped }))
        }
        VaultAction::Compare { source } => {
            let (entries, skipped) = entries(&source, &[])?;
            let mut results = Vec::new();
            for chunk in entries.chunks(BATCH) {
                let body = json!({ "entries": chunk });
                let reply = send(
                    client,
                    server,
                    Method::POST,
                    url(server, &["compare"])?,
                    Some(&body),
                    None,
                )
                .await?
                .unwrap_or_default();
                results.extend(reply["results"].as_array().cloned().unwrap_or_default());
            }
            print(&json!({ "results": results, "skippedEmpty": skipped }))
        }
        VaultAction::InspectSource { from_dotenv } => {
            let entries = read_dotenv(&from_dotenv)?;
            let keys: Vec<_> = entries
                .iter()
                .map(|(k, v)| json!({ "key": k, "empty": v.is_empty() }))
                .collect();
            print(&json!({ "keys": keys }))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use clap::{CommandFactory, Parser};

    #[derive(Parser)]
    struct Cli {
        #[command(subcommand)]
        action: VaultAction,
    }

    #[test]
    fn arguments_require_one_value_source() {
        Cli::command().debug_assert();
        let parse = |args: &[&str]| Cli::try_parse_from([&["vault"], args].concat());
        assert!(parse(&["create", "--type", "token", "--title", "A", "--generate"]).is_ok());
        assert!(
            parse(&[
                "create",
                "--type",
                "token",
                "--title",
                "A",
                "--value-stdin",
                "--generate"
            ])
            .is_err()
        );
        assert!(
            parse(&[
                "create", "--type", "token", "--title", "A", "--length", "40"
            ])
            .is_err()
        );
        assert!(parse(&["update", "x", "--tag", "a", "--clear-tags"]).is_err());
        let import = parse(&[
            "import",
            "--from-dotenv",
            ".env",
            "--key",
            "A",
            "--type",
            "text",
            "--dry-run",
        ])
        .unwrap();
        assert!(matches!(
            import.action,
            VaultAction::Import { dry_run: true, .. }
        ));
        assert!(parse(&["compare", "--from-dotenv", ".env"]).is_ok());
    }
    #[test]
    fn dotenv_parses_quotes_comments_and_duplicates() {
        let parsed = parse_dotenv(
            "# comment\nexport A=1\nB=\"x y\\n\" \nC='lit #'\nD=plain # note\nE=\nA=2\n",
        )
        .unwrap();
        let view: Vec<_> = parsed
            .iter()
            .map(|(k, v)| (k.as_str(), v.as_str()))
            .collect();
        assert_eq!(
            view,
            [
                ("A", "2"),
                ("B", "x y\n"),
                ("C", "lit #"),
                ("D", "plain"),
                ("E", "")
            ]
        );
        assert!(parse_dotenv("NOEQUALS\n").is_err());
        assert!(parse_dotenv("BAD KEY=1\n").is_err());
        assert!(parse_dotenv("A=\"open\n").is_err());
    }

    #[test]
    fn generated_values_and_keys_are_well_formed() {
        let value = generate(40).unwrap();
        assert_eq!(value.len(), 40);
        assert!(
            value
                .chars()
                .all(|c| c.is_ascii_alphanumeric() || c == '-' || c == '_')
        );
        assert!(looks_like_uuid(&operation_key().unwrap()));
    }

    #[test]
    fn stdin_value_strips_one_newline_and_rejects_empty() {
        let source = ValueSource {
            value_stdin: true,
            ..Default::default()
        };
        assert_eq!(
            source.read("abc\r\n".as_bytes()).unwrap().unwrap().as_str(),
            "abc"
        );
        assert!(source.read("\n".as_bytes()).is_err());
        assert!(
            ValueSource::default()
                .read("x".as_bytes())
                .unwrap()
                .is_none()
        );
    }

    #[test]
    fn username_only_applies_to_passwords() {
        assert!(fields("token", None, Some("u".into()), None).is_err());
        let map = fields(
            "password",
            Some(Zeroizing::new("p".into())),
            Some("u".into()),
            None,
        )
        .unwrap();
        assert_eq!(map.len(), 2);
    }
}
