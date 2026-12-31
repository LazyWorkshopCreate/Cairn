use std::{
    collections::{BTreeMap, HashSet},
    error::Error,
    fs::{self, OpenOptions, TryLockError},
    io,
    path::{Path, PathBuf},
    sync::Arc,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

use clap::{Parser, Subcommand, ValueEnum};
use keyring::Entry;
use reqwest::{Client, RequestBuilder, Response, Url, header};
use serde::{Deserialize, Serialize};
use serde_json::Value;

mod agent_rules;
mod diagnostics;
mod download;
mod external_login;
mod raw_body;
mod shares;
mod task_attachment;
mod transport;
mod vault;
mod wsl_credential;

pub(crate) type Result<T> = std::result::Result<T, Box<dyn Error + Send + Sync>>;
const CLIENT_ID: &str = "cairn-cli";
const CLI_VERSION: &str = env!("CARGO_PKG_VERSION");
const DEFAULT_FALLBACK_SERVER: &str = "http://127.0.0.1:18760";
const UPDATE_CHECK_TIMEOUT: Duration = Duration::from_secs(5);
const PASSIVE_UPDATE_TIMEOUT: Duration = Duration::from_millis(1500);
const UPDATE_CACHE_TTL_SECS: u64 = 24 * 60 * 60;
const MAX_LOCAL_MANIFEST_BYTES: u64 = 16 * 1024;
const MAX_UPDATE_CACHE_BYTES: u64 = 256 * 1024;
const MAX_CLI_CONFIG_BYTES: u64 = 16 * 1024;
const REFRESH_HTTP_TIMEOUT: Duration = Duration::from_secs(15);
const REFRESH_LOCK_TIMEOUT: Duration = Duration::from_secs(20);
const REFRESH_LOCK_POLL_INTERVAL: Duration = Duration::from_millis(25);
const MAX_TREE_NODES: usize = 5000;
const DEFAULT_MAX_TREE_DEPTH: usize = 64;

tokio::task_local! {
    static CURRENT_SERVER_SOURCE: ServerSource;
}

fn current_server_source() -> ServerSource {
    CURRENT_SERVER_SOURCE
        .try_with(|source| *source)
        .unwrap_or(ServerSource::Explicit)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
enum ServerSource {
    #[default]
    Explicit,
    SavedConfig,
    LocalFallback,
}

#[derive(Debug, Clone)]
struct ResolvedServer {
    url: Url,
    source: ServerSource,
    addresses: Vec<std::net::SocketAddr>,
}

#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct CliConfig {
    #[serde(default)]
    default_server: Option<String>,
}

#[derive(Parser)]
#[command(name = "cairn", version, about = "Cairn CLI")]
struct Args {
    #[arg(long, env = "CAIRN_URL", global = true)]
    server: Option<String>,
    /// Consent to HTTP for this private origin. Pairing persists the consent.
    #[arg(long, global = true)]
    allow_private_http: bool,
    #[command(subcommand)]
    command: Command,
}

#[derive(Subcommand)]
enum Command {
    Auth {
        #[command(subcommand)]
        action: AuthAction,
    },
    Workspaces,
    Tree {
        workspace: String,
        /// Optional parent node UUID.
        #[arg(long, value_name = "NODE_ID")]
        parent: Option<String>,
        /// Recursively fetch children of every node with hasChildren == true.
        #[arg(short, long)]
        recursive: bool,
        /// Maximum traversal depth (1 = direct children; implies --recursive).
        #[arg(long, value_name = "N", value_parser = clap::builder::RangedI64ValueParser::<usize>::new().range(1..=64))]
        max_depth: Option<usize>,
        /// Filter by node kind (repeatable, case-insensitive).
        #[arg(long, value_enum, ignore_case = true)]
        kind: Vec<TreeKind>,
        /// Output format.
        #[arg(long, value_enum, ignore_case = true, default_value_t = TreeFormat::Json)]
        format: TreeFormat,
    },
    /// Audit workspace internal links, media references, and backlinks.
    LinkAudit {
        workspace: String,
        /// Optional subtree root node UUID (mutually exclusive with --node).
        #[arg(long, value_name = "NODE_ID", conflicts_with = "node")]
        root: Option<String>,
        /// Optional single Markdown/HTML document node UUID.
        #[arg(long, value_name = "NODE_ID")]
        node: Option<String>,
        /// Include validLinks and backlinks arrays in the response.
        #[arg(long)]
        include_valid: bool,
        /// Maximum returned brokenLinks (and validLinks when --include-valid).
        #[arg(long, value_name = "N", value_parser = clap::builder::RangedI64ValueParser::<usize>::new().range(1..=1000))]
        limit: Option<usize>,
        /// Output format.
        #[arg(long, value_enum, ignore_case = true, default_value_t = LinkAuditFormat::Json)]
        format: LinkAuditFormat,
    },
    /// Download a document by root-relative path or by deep-link node UUID.
    #[command(group(clap::ArgGroup::new("source").required(true).args(["path", "node"])))]
    Get {
        workspace: String,
        /// Root-relative file path.
        path: Option<String>,
        /// File node UUID from a deep link (mutually exclusive with <path>).
        #[arg(long, group = "source")]
        node: Option<String>,
        #[arg(long)]
        output: Option<PathBuf>,
    },
    Put {
        workspace: String,
        path: String,
        source: PathBuf,
        #[arg(long)]
        if_match: Option<String>,
        #[arg(long)]
        create: bool,
    },
    Node {
        workspace: String,
        node: String,
    },
    Delete {
        workspace: String,
        node: String,
        #[arg(long)]
        if_match: String,
    },
    Search {
        query: Option<String>,
        #[arg(long, value_enum, ignore_case = true)]
        kind: Option<SearchKind>,
        #[arg(long)]
        tag: Option<String>,
        #[arg(long, value_parser = clap::value_parser!(u16).range(1..=50))]
        limit: Option<u16>,
        #[arg(long)]
        cursor: Option<String>,
    },
    Sites {
        #[command(subcommand)]
        action: Option<shares::SiteAction>,
    },
    Shares {
        #[command(subcommand)]
        action: shares::KnowledgeAction,
    },
    /// Manage vault items after the owner grants this device in the Web vault. Never reads values.
    Vault {
        #[command(subcommand)]
        action: vault::VaultAction,
    },
    Publish {
        site: String,
        source: PathBuf,
        #[arg(long)]
        if_release: Option<String>,
        #[arg(long)]
        create: bool,
    },
    /// List the project tree or read a single project.
    Projects {
        project: Option<String>,
    },
    /// List project requirements or read a single requirement.
    Requirements {
        project: String,
        requirement: Option<String>,
    },
    /// List project tasks or read a single task.
    Tasks {
        project: String,
        task: Option<String>,
    },
    /// Read a project's workflow.
    #[command(visible_alias = "workflow")]
    Workflows {
        project: String,
    },
    /// List software releases or read a single release.
    Releases {
        project: String,
        release: Option<String>,
    },
    /// Read the analytics catalog or list saved reports and dashboards.
    Analytics {
        project: String,
        #[arg(value_enum, default_value_t = AnalyticsView::Catalog)]
        view: AnalyticsView,
    },
    /// Call a management API and print its JSON response using the current device authorization.
    Request(RequestArgs),
    /// Upload, download or cancel staged task attachments.
    TaskAttachment {
        #[command(subcommand)]
        action: task_attachment::Action,
    },
    /// Manage document discussions and comments.
    Discussions {
        #[command(subcommand)]
        action: DiscussionsAction,
    },
    /// List version history revisions of a file node.
    Revisions {
        workspace: String,
        node: String,
        #[arg(long, default_value_t = 30)]
        limit: usize,
        #[arg(long)]
        before: Option<i32>,
    },
    /// Download raw content of a historical revision (UUID, or vN/N with --node).
    #[command(name = "revision-get")]
    RevisionGet {
        workspace: String,
        revision: String,
        #[arg(long)]
        node: Option<String>,
        #[arg(long)]
        output: Option<PathBuf>,
    },
    /// Compare two revisions of a file node and print Unified Diff or JSON.
    Diff {
        workspace: String,
        node: String,
        #[arg(long)]
        base: String,
        #[arg(long)]
        target: Option<String>,
        #[arg(long, value_enum, default_value_t = DiffMode::Full)]
        mode: DiffMode,
        #[arg(long, default_value_t = 3)]
        context_lines: usize,
        #[arg(long)]
        json: bool,
    },
    /// Forward-restore a file node to an earlier revision using --if-match ETag.
    Restore {
        workspace: String,
        node: String,
        revision: String,
        #[arg(long)]
        if_match: String,
        #[arg(long)]
        note: Option<String>,
    },
    /// Check for CLI / Skill package updates.
    Update {
        #[command(subcommand)]
        action: UpdateAction,
    },
    /// Read or manage resource Agent instructions and rule templates.
    AgentRules {
        #[command(subcommand)]
        action: Box<agent_rules::Action>,
    },
}

#[derive(clap::Args)]
struct RequestArgs {
    #[arg(ignore_case = true)]
    method: ApiMethod,
    /// Same-origin API path beginning with /v1/; query parameters are allowed.
    path: String,
    /// JSON file to send, or - to read JSON from standard input.
    #[arg(long)]
    body_file: Option<PathBuf>,
    /// Raw binary file to send, or - to read bytes from standard input.
    #[arg(long, conflicts_with = "body_file")]
    body_file_raw: Option<PathBuf>,
    /// Content-Type for --body-file-raw (defaults to application/octet-stream).
    #[arg(long, requires = "body_file_raw")]
    content_type: Option<header::HeaderValue>,
    #[arg(long)]
    if_match: Option<String>,
    #[arg(long)]
    if_none_match: Option<String>,
    /// Write a single JSON status/ETag/Link metadata object to stderr on success.
    #[arg(long)]
    response_meta: bool,
    /// Write the raw response body to a local file, or - for stdout.
    #[arg(long)]
    output: Option<PathBuf>,
}

#[derive(Subcommand)]
enum UpdateAction {
    /// Check whether a newer Skill / CLI package is available on the configured server.
    Check {
        /// Print structured JSON output to stdout.
        #[arg(long)]
        json: bool,
    },
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, ValueEnum)]
enum SearchKind {
    Workspace,
    Project,
    Requirement,
    Task,
    Document,
    Markdown,
    Html,
    Image,
    Asset,
    Site,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, ValueEnum)]
enum TreeKind {
    Folder,
    Markdown,
    Html,
    Image,
    Asset,
}

impl TreeKind {
    fn code(self) -> i32 {
        match self {
            Self::Folder => 0,
            Self::Markdown => 1,
            Self::Html => 2,
            Self::Image => 3,
            Self::Asset => 4,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, ValueEnum)]
enum TreeFormat {
    Json,
    Tree,
    Paths,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, ValueEnum)]
enum LinkAuditFormat {
    Json,
    Summary,
}

impl SearchKind {
    fn as_query(self) -> &'static str {
        match self {
            Self::Workspace => "workspace",
            Self::Project => "project",
            Self::Requirement => "requirement",
            Self::Task => "task",
            Self::Document => "document",
            Self::Markdown => "markdown",
            Self::Html => "html",
            Self::Image => "image",
            Self::Asset => "asset",
            Self::Site => "site",
        }
    }
}

#[derive(Clone, Copy, ValueEnum)]
enum DiffMode {
    Full,
    Summary,
    Patch,
    Blocks,
}

impl DiffMode {
    fn as_query(self) -> &'static str {
        match self {
            Self::Full => "full",
            Self::Summary => "summary",
            Self::Patch => "patch",
            Self::Blocks => "blocks",
        }
    }
}

#[derive(Clone, Copy, ValueEnum)]
enum AnalyticsView {
    Catalog,
    Reports,
    Dashboards,
}

impl AnalyticsView {
    fn segment(self) -> &'static str {
        match self {
            Self::Catalog => "catalog",
            Self::Reports => "reports",
            Self::Dashboards => "dashboards",
        }
    }
}

#[derive(Subcommand)]
enum DiscussionsAction {
    List {
        workspace: String,
        node: String,
        /// Revision GUID whose discussions to list; defaults to the node's current revision.
        #[arg(long)]
        revision: Option<String>,
    },
    Get {
        workspace: String,
        node: String,
        thread: String,
    },
    /// Soft-delete a discussion comment using its current ETag.
    DeleteComment {
        workspace: String,
        node: String,
        thread: String,
        comment: String,
        #[arg(long)]
        if_match: String,
        #[arg(long)]
        confirm_moderation: bool,
    },
}

#[derive(Clone, Copy, ValueEnum)]
enum ApiMethod {
    Get,
    Post,
    Put,
    Patch,
    Delete,
}

impl ApiMethod {
    fn as_reqwest(self) -> reqwest::Method {
        match self {
            Self::Get => reqwest::Method::GET,
            Self::Post => reqwest::Method::POST,
            Self::Put => reqwest::Method::PUT,
            Self::Patch => reqwest::Method::PATCH,
            Self::Delete => reqwest::Method::DELETE,
        }
    }
}

#[derive(Subcommand)]
enum AuthAction {
    /// Sign in through your browser using a configured external identity provider.
    Login {
        /// Preferred external provider slug (optional).
        #[arg(long)]
        provider: Option<String>,
        /// Display name for this CLI device authorization.
        #[arg(long)]
        device_name: Option<String>,
        /// Do not auto-open a browser; use manual one-time code entry.
        #[arg(long)]
        no_browser: bool,
    },
    #[command(group(clap::ArgGroup::new("pairing_code").required(true).args(["code_stdin", "code_env", "code"])))]
    Pair {
        #[arg(long)]
        code_stdin: bool,
        #[arg(long)]
        code_env: Option<String>,
        #[arg(long, hide = true)]
        code: Option<String>,
        #[arg(long)]
        device_name: Option<String>,
    },
    Status,
    Logout,
}

#[derive(Deserialize)]
struct TokenReply {
    access_token: String,
    refresh_token: String,
    expires_in: u64,
}

#[derive(Serialize, Deserialize)]
struct StoredToken {
    access_token: String,
    refresh_token: String,
    expires_at: u64,
    instance_id: String,
}

fn main() {
    #[cfg(windows)]
    {
        // Windows gives the process entry thread a smaller stack than the CLI's
        // nested command parsing and debug async dispatch can require.
        let command = std::thread::Builder::new()
            .name("cairn".into())
            .stack_size(4 * 1024 * 1024)
            .spawn(run_main)
            .expect("start the CLI command thread");
        if let Err(panic) = command.join() {
            std::panic::resume_unwind(panic);
        }
    }
    #[cfg(not(windows))]
    run_main();
}

#[tokio::main]
async fn run_main() {
    let args = Args::try_parse().unwrap_or_else(|error| {
        let explicit_code = std::env::args_os().any(|arg| {
            let arg = arg.to_string_lossy();
            arg == "--code" || arg.starts_with("--code=")
        });
        if explicit_code && error.use_stderr() {
            eprintln!("配对参数无效，请查看 cairn auth pair --help");
            std::process::exit(2);
        }
        error.exit();
    });
    let command_label = command_label(&args.command);
    let explicit_server = args.server.clone();
    let resolved_server = resolve_server(explicit_server.as_deref(), args.allow_private_http);
    let server_display = match &resolved_server {
        Ok(resolved) => resolved.url.as_str().to_string(),
        Err(_) => String::new(),
    };
    let request_id = diagnostics::new_request_id();
    let outcome = match resolved_server {
        Ok(resolved) => {
            CURRENT_SERVER_SOURCE
                .scope(resolved.source, async {
                    let run =
                        Box::pin(run(args, resolved.url.clone(), &command_label, &request_id));
                    if resolved.url.scheme() == "http" {
                        transport::HTTP_ORIGIN
                            .scope((resolved.url, resolved.addresses), run)
                            .await
                    } else {
                        run.await
                    }
                })
                .await
        }
        Err(error) => Err(error),
    };
    if let Err(error) = outcome {
        if let Some(http) = error.downcast_ref::<ApiHttpError>() {
            diagnostics::record_cli_failure(
                CLI_VERSION,
                &server_display,
                &command_label,
                &request_id,
                Some(http.status.as_u16()),
                "http_error",
                http.body.clone(),
            );
            eprintln!("{}", http.body);
        } else {
            match error.downcast::<reqwest::Error>() {
                Ok(network) => {
                    let status_code = network.status().map(|s| s.as_u16());
                    let msg = network.without_url().to_string();
                    diagnostics::record_cli_failure(
                        CLI_VERSION,
                        &server_display,
                        &command_label,
                        &request_id,
                        status_code,
                        "network_error",
                        serde_json::json!({ "message": msg }),
                    );
                    eprintln!("请求失败：{msg} (requestId={request_id})");
                }
                Err(local) => {
                    let msg = local.to_string();
                    diagnostics::record_cli_failure(
                        CLI_VERSION,
                        &server_display,
                        &command_label,
                        &request_id,
                        None,
                        "local_error",
                        serde_json::json!({ "message": msg }),
                    );
                    eprintln!("错误：{msg}");
                }
            }
        }
        std::process::exit(1);
    }
}

fn command_label(command: &Command) -> String {
    match command {
        Command::Auth { action } => match action {
            AuthAction::Login { .. } => "auth login".into(),
            AuthAction::Pair { .. } => "auth pair".into(),
            AuthAction::Status => "auth status".into(),
            AuthAction::Logout => "auth logout".into(),
        },
        Command::Workspaces => "workspaces".into(),
        Command::Tree { .. } => "tree".into(),
        Command::LinkAudit { .. } => "link-audit".into(),
        Command::Get { .. } => "get".into(),
        Command::Put { .. } => "put".into(),
        Command::Node { .. } => "node".into(),
        Command::Delete { .. } => "delete".into(),
        Command::Search { .. } => "search".into(),
        Command::Sites { .. } => "sites".into(),
        Command::Shares { .. } => "shares".into(),
        Command::Vault { action } => vault::action_label(action).into(),
        Command::Projects { .. } => "projects".into(),
        Command::Requirements { .. } => "requirements".into(),
        Command::Tasks { .. } => "tasks".into(),
        Command::Workflows { .. } => "workflows".into(),
        Command::Releases { .. } => "releases".into(),
        Command::Analytics { .. } => "analytics".into(),
        Command::Publish { .. } => "publish".into(),
        Command::Request(RequestArgs { method, .. }) => format!(
            "request {}",
            match method {
                ApiMethod::Get => "get",
                ApiMethod::Post => "post",
                ApiMethod::Put => "put",
                ApiMethod::Patch => "patch",
                ApiMethod::Delete => "delete",
            }
        ),
        Command::Discussions { .. } => "discussions".into(),
        Command::TaskAttachment { action } => task_attachment::action_label(action).into(),
        Command::Revisions { .. } => "revisions".into(),
        Command::RevisionGet { .. } => "revision-get".into(),
        Command::Diff { .. } => "diff".into(),
        Command::Restore { .. } => "restore".into(),
        Command::Update { .. } => "update check".into(),
        Command::AgentRules { action } => agent_rules::action_label(action).into(),
    }
}

async fn run(args: Args, server: Url, command_label: &str, request_id: &str) -> Result<()> {
    let passive_check = should_run_passive_update_check(&args.command);
    let client = transport::client_builder()
        .timeout(Duration::from_secs(60))
        .default_headers(diagnostics::default_headers(
            CLI_VERSION,
            command_label,
            request_id,
        ))
        .build()?;
    let stream_client = download::build_stream_client(command_label, request_id)?;
    let upload_client = download::build_upload_client(command_label, request_id)?;
    match args.command {
        Command::Auth { action } => match action {
            AuthAction::Login {
                provider,
                device_name,
                no_browser,
            } => {
                if current_server_source() != ServerSource::Explicit {
                    return Err(failure("登录需要 --server 或 CAIRN_URL").into());
                }
                external_login::login(
                    &client,
                    &server,
                    provider.as_deref(),
                    device_name.as_deref(),
                    no_browser,
                )
                .await?;
            }
            AuthAction::Pair {
                code_stdin,
                code_env,
                code,
                device_name,
            } => {
                if current_server_source() != ServerSource::Explicit {
                    return Err(failure("配对需要 --server 或 CAIRN_URL").into());
                }
                let code = match (code_stdin, code_env, code) {
                    (true, _, _) => read_secret(io::stdin().lock(), 256)?,
                    (_, Some(name), _) => {
                        std::env::var(name).map_err(|_| failure("无法读取配对环境变量"))?
                    }
                    (_, _, Some(code)) => code,
                    _ => unreachable!("clap requires one pairing code source"),
                };
                pair(&client, &server, &code, device_name.as_deref()).await?;
            }
            AuthAction::Status => {
                let url = endpoint(&server, &["v1", "auth", "me"])?;
                print_json(
                    send_authed(&client, &server, |token| {
                        Ok(client.get(url.clone()).bearer_auth(token))
                    })
                    .await?,
                )
                .await?;
            }
            AuthAction::Logout => {
                let store = build_token_store(&server)?;
                logout_with_store(&client, &server, &store).await?;
            }
        },
        Command::Workspaces => {
            let url = endpoint(&server, &["v1", "workspaces"])?;
            print_json(
                send_authed(&client, &server, |token| {
                    Ok(client.get(url.clone()).bearer_auth(token))
                })
                .await?,
            )
            .await?;
        }
        Command::Tree {
            workspace,
            parent,
            recursive,
            max_depth,
            kind,
            format,
        } => {
            validate_tree_parent(parent.as_deref())?;
            let store = build_token_store(&server)?;
            let options = TreeOptions {
                parent,
                recursive,
                max_depth,
                kinds: kind,
                format,
            };
            if is_tree_fast_path(&options) {
                execute_tree_fast_path(&client, &server, &store, &workspace).await?;
            } else {
                run_tree(
                    &client,
                    &server,
                    &store,
                    &workspace,
                    &options,
                    MAX_TREE_NODES,
                )
                .await?;
            }
        }
        Command::LinkAudit {
            workspace,
            root,
            node,
            include_valid,
            limit,
            format,
        } => {
            if let Some(root) = root.as_deref()
                && !looks_like_uuid(root)
            {
                return Err(failure("--root 必须使用 UUID").into());
            }
            if let Some(node) = node.as_deref()
                && !looks_like_uuid(node)
            {
                return Err(failure("--node 必须使用 UUID").into());
            }
            let url = link_audit_url(
                &server,
                &workspace,
                root.as_deref(),
                node.as_deref(),
                include_valid,
                limit,
            )?;
            let response = send_authed(&client, &server, |token| {
                Ok(client.get(url.clone()).bearer_auth(token))
            })
            .await?;
            if format == LinkAuditFormat::Json {
                print_json(response).await?;
            } else {
                let body = download::read_response_body_idle(
                    response,
                    download::RESPONSE_BODY_IDLE_TIMEOUT,
                )
                .await?;
                let payload: Value = serde_json::from_slice(&body)?;
                let (stdout, warning) = format_link_audit_summary(&payload);
                print!("{stdout}");
                if let Some(warning) = warning {
                    eprintln!("{warning}");
                }
            }
        }
        Command::Get {
            workspace,
            path,
            node,
            output,
        } => {
            let url = match node {
                Some(node) => {
                    if !looks_like_uuid(&node) {
                        return Err(failure("--node 必须使用 UUID").into());
                    }
                    endpoint(
                        &server,
                        &[
                            "v1",
                            "workspaces",
                            &workspace,
                            "files",
                            "nodes",
                            &node,
                            "content",
                        ],
                    )?
                }
                None => file_url(&server, &workspace, path.as_deref().unwrap_or_default())?,
            };
            let mut response = send_authed(&stream_client, &server, |token| {
                Ok(stream_client.get(url.clone()).bearer_auth(token))
            })
            .await?;
            if let Some(etag) = response.headers().get(header::ETAG) {
                eprintln!("ETag: {}", etag.to_str()?);
            }
            // 流式下载（FA-15）：100 MiB 附件不再整体进入内存；落盘走同目录临时文件原子替换。
            let target = output
                .as_deref()
                .map(download::OutputTarget::from_path)
                .unwrap_or(download::OutputTarget::Stdout);
            download::stream_response_to_output(&mut response, target).await?;
        }
        Command::Put {
            workspace,
            path,
            source,
            if_match,
            create,
        } => {
            let url = file_url(&server, &workspace, &path)?;
            if create == if_match.is_some() {
                return Err(failure("指定 --create 或 --if-match ETag，且只能指定其一").into());
            }
            let content_type = file_type(&source)?;
            let source_meta = tokio::fs::metadata(&source).await?;
            if !source_meta.is_file() {
                return Err(failure("file_changed: 上传源必须是普通文件").into());
            }
            let expected_length = source_meta.len();
            let store = build_token_store(&server)?;
            let uploader = upload_client.clone();
            let builder_client = uploader.clone();
            let response =
                execute_authorized_upload_with_store(&uploader, &server, &store, move |token| {
                    let client = builder_client.clone();
                    let url = url.clone();
                    let source = source.clone();
                    let if_match = if_match.clone();
                    async move {
                        let mut request = client
                            .put(url)
                            .bearer_auth(token)
                            .header(header::CONTENT_TYPE, content_type);
                        if create {
                            request = request.header(header::IF_NONE_MATCH, "*");
                        } else {
                            request =
                                request.header(header::IF_MATCH, if_match.as_deref().unwrap());
                        }
                        // 流式上传（FA-15 / codex review R16）：文件不整体读入内存；若触发 401 续期重放会重新打开文件流。
                        let file = tokio::fs::File::open(&source).await?;
                        let current = file.metadata().await?;
                        if !current.is_file() || current.len() != expected_length {
                            return Err(
                                failure("file_changed: 上传源在重试前被替换或改变大小").into()
                            );
                        }
                        let reader = download::ExactLengthReader::new(file, expected_length);
                        let (body, eof) = download::upload_body_exact(reader, expected_length);
                        Ok((
                            request
                                .header(header::CONTENT_LENGTH, expected_length)
                                .body(body),
                            eof,
                        ))
                    }
                })
                .await?;
            print_json(response).await?;
        }
        Command::Node { workspace, node } => {
            let url = endpoint(
                &server,
                &["v1", "workspaces", &workspace, "files", "nodes", &node],
            )?;
            let existing = send_authed(&client, &server, |token| {
                Ok(client.get(url.clone()).bearer_auth(token))
            })
            .await?;
            if let Some(etag) = existing.headers().get(header::ETAG) {
                eprintln!("ETag: {}", etag.to_str()?);
            }
            print_json(existing).await?;
        }
        Command::Delete {
            workspace,
            node,
            if_match,
        } => {
            let url = endpoint(
                &server,
                &["v1", "workspaces", &workspace, "files", "nodes", &node],
            )?;
            send_authed(&client, &server, |token| {
                Ok(client
                    .delete(url.clone())
                    .bearer_auth(token)
                    .header(header::IF_MATCH, &if_match))
            })
            .await?;
            println!("已删除。");
        }
        Command::Search {
            query,
            kind,
            tag,
            limit,
            cursor,
        } => {
            let url = build_search_url(
                &server,
                query.as_deref(),
                kind,
                tag.as_deref(),
                limit,
                cursor.as_deref(),
            )?;
            print_json(
                send_authed(&client, &server, |token| {
                    Ok(client.get(url.clone()).bearer_auth(token))
                })
                .await?,
            )
            .await?;
        }
        Command::Sites { action } => {
            shares::sites(&client, &server, action.unwrap_or(shares::SiteAction::List)).await?;
        }
        Command::Shares { action } => {
            shares::knowledge(&client, &server, action).await?;
        }
        Command::Vault { action } => {
            vault::run(&client, &server, action).await?;
        }
        Command::Publish {
            site,
            source,
            if_release,
            create,
        } => {
            if create == if_release.is_some() {
                return Err(
                    failure("指定 --create 或 --if-release 发布版本 ID，且只能指定其一").into(),
                );
            }
            let expected_if_match = match if_release {
                Some(release) => {
                    if release.len() != 36
                        || !release.chars().all(|c| c.is_ascii_hexdigit() || c == '-')
                    {
                        return Err(failure("发布版本 ID 必须是 UUID").into());
                    }
                    Some(format!("\"{}\"", release.replace('-', "")))
                }
                None => None,
            };
            let url = endpoint(&server, &["v1", "sites", &site, "releases"])?;
            let content_type = site_type(&source)?;
            let source_meta = tokio::fs::metadata(&source).await?;
            if !source_meta.is_file() {
                return Err(failure("file_changed: 上传源必须是普通文件").into());
            }
            let expected_length = source_meta.len();
            let store = build_token_store(&server)?;
            let uploader = upload_client.clone();
            let builder_client = uploader.clone();
            let response =
                execute_authorized_upload_with_store(&uploader, &server, &store, move |token| {
                    let client = builder_client.clone();
                    let url = url.clone();
                    let source = source.clone();
                    let expected_if_match = expected_if_match.clone();
                    async move {
                        let mut request = client
                            .post(url)
                            .bearer_auth(token)
                            .header(header::CONTENT_TYPE, content_type);
                        if let Some(if_match) = expected_if_match {
                            request = request.header(header::IF_MATCH, if_match);
                        } else {
                            request = request.header(header::IF_NONE_MATCH, "*");
                        }
                        let file = tokio::fs::File::open(&source).await?;
                        let current = file.metadata().await?;
                        if !current.is_file() || current.len() != expected_length {
                            return Err(
                                failure("file_changed: 上传源在重试前被替换或改变大小").into()
                            );
                        }
                        let reader = download::ExactLengthReader::new(file, expected_length);
                        let (body, eof) = download::upload_body_exact(reader, expected_length);
                        Ok((
                            request
                                .header(header::CONTENT_LENGTH, expected_length)
                                .body(body),
                            eof,
                        ))
                    }
                })
                .await?;
            print_json(response).await?;
        }
        Command::Projects { project } => {
            read_resource(
                &client,
                &server,
                &["v1", "projects", project.as_deref().unwrap_or("tree")],
                None,
            )
            .await?;
        }
        Command::Requirements {
            project,
            requirement,
        } => {
            read_resource(
                &client,
                &server,
                &["v1", "projects", &project, "requirements"],
                requirement.as_deref(),
            )
            .await?;
        }
        Command::Tasks { project, task } => {
            read_resource(
                &client,
                &server,
                &["v1", "projects", &project, "tasks"],
                task.as_deref(),
            )
            .await?;
        }
        Command::Workflows { project } => {
            read_resource(
                &client,
                &server,
                &["v1", "projects", &project, "workflow"],
                None,
            )
            .await?;
        }
        Command::Releases { project, release } => {
            read_resource(
                &client,
                &server,
                &["v1", "projects", &project, "software-releases"],
                release.as_deref(),
            )
            .await?;
        }
        Command::Analytics { project, view } => {
            read_resource(
                &client,
                &server,
                &["v1", "projects", &project, "analytics", view.segment()],
                None,
            )
            .await?;
        }
        Command::Request(args) => {
            Box::pin(run_request(
                &client,
                &stream_client,
                &upload_client,
                &server,
                args,
            ))
            .await?
        }
        Command::TaskAttachment { action } => {
            Box::pin(task_attachment::run(
                &stream_client,
                &upload_client,
                &server,
                action,
            ))
            .await?
        }
        Command::Discussions { action } => match action {
            DiscussionsAction::List {
                workspace,
                node,
                revision,
            } => {
                let store = build_token_store(&server)?;
                let rev = resolve_discussions_revision_with_store(
                    &client,
                    &server,
                    &store,
                    &workspace,
                    &node,
                    revision.as_deref(),
                )
                .await?;
                let url = discussions_list_url(&server, &workspace, &node, &rev)?;
                print_json(
                    execute_authorized_with_store(&client, &server, &store, |token| {
                        let client = client.clone();
                        let url = url.clone();
                        async move { Ok(client.get(url).bearer_auth(token)) }
                    })
                    .await?,
                )
                .await?;
            }
            DiscussionsAction::Get {
                workspace,
                node,
                thread,
            } => {
                read_resource(
                    &client,
                    &server,
                    &[
                        "v1",
                        "workspaces",
                        &workspace,
                        "files",
                        "nodes",
                        &node,
                        "discussions",
                    ],
                    Some(&thread),
                )
                .await?;
            }
            DiscussionsAction::DeleteComment {
                workspace,
                node,
                thread,
                comment,
                if_match,
                confirm_moderation,
            } => {
                let url = comment_endpoint(
                    &server,
                    CommentTarget {
                        workspace: &workspace,
                        node: &node,
                        thread: &thread,
                        comment: &comment,
                    },
                )?;
                let response = send_authed(&client, &server, |token| {
                    Ok(build_delete_comment_request(
                        &client,
                        url.clone(),
                        token,
                        &if_match,
                        confirm_moderation,
                    ))
                })
                .await?;
                if response.status() != reqwest::StatusCode::NO_CONTENT {
                    print_json(response).await?;
                } else {
                    println!("评论已删除。");
                }
            }
        },
        Command::Revisions {
            workspace,
            node,
            limit,
            before,
        } => {
            let store = build_token_store(&server)?;
            let page = fetch_revisions_page(
                &client,
                &server,
                &store,
                &workspace,
                &node,
                limit.clamp(1, 100),
                before,
            )
            .await?;
            page.write_etag(io::stderr().lock())?;
            println!("{}", serde_json::to_string_pretty(&page.body)?);
        }
        Command::RevisionGet {
            workspace,
            revision,
            node,
            output,
        } => {
            let store = build_token_store(&server)?;
            let revision_id = match node {
                Some(ref node_id) => {
                    resolve_revision_id_with_store(
                        &client, &server, &store, &workspace, node_id, &revision,
                    )
                    .await?
                }
                None => match parse_revision_selector(&revision)? {
                    RevisionSelector::Id(id) => id,
                    RevisionSelector::Number(_) | RevisionSelector::Current => {
                        return Err(failure(
                            "使用版本号或 current 下载快照时请同时指定 --node <NODE_ID>",
                        )
                        .into());
                    }
                },
            };
            let url = endpoint(
                &server,
                &[
                    "v1",
                    "workspaces",
                    &workspace,
                    "revisions",
                    &revision_id,
                    "content",
                ],
            )?;
            let mut response =
                execute_authorized_with_store(&stream_client, &server, &store, |token| {
                    let client = stream_client.clone();
                    let url = url.clone();
                    async move { Ok(client.get(url).bearer_auth(token)) }
                })
                .await?;
            let target = output
                .as_deref()
                .map(download::OutputTarget::from_path)
                .unwrap_or(download::OutputTarget::Stdout);
            download::stream_response_to_output(&mut response, target).await?;
        }
        Command::Diff {
            workspace,
            node,
            base,
            target,
            mode,
            context_lines,
            json,
        } => {
            let store = build_token_store(&server)?;
            let value = execute_diff_with_store(
                &client,
                &server,
                &store,
                &workspace,
                &node,
                &base,
                target.as_deref(),
                mode,
                context_lines.clamp(0, 20),
            )
            .await?;
            if json {
                println!("{}", serde_json::to_string_pretty(&value)?);
            } else {
                println!("{}", format_diff_human(&value));
            }
        }
        Command::Restore {
            workspace,
            node,
            revision,
            if_match,
            note,
        } => {
            let store = build_token_store(&server)?;
            let value = execute_restore_with_store(
                &client,
                &server,
                &store,
                &workspace,
                &node,
                &revision,
                &if_match,
                note.as_deref(),
            )
            .await?;
            println!("{}", serde_json::to_string_pretty(&value)?);
        }
        Command::Update { action } => match action {
            UpdateAction::Check { json } => {
                let report = run_update_check(
                    &server,
                    current_skill_platform(),
                    CLI_VERSION,
                    read_local_manifest_commit().as_deref(),
                    default_update_cache_path().as_deref(),
                    now().unwrap_or(0),
                )
                .await?;
                write_update_check_output(&mut io::stdout().lock(), &report, json)?;
            }
        },
        Command::AgentRules { action } => {
            Box::pin(agent_rules::run(&client, &server, *action)).await?;
        }
    }
    if passive_check
        && !is_passive_update_check_disabled()
        && let Some(notice) = passive_update_check(
            &server,
            current_skill_platform(),
            CLI_VERSION,
            read_local_manifest_commit().as_deref(),
            default_update_cache_path().as_deref(),
            now().unwrap_or(0),
            PASSIVE_UPDATE_TIMEOUT,
        )
        .await
    {
        emit_passive_update_notice(&mut io::stderr().lock(), &notice);
    }
    Ok(())
}

async fn read_resource(
    client: &Client,
    server: &Url,
    collection: &[&str],
    item: Option<&str>,
) -> Result<()> {
    let mut url = endpoint(server, collection)?;
    if let Some(item) = item {
        url.path_segments_mut()
            .map_err(|_| failure("无效的资源地址"))?
            .push(item);
    }
    print_json(
        send_authed(client, server, |token| {
            Ok(client.get(url.clone()).bearer_auth(token))
        })
        .await?,
    )
    .await
}

fn discussions_list_url(server: &Url, workspace: &str, node: &str, revision: &str) -> Result<Url> {
    let mut url = endpoint(
        server,
        &[
            "v1",
            "workspaces",
            workspace,
            "files",
            "nodes",
            node,
            "discussions",
        ],
    )?;
    url.query_pairs_mut()
        .append_pair("revision", revision.trim());
    Ok(url)
}

async fn resolve_discussions_revision_with_store(
    client: &Client,
    server: &Url,
    store: &impl TokenStore,
    workspace: &str,
    node: &str,
    revision: Option<&str>,
) -> Result<String> {
    if let Some(value) = revision.map(str::trim).filter(|value| !value.is_empty()) {
        return Ok(value.to_string());
    }
    let meta_url = endpoint(
        server,
        &["v1", "workspaces", workspace, "files", "nodes", node],
    )?;
    let response = execute_authorized_with_store(client, server, store, |token| {
        let client = client.clone();
        let url = meta_url.clone();
        async move { Ok(client.get(url).bearer_auth(token)) }
    })
    .await?;
    let meta: Value = response.json().await?;
    meta.get("currentRevisionId")
        .and_then(Value::as_str)
        .filter(|value| !value.is_empty())
        .map(str::to_string)
        .ok_or_else(|| failure("该节点当前没有修订版本，请显式传入 --revision").into())
}

async fn run_request(
    client: &Client,
    stream_client: &Client,
    upload_client: &Client,
    server: &Url,
    args: RequestArgs,
) -> Result<()> {
    let RequestArgs {
        method,
        path,
        body_file,
        body_file_raw,
        content_type,
        if_match,
        if_none_match,
        response_meta,
        output,
    } = args;
    let url = api_url(server, &path)?;
    if matches!(method, ApiMethod::Get | ApiMethod::Delete) {
        if body_file_raw.is_some() {
            return Err(failure("GET 和 DELETE 请求不能包含二进制正文").into());
        }
        if body_file.is_some() {
            return Err(failure("GET 和 DELETE 请求不能包含 JSON 正文").into());
        }
    }
    if vault_path(&url) {
        return Err(failure("机密库接口只能通过专用的 cairn vault 命令访问").into());
    }
    let visitor_link = visitor_link_mutation(method, &url);
    if visitor_link && body_file_raw.is_some() {
        return Err(visitor_code_input_error().into());
    }
    let json_stdin = body_file
        .as_deref()
        .is_some_and(|file| file.as_os_str() == "-");
    let body = match body_file {
        Some(file) if file.as_os_str() == "-" => {
            let mut bytes = Vec::new();
            io::Read::read_to_end(&mut io::stdin(), &mut bytes)?;
            Some(bytes)
        }
        Some(file) => Some(tokio::fs::read(file).await?),
        None => None,
    };
    if let Some(ref bytes) = body {
        let json = serde_json::from_slice::<Value>(bytes)?;
        if visitor_link
            && !json_stdin
            && json.as_object().is_some_and(|fields| {
                fields
                    .keys()
                    .any(|key| key.eq_ignore_ascii_case("accessCode"))
            })
        {
            return Err(visitor_code_input_error().into());
        }
    }
    let raw = match body_file_raw {
        Some(source) => Some(raw_body::RawBody::from_argument(source).await?),
        None => None,
    };
    let content_type = content_type
        .unwrap_or_else(|| header::HeaderValue::from_static("application/octet-stream"));
    // Uploads use the dedicated upload client (no pre-header read timeout); downloads and
    // --output responses use the streaming client. Plain JSON requests keep the default client.
    let mut response = if let Some(raw) = raw.as_ref() {
        send_authed_upload_async(upload_client, server, |token| {
            let content_type = &content_type;
            let request = build_api_request(
                upload_client,
                url.clone(),
                &token,
                method,
                body.as_deref(),
                if_match.as_deref(),
                if_none_match.as_deref(),
            );
            async move {
                raw_body::stream_file_guarded(
                    request?.header(header::CONTENT_TYPE, content_type),
                    raw.path(),
                    None,
                )
                .await
            }
        })
        .await?
    } else {
        let active_client = if output.is_some() {
            stream_client
        } else {
            client
        };
        send_authed_async(active_client, server, |token| {
            let request = build_api_request(
                active_client,
                url.clone(),
                &token,
                method,
                body.as_deref(),
                if_match.as_deref(),
                if_none_match.as_deref(),
            );
            async move { request }
        })
        .await?
    };

    let status = response.status().as_u16();
    let etag = header_value(&response, header::ETAG);
    let link = header_value(&response, header::LINK);
    let content_type = header_value(&response, header::CONTENT_TYPE);
    let content_length =
        header_value(&response, header::CONTENT_LENGTH).and_then(|value| value.parse::<u64>().ok());
    let content_disposition = header_value(&response, header::CONTENT_DISPOSITION);

    if let Some(output) = output {
        let bytes_written = download::stream_response_to_output(
            &mut response,
            download::OutputTarget::from_path(&output),
        )
        .await?;
        if response_meta {
            eprintln!(
                "{}",
                serde_json::json!({
                    "status": status,
                    "etag": etag,
                    "link": link,
                    "contentType": content_type,
                    "contentLength": content_length,
                    "contentDisposition": content_disposition,
                    "bytesWritten": bytes_written,
                })
            );
        } else if let Some(etag) = etag {
            // stdout carries only file bytes when --output - is used; metadata stays on stderr.
            eprintln!("ETag: {etag}");
        }
        return Ok(());
    }

    if response_meta {
        eprintln!(
            "{}",
            serde_json::json!({
                "status": status,
                "etag": etag,
                "link": link,
                "contentType": content_type,
                "contentLength": content_length,
                "contentDisposition": content_disposition,
            })
        );
    } else if let Some(etag) = etag {
        eprintln!("ETag: {etag}");
    }
    if response.status() != reqwest::StatusCode::NO_CONTENT {
        print_json(response).await?;
    }
    Ok(())
}

fn header_value(response: &Response, name: header::HeaderName) -> Option<String> {
    response
        .headers()
        .get(name)
        .and_then(|value| value.to_str().ok())
        .map(str::to_string)
}

#[cfg(test)]
fn server_url(value: &str) -> Result<Url> {
    let (url, kind) = transport::origin(value)?;
    if kind == transport::Transport::PrivateHttp {
        return Err(failure("私网 HTTP 需要 --allow-private-http").into());
    }
    Ok(url)
}

fn endpoint(server: &Url, segments: &[&str]) -> Result<Url> {
    let mut url = server.clone();
    url.path_segments_mut()
        .map_err(|_| failure("无效的服务端地址"))?
        .extend(segments);
    Ok(url)
}

fn file_url(server: &Url, workspace: &str, path: &str) -> Result<Url> {
    if path.is_empty()
        || path
            .split('/')
            .any(|part| part.is_empty() || part == "." || part == "..")
    {
        return Err(failure("文件路径无效").into());
    }
    let mut url = endpoint(server, &["v1", "workspaces", workspace, "files"])?;
    url.path_segments_mut()
        .map_err(|_| failure("无效的文件路径"))?
        .extend(path.split('/'));
    Ok(url)
}

fn api_url(server: &Url, path: &str) -> Result<Url> {
    let route = path.split('?').next().unwrap_or_default();
    if !route.starts_with("/v1/")
        || route.contains("//")
        || route
            .split('/')
            .any(|segment| segment == "." || segment == "..")
        || path.contains('#')
    {
        return Err(failure("API 路径必须是本站 /v1/ 下的相对路径").into());
    }
    let url = server.join(path)?;
    if url.origin() != server.origin() || !url.path().starts_with("/v1/") {
        return Err(failure("API 路径不能离开本站 /v1/ 接口").into());
    }
    Ok(url)
}

fn visitor_code_input_error() -> io::Error {
    failure(
        "访客访问码只接受标准输入，请使用专用 create --access-code-stdin 或 request --body-file -",
    )
}

fn routed_segments(url: &Url) -> Vec<String> {
    // Routing is case-insensitive and recognizes percent-encoded path characters.
    let mut parts = url.path().split('%');
    let mut path = parts.next().unwrap_or_default().as_bytes().to_vec();
    for part in parts {
        if let Some(byte) = part
            .get(..2)
            .and_then(|hex| u8::from_str_radix(hex, 16).ok())
        {
            path.push(byte);
            path.extend_from_slice(&part.as_bytes()[2..]);
        } else {
            path.push(b'%');
            path.extend_from_slice(part.as_bytes());
        }
    }
    path.make_ascii_lowercase();
    String::from_utf8_lossy(&path)
        .split('/')
        .filter(|segment| !segment.is_empty())
        .map(str::to_owned)
        .collect()
}

fn vault_path(url: &Url) -> bool {
    routed_segments(url)
        .iter()
        .take(2)
        .eq(["v1", "vault"].iter())
}

fn visitor_link_mutation(method: ApiMethod, url: &Url) -> bool {
    if !matches!(method, ApiMethod::Post | ApiMethod::Put) {
        return false;
    }
    let segments = routed_segments(url);
    let segments: Vec<_> = segments.iter().map(String::as_str).collect();
    matches!(
        (method, segments.as_slice()),
        (ApiMethod::Post, ["v1", "workspaces", _, "shares"])
            | (
                ApiMethod::Post,
                ["v1", "workspaces", _, "files", "nodes", _, "shares"]
                    | ["v1", "workspaces", _, "files", _, "shares"]
            )
            | (ApiMethod::Put, ["v1", "shares", _, "state"])
            | (
                ApiMethod::Put,
                [
                    "v1",
                    "workspaces",
                    _,
                    "files",
                    "nodes",
                    _,
                    "shares",
                    _,
                    "state"
                ]
            )
            | (ApiMethod::Post, ["v1", "sites", _, "public-links"])
            | (
                ApiMethod::Put,
                ["v1", "sites", _, "public-links", _, "state"]
            )
            | (ApiMethod::Put, ["v1", "sites", _, "sharing"])
    )
}

fn build_api_request(
    client: &Client,
    url: Url,
    token: &str,
    method: ApiMethod,
    body: Option<&[u8]>,
    if_match: Option<&str>,
    if_none_match: Option<&str>,
) -> Result<reqwest::RequestBuilder> {
    if body.is_some() && matches!(method, ApiMethod::Get | ApiMethod::Delete) {
        return Err(failure("GET 和 DELETE 请求不能包含 JSON 正文").into());
    }
    let mut request = client.request(method.as_reqwest(), url).bearer_auth(token);
    if let Some(etag) = if_match {
        request = request.header(header::IF_MATCH, etag);
    }
    if let Some(etag) = if_none_match {
        request = request.header(header::IF_NONE_MATCH, etag);
    }
    if let Some(bytes) = body {
        // Validate locally so a typo cannot send an unintended non-JSON body.
        serde_json::from_slice::<Value>(bytes)?;
        request = request
            .header(header::CONTENT_TYPE, "application/json")
            .body(bytes.to_vec());
    }
    Ok(request)
}

// 命令参数较多是 CLI 请求组装的既有结构；保持签名不变，避免为消警告改动调用面。
#[allow(clippy::too_many_arguments)]
#[cfg(test)]
async fn send_api_request(
    client: &Client,
    server: &Url,
    token: &str,
    method: ApiMethod,
    path: &str,
    body: Option<Vec<u8>>,
    if_match: Option<&str>,
    if_none_match: Option<&str>,
) -> Result<Response> {
    let url = api_url(server, path)?;
    let request = build_api_request(
        client,
        url,
        token,
        method,
        body.as_deref(),
        if_match,
        if_none_match,
    )?;
    checked(request.send().await?).await
}

struct CommentTarget<'a> {
    workspace: &'a str,
    node: &'a str,
    thread: &'a str,
    comment: &'a str,
}

fn comment_endpoint(server: &Url, target: CommentTarget<'_>) -> Result<Url> {
    endpoint(
        server,
        &[
            "v1",
            "workspaces",
            target.workspace,
            "files",
            "nodes",
            target.node,
            "discussions",
            target.thread,
            "comments",
            target.comment,
        ],
    )
}

fn build_delete_comment_request(
    client: &Client,
    url: Url,
    token: &str,
    if_match: &str,
    confirm_moderation: bool,
) -> reqwest::RequestBuilder {
    let mut request = client
        .delete(url)
        .bearer_auth(token)
        .header(header::IF_MATCH, if_match);
    if confirm_moderation {
        request = request.header("X-Moderation-Confirmed", "true");
    }
    request
}

#[cfg(test)]
async fn delete_discussion_comment(
    client: &Client,
    server: &Url,
    token: &str,
    target: CommentTarget<'_>,
    if_match: &str,
    confirm_moderation: bool,
) -> Result<Response> {
    let url = comment_endpoint(server, target)?;
    let request = build_delete_comment_request(client, url, token, if_match, confirm_moderation);
    checked(request.send().await?).await
}

/// Resolve the effective credential backend from the environment.
fn resolve_credential_backend() -> Result<wsl_credential::CredentialBackend> {
    let override_value = std::env::var("CAIRN_CLI_CREDENTIAL_BACKEND").ok();
    wsl_credential::select_backend(
        override_value.as_deref(),
        cfg!(target_os = "linux"),
        wsl_credential::detect_wsl2(),
        wsl_credential::interop_available(),
    )
}

/// Whether the WSL2 → Windows credential backend is the effective backend.
fn default_config_path() -> Result<Option<PathBuf>> {
    if let Some(custom_dir) = std::env::var_os("CAIRN_CONFIG_DIR")
        .filter(|value| !value.to_string_lossy().trim().is_empty())
    {
        return Ok(Some(PathBuf::from(custom_dir).join("config.json")));
    }
    // On WSL2 share the Windows CLI's `config.json` so `defaultServer` stays in sync.
    // Do not silently fall back to a Linux path if the shared path cannot be resolved.
    if cfg!(target_os = "linux")
        && resolve_credential_backend()? == wsl_credential::CredentialBackend::WslWindows
    {
        let local_app_data = wsl_credential::windows_local_app_data()?;
        let path = wsl_credential::windows_config_path_from(Some(&local_app_data)).ok_or_else(|| {
            failure("无法将 Windows LOCALAPPDATA 映射为 WSL 共享配置路径，已拒绝静默回退到 Linux 配置")
        })?;
        return Ok(Some(path));
    }
    let base = if cfg!(target_os = "windows") {
        std::env::var_os("LOCALAPPDATA")
            .filter(|value| !value.is_empty())
            .map(PathBuf::from)
            .or_else(|| {
                std::env::var_os("USERPROFILE")
                    .filter(|value| !value.is_empty())
                    .map(|home| PathBuf::from(home).join("AppData").join("Local"))
            })
    } else if cfg!(target_os = "macos") {
        std::env::var_os("XDG_CONFIG_HOME")
            .filter(|value| !value.is_empty())
            .map(PathBuf::from)
            .or_else(|| {
                std::env::var_os("HOME")
                    .filter(|value| !value.is_empty())
                    .map(|home| {
                        PathBuf::from(home)
                            .join("Library")
                            .join("Application Support")
                    })
            })
    } else {
        std::env::var_os("XDG_CONFIG_HOME")
            .filter(|value| !value.is_empty())
            .map(PathBuf::from)
            .or_else(|| {
                std::env::var_os("HOME")
                    .filter(|value| !value.is_empty())
                    .map(|home| PathBuf::from(home).join(".config"))
            })
    };
    Ok(base.map(|base| base.join("cairn").join("config.json")))
}

fn load_cli_config(path: &Path) -> CliConfig {
    let Ok(metadata) = fs::metadata(path) else {
        return CliConfig::default();
    };
    if metadata.len() == 0 || metadata.len() > MAX_CLI_CONFIG_BYTES {
        return CliConfig::default();
    }
    fs::read(path)
        .ok()
        .and_then(|bytes| serde_json::from_slice::<CliConfig>(&bytes).ok())
        .unwrap_or_default()
}

fn consent_path(config: &Path, server: &Url) -> PathBuf {
    config
        .with_file_name("private-http")
        .join(server_lock_filename(server))
}

fn has_private_http_consent(config: &Path, server: &Url) -> bool {
    let path = consent_path(config, server);
    fs::metadata(&path).is_ok_and(|metadata| metadata.len() == server.as_str().len() as u64)
        && fs::read_to_string(path).is_ok_and(|origin| origin == server.as_str())
}

fn save_default_server(path: &Path, server: &Url) -> Result<()> {
    let (_, kind) = transport::origin(server.as_str())?;
    if kind == transport::Transport::PrivateHttp {
        // Pairing already validated and pinned this origin. Store the consent
        // independently so concurrent pairing to other origins cannot erase it.
        write_config_file(&consent_path(path, server), server.as_str().as_bytes())?;
    }
    let config = CliConfig {
        default_server: Some(server.to_string()),
    };
    write_config_file(path, &serde_json::to_vec_pretty(&config)?)
}

fn write_config_file(path: &Path, bytes: &[u8]) -> Result<()> {
    use io::Write;
    let parent = path.parent().ok_or_else(|| failure("无效的配置路径"))?;
    fs::create_dir_all(parent)?;
    let mut temp = tempfile::NamedTempFile::new_in(parent)?;
    temp.write_all(bytes)?;
    temp.persist(path).map_err(|error| error.error)?;
    Ok(())
}

fn resolve_server_from_sources(
    explicit: Option<&str>,
    config_path: Option<&Path>,
    allow_private_http: bool,
) -> Result<ResolvedServer> {
    fn resolve(
        raw: &str,
        source: ServerSource,
        config: Option<&Path>,
        allow_private_http: bool,
    ) -> Result<ResolvedServer> {
        let (url, kind) = transport::origin(raw)?;
        if kind == transport::Transport::PrivateHttp
            && !allow_private_http
            && !config.is_some_and(|path| has_private_http_consent(path, &url))
        {
            return Err(failure("私网 HTTP 需要 --allow-private-http 明确确认").into());
        }
        let addresses = transport::pinned_addresses(&url, kind)?;
        Ok(ResolvedServer {
            url,
            source,
            addresses,
        })
    }

    if let Some(raw) = explicit.map(str::trim).filter(|value| !value.is_empty()) {
        return resolve(raw, ServerSource::Explicit, config_path, allow_private_http);
    }
    if let Some(raw) = config_path
        .and_then(|path| load_cli_config(path).default_server)
        .filter(|raw| transport::origin(raw).is_ok())
    {
        return resolve(
            &raw,
            ServerSource::SavedConfig,
            config_path,
            allow_private_http,
        );
    }
    resolve(
        DEFAULT_FALLBACK_SERVER,
        ServerSource::LocalFallback,
        config_path,
        false,
    )
}

fn resolve_server(explicit: Option<&str>, allow_private_http: bool) -> Result<ResolvedServer> {
    let config_path = default_config_path()?;
    resolve_server_from_sources(explicit, config_path.as_deref(), allow_private_http)
}

fn missing_auth_error(server: &Url, source: ServerSource) -> io::Error {
    if source == ServerSource::LocalFallback {
        failure(format!(
            "尚未授权（当前未配置 CAIRN_URL 且无已保存默认服务端，已回退查询 {server}）。若要连接线上工作台，请设置 CAIRN_URL 或传入 --server https://cairn.example.com/ 后重试，或运行 cairn auth pair"
        ))
    } else {
        failure(format!(
            "尚未授权（服务端：{server}），请先运行 cairn auth pair"
        ))
    }
}

fn server_lock_filename(server: &Url) -> String {
    // 128-bit FNV-1a hash of the canonical server URL (zero external crates).
    const FNV_OFFSET_BASIS: u128 = 0x6c62_272e_07bb_0142_62b8_2175_6295_c58d;
    const FNV_PRIME: u128 = 0x0000_0000_0100_0000_0000_0000_0000_013b;
    let mut hash = FNV_OFFSET_BASIS;
    for byte in server.as_str().as_bytes() {
        hash ^= u128::from(*byte);
        hash = hash.wrapping_mul(FNV_PRIME);
    }
    format!("refresh-{hash:032x}.lock")
}

fn default_refresh_lock_dir() -> Option<PathBuf> {
    // Configuration and cache overrides can vary across processes sharing the keyring.
    #[cfg(windows)]
    {
        let local_app_data = wsl_credential::native_windows_local_app_data()?;
        wsl_credential::windows_lock_dir_from(Some(&local_app_data))
    }
    #[cfg(not(windows))]
    {
        let home = std::env::home_dir().filter(|path| path.is_absolute())?;
        let base = if cfg!(target_os = "macos") {
            home.join("Library").join("Application Support")
        } else {
            home.join(".local").join("share")
        };
        Some(base.join("cairn").join("locks"))
    }
}

#[allow(dead_code)] // variants hold the OS lock guard for their `Drop` side effect
enum RefreshLockGuard {
    File(fs::File),
    Windows(Box<dyn wsl_credential::WindowsLockHandle>),
}

async fn acquire_refresh_lock(
    store: &impl TokenStore,
    server: &Url,
    timeout: Duration,
) -> Result<Option<RefreshLockGuard>> {
    if let Some(provider) = store.windows_lock_provider() {
        // A Windows-backed refresh must never proceed without a concrete lock.
        let dir = store.refresh_lock_dir().ok_or_else(|| {
            failure("WSL2 凭据后端缺少 Windows 刷新锁目录，已保留本地凭据并中止操作")
        })?;
        let handle = provider.acquire(
            &dir.to_string_lossy(),
            &server_lock_filename(server),
            timeout,
        )?;
        return Ok(Some(RefreshLockGuard::Windows(handle)));
    }

    let Some(dir) = store.refresh_lock_dir() else {
        if store.requires_refresh_lock() {
            return Err(failure("刷新锁目录不可用，已保留本地凭据并中止操作").into());
        }
        return Ok(None);
    };
    fs::create_dir_all(&dir).map_err(|error| {
        failure(format!(
            "无法创建刷新锁目录 {}：{error}；已保留本地凭据并中止操作",
            dir.display()
        ))
    })?;
    let lock_path = dir.join(server_lock_filename(server));
    let file = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .open(&lock_path)
        .map_err(|error| {
            failure(format!(
                "无法打开刷新锁文件 {}：{error}；已保留本地凭据并中止操作",
                lock_path.display()
            ))
        })?;

    let deadline = Instant::now() + timeout;
    loop {
        match file.try_lock() {
            Ok(()) => return Ok(Some(RefreshLockGuard::File(file))),
            Err(TryLockError::WouldBlock) => {
                if Instant::now() >= deadline {
                    return Err(failure(
                        "等待其他 CLI 进程刷新登录态超时，已保留本地凭据，请稍后重试",
                    )
                    .into());
                }
                tokio::time::sleep(REFRESH_LOCK_POLL_INTERVAL).await;
            }
            Err(error) => {
                return Err(
                    failure(format!("无法获取刷新锁：{error}；已保留本地凭据并中止操作")).into(),
                );
            }
        }
    }
}

trait TokenStore {
    fn get(&self) -> Result<Option<String>>;
    fn set(&self, value: &str) -> Result<()>;
    fn delete(&self) -> Result<()>;
    fn server_source(&self) -> ServerSource {
        ServerSource::Explicit
    }
    fn refresh_lock_dir(&self) -> Option<PathBuf> {
        None
    }
    fn windows_lock_provider(&self) -> Option<&dyn wsl_credential::WindowsLockProvider> {
        None
    }
    /// Persistent credentials must hold a cross-process lock for mutations.
    fn requires_refresh_lock(&self) -> bool {
        false
    }
}

/// Native platform keyring store (Linux Secret Service, macOS Keychain,
/// Windows Credential Manager).
struct KeyringTokenStore {
    entry: Entry,
    server_source: ServerSource,
    lock_dir: Option<PathBuf>,
}

impl KeyringTokenStore {
    fn new(server: &Url) -> Result<Self> {
        Ok(Self {
            entry: Entry::new(wsl_credential::KEYRING_SERVICE, server.as_str())?,
            server_source: current_server_source(),
            lock_dir: default_refresh_lock_dir(),
        })
    }
}

impl TokenStore for KeyringTokenStore {
    fn get(&self) -> Result<Option<String>> {
        match self.entry.get_password() {
            Ok(value) => Ok(Some(value)),
            Err(keyring::Error::NoEntry) => Ok(None),
            Err(error) => Err(error.into()),
        }
    }

    fn set(&self, value: &str) -> Result<()> {
        Ok(self.entry.set_password(value)?)
    }

    fn delete(&self) -> Result<()> {
        match self.entry.delete_credential() {
            Ok(()) | Err(keyring::Error::NoEntry) => Ok(()),
            Err(error) => Err(error.into()),
        }
    }

    fn server_source(&self) -> ServerSource {
        self.server_source
    }

    fn refresh_lock_dir(&self) -> Option<PathBuf> {
        self.lock_dir.clone()
    }

    fn requires_refresh_lock(&self) -> bool {
        true
    }
}

/// WSL2 → Windows Credential Manager store sharing the native Windows entry.
struct WslWindowsTokenStore {
    server: Url,
    bridge: Box<dyn wsl_credential::CredentialBridge>,
    lock_provider: Arc<dyn wsl_credential::WindowsLockProvider>,
    server_source: ServerSource,
    lock_dir: PathBuf,
}

impl WslWindowsTokenStore {
    fn new(server: &Url) -> Result<Self> {
        if wsl_credential::resolve_powershell().is_none() {
            return Err(wsl_credential::bridge_unavailable_error(
                "未找到 powershell.exe，且 /mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe 不存在",
            )
            .into());
        }
        let local_app_data = wsl_credential::windows_local_app_data()?;
        let lock_dir = wsl_lock_configuration(&local_app_data)?;
        Ok(Self {
            server: server.clone(),
            bridge: Box::new(wsl_credential::PowershellBridge),
            lock_provider: Arc::new(wsl_credential::PowershellLockProvider),
            server_source: current_server_source(),
            lock_dir,
        })
    }

    #[cfg(test)]
    fn with_parts(
        server: Url,
        bridge: Box<dyn wsl_credential::CredentialBridge>,
        lock_provider: Arc<dyn wsl_credential::WindowsLockProvider>,
        lock_dir: PathBuf,
    ) -> Self {
        Self {
            server,
            bridge,
            lock_provider,
            server_source: ServerSource::Explicit,
            lock_dir,
        }
    }
}

fn wsl_lock_configuration(local_app_data: &str) -> Result<PathBuf> {
    // WSL uses the same Windows directory and LockFileEx as native cairn.exe.
    wsl_credential::windows_lock_dir_from(Some(local_app_data))
        .ok_or_else(|| failure("无法从 Windows LOCALAPPDATA 推导刷新锁目录，已保留本地凭据").into())
}

impl TokenStore for WslWindowsTokenStore {
    fn get(&self) -> Result<Option<String>> {
        self.bridge
            .get(&wsl_credential::windows_target_name(self.server.as_str()))
    }

    fn set(&self, value: &str) -> Result<()> {
        self.bridge.set(
            &wsl_credential::windows_target_name(self.server.as_str()),
            self.server.as_str(),
            value,
        )
    }

    fn delete(&self) -> Result<()> {
        self.bridge
            .delete(&wsl_credential::windows_target_name(self.server.as_str()))
    }

    fn server_source(&self) -> ServerSource {
        self.server_source
    }

    fn refresh_lock_dir(&self) -> Option<PathBuf> {
        Some(self.lock_dir.clone())
    }

    fn windows_lock_provider(&self) -> Option<&dyn wsl_credential::WindowsLockProvider> {
        Some(self.lock_provider.as_ref())
    }

    fn requires_refresh_lock(&self) -> bool {
        true
    }
}

/// Backend-dispatching token store selected at runtime.
enum BackendStore {
    Keyring(KeyringTokenStore),
    WslWindows(WslWindowsTokenStore),
}

impl TokenStore for BackendStore {
    fn get(&self) -> Result<Option<String>> {
        match self {
            BackendStore::Keyring(store) => store.get(),
            BackendStore::WslWindows(store) => store.get(),
        }
    }

    fn set(&self, value: &str) -> Result<()> {
        match self {
            BackendStore::Keyring(store) => store.set(value),
            BackendStore::WslWindows(store) => store.set(value),
        }
    }

    fn delete(&self) -> Result<()> {
        match self {
            BackendStore::Keyring(store) => store.delete(),
            BackendStore::WslWindows(store) => store.delete(),
        }
    }

    fn server_source(&self) -> ServerSource {
        match self {
            BackendStore::Keyring(store) => store.server_source(),
            BackendStore::WslWindows(store) => store.server_source(),
        }
    }

    fn refresh_lock_dir(&self) -> Option<PathBuf> {
        match self {
            BackendStore::Keyring(store) => store.refresh_lock_dir(),
            BackendStore::WslWindows(store) => store.refresh_lock_dir(),
        }
    }

    fn windows_lock_provider(&self) -> Option<&dyn wsl_credential::WindowsLockProvider> {
        match self {
            BackendStore::Keyring(store) => store.windows_lock_provider(),
            BackendStore::WslWindows(store) => store.windows_lock_provider(),
        }
    }

    fn requires_refresh_lock(&self) -> bool {
        match self {
            BackendStore::Keyring(store) => store.requires_refresh_lock(),
            BackendStore::WslWindows(store) => store.requires_refresh_lock(),
        }
    }
}

fn build_token_store(server: &Url) -> Result<BackendStore> {
    match resolve_credential_backend()? {
        wsl_credential::CredentialBackend::LinuxKeyring => {
            Ok(BackendStore::Keyring(KeyringTokenStore::new(server)?))
        }
        wsl_credential::CredentialBackend::WslWindows => {
            Ok(BackendStore::WslWindows(WslWindowsTokenStore::new(server)?))
        }
    }
}

fn now() -> Result<u64> {
    Ok(SystemTime::now().duration_since(UNIX_EPOCH)?.as_secs())
}

fn store_token_with<W>(
    reply: TokenReply,
    instance_id: String,
    write_stored: W,
) -> Result<StoredToken>
where
    W: FnOnce(&str) -> Result<()>,
{
    let token = StoredToken {
        access_token: reply.access_token,
        refresh_token: reply.refresh_token,
        expires_at: now()?.saturating_add(reply.expires_in),
        instance_id,
    };
    write_stored(&serde_json::to_string(&token)?)?;
    Ok(token)
}

async fn request_and_store_refresh<W, D>(
    client: &Client,
    server: &Url,
    saved: &StoredToken,
    write_stored: W,
    delete_stored: D,
) -> Result<String>
where
    W: FnOnce(&str) -> Result<()>,
    D: FnOnce() -> Result<()>,
{
    let response = client
        .post(endpoint(server, &["connect", "token"])?)
        .timeout(REFRESH_HTTP_TIMEOUT)
        .form(&[
            ("client_id", CLIENT_ID),
            ("grant_type", "refresh_token"),
            ("refresh_token", saved.refresh_token.as_str()),
        ])
        .send()
        .await?;
    let status = response.status();
    if status.is_success() {
        let body = download::read_response_body(response).await?;
        return Ok(store_token_with(
            serde_json::from_slice::<TokenReply>(&body)?,
            saved.instance_id.clone(),
            write_stored,
        )?
        .access_token);
    }
    let mut error = ApiHttpError::from_reply(status, Value::Null);
    let recovery = if matches!(
        status,
        reqwest::StatusCode::BAD_REQUEST
            | reqwest::StatusCode::UNAUTHORIZED
            | reqwest::StatusCode::FORBIDDEN
    ) {
        let _ = delete_stored();
        "登录授权已失效或已被吊销，请重新运行 cairn auth pair"
    } else {
        "刷新登录态暂时失败，已保留本地凭据，请稍后重试"
    };
    error.body["recovery"] = Value::from(recovery);
    Err(error.into())
}

async fn ensure_access_token_with_store(
    client: &Client,
    server: &Url,
    store: &impl TokenStore,
) -> Result<String> {
    let raw = match store.get()? {
        Some(value) => value,
        None => return Err(missing_auth_error(server, store.server_source()).into()),
    };
    let saved = parse_stored_token(&raw)?;
    if now()?.saturating_add(60) < saved.expires_at {
        verify_instance(client, server, &saved.instance_id).await?;
        return Ok(saved.access_token);
    }
    let _lock = acquire_refresh_lock(store, server, REFRESH_LOCK_TIMEOUT).await?;
    let raw = match store.get()? {
        Some(value) => value,
        None => return Err(missing_auth_error(server, store.server_source()).into()),
    };
    let saved = parse_stored_token(&raw)?;
    verify_instance(client, server, &saved.instance_id).await?;
    if now()?.saturating_add(60) < saved.expires_at {
        return Ok(saved.access_token);
    }
    request_and_store_refresh(
        client,
        server,
        &saved,
        |value| store.set(value),
        || store.delete(),
    )
    .await
}

async fn refresh_after_unauthorized_with_store(
    client: &Client,
    server: &Url,
    store: &impl TokenStore,
    rejected_token: &str,
) -> Result<String> {
    let _lock = acquire_refresh_lock(store, server, REFRESH_LOCK_TIMEOUT).await?;
    let raw = match store.get()? {
        Some(value) => value,
        None => return Err(missing_auth_error(server, store.server_source()).into()),
    };
    let saved = parse_stored_token(&raw)?;
    verify_instance(client, server, &saved.instance_id).await?;
    if !rejected_token.is_empty()
        && saved.access_token != rejected_token
        && now()?.saturating_add(60) < saved.expires_at
    {
        return Ok(saved.access_token);
    }
    request_and_store_refresh(
        client,
        server,
        &saved,
        |value| store.set(value),
        || store.delete(),
    )
    .await
}

async fn execute_authorized_with_store<F, Fut>(
    client: &Client,
    server: &Url,
    store: &impl TokenStore,
    mut build: F,
) -> Result<Response>
where
    F: FnMut(String) -> Fut,
    Fut: std::future::Future<Output = Result<reqwest::RequestBuilder>>,
{
    let token = ensure_access_token_with_store(client, server, store).await?;
    let response = build(token.clone()).await?.send().await?;
    if response.status() != reqwest::StatusCode::UNAUTHORIZED {
        return checked(response).await;
    }
    let fresh_token = refresh_after_unauthorized_with_store(client, server, store, &token).await?;
    let retried = build(fresh_token).await?.send().await?;
    checked(retried).await
}

async fn execute_authorized_upload_with_store<F, Fut>(
    client: &Client,
    server: &Url,
    store: &impl TokenStore,
    mut build: F,
) -> Result<Response>
where
    F: FnMut(String) -> Fut,
    Fut: std::future::Future<Output = Result<(RequestBuilder, Arc<download::UploadTracker>)>>,
{
    let token = ensure_access_token_with_store(client, server, store).await?;
    let (request, eof) = build(token.clone()).await?;
    let response = download::send_upload_request(request, eof).await?;
    if response.status() != reqwest::StatusCode::UNAUTHORIZED {
        return checked(response).await;
    }
    let fresh_token = refresh_after_unauthorized_with_store(client, server, store, &token).await?;
    let (retried_request, retried_eof) = build(fresh_token).await?;
    checked(download::send_upload_request(retried_request, retried_eof).await?).await
}

async fn send_authed_upload_async<F, Fut>(
    client: &Client,
    server: &Url,
    build: F,
) -> Result<Response>
where
    F: FnMut(String) -> Fut,
    Fut: std::future::Future<Output = Result<(RequestBuilder, Arc<download::UploadTracker>)>>,
{
    let store = build_token_store(server)?;
    execute_authorized_upload_with_store(client, server, &store, build).await
}

async fn send_authed<F>(client: &Client, server: &Url, mut build: F) -> Result<Response>
where
    F: FnMut(&str) -> Result<reqwest::RequestBuilder>,
{
    send_authed_async(client, server, |token| {
        let built = build(&token);
        async move { built }
    })
    .await
}

async fn send_authed_async<F, Fut>(client: &Client, server: &Url, build: F) -> Result<Response>
where
    F: FnMut(String) -> Fut,
    Fut: std::future::Future<Output = Result<reqwest::RequestBuilder>>,
{
    let store = build_token_store(server)?;
    execute_authorized_with_store(client, server, &store, build).await
}

async fn access_token_with_store<R, W>(
    client: &Client,
    server: &Url,
    read_stored: R,
    write_stored: W,
) -> Result<String>
where
    R: FnOnce() -> Result<Option<String>>,
    W: FnOnce(&str) -> Result<()>,
{
    let raw = match read_stored()? {
        Some(value) => value,
        None => return Err(missing_auth_error(server, current_server_source()).into()),
    };
    let saved = parse_stored_token(&raw)?;
    verify_instance(client, server, &saved.instance_id).await?;
    if now()?.saturating_add(30) < saved.expires_at {
        return Ok(saved.access_token);
    }
    request_and_store_refresh(client, server, &saved, write_stored, || Ok(())).await
}

async fn logout_with_store(client: &Client, server: &Url, store: &impl TokenStore) -> Result<()> {
    let _lock = acquire_refresh_lock(store, server, REFRESH_LOCK_TIMEOUT).await?;
    let raw = store.get()?;
    let remote_result = match raw {
        None => {
            store.delete()?;
            println!("已撤销本机授权。");
            return Ok(());
        }
        Some(raw_value) => {
            match access_token_with_store(
                client,
                server,
                move || Ok(Some(raw_value)),
                |value| store.set(value),
            )
            .await
            {
                Ok(token) => match endpoint(server, &["v1", "auth", "devices", "current"]) {
                    Ok(url) => match client.delete(url).bearer_auth(token).send().await {
                        Ok(resp) => checked(resp).await.map(|_| ()),
                        Err(err) => Err(err.into()),
                    },
                    Err(err) => Err(err),
                },
                Err(err) => Err(err),
            }
        }
    };
    store.delete()?;
    match remote_result {
        Ok(()) => println!("已撤销本机授权。"),
        Err(_) => eprintln!("警告：服务端撤销未完成，已清理本机凭据。"),
    }
    Ok(())
}

fn read_secret(input: impl io::BufRead, max: usize) -> Result<String> {
    use io::BufRead;
    let mut line = String::new();
    input
        .take((max * 4 + 3) as u64)
        .read_line(&mut line)
        .map_err(|_| failure("无法读取标准输入中的凭据"))?;
    if line.ends_with('\n') {
        line.pop();
        if line.ends_with('\r') {
            line.pop();
        }
    }
    if line.is_empty() || line.chars().any(char::is_control) || line.encode_utf16().count() > max {
        return Err(failure("标准输入中的凭据无效").into());
    }
    Ok(line)
}

async fn server_instance_id(client: &Client, server: &Url) -> Result<String> {
    let response = client
        .get(endpoint(server, &["v1", "auth", "config"])?)
        .timeout(REFRESH_HTTP_TIMEOUT)
        .send()
        .await?;
    if !response.status().is_success() {
        return Err(failure("无法读取服务端实例标识").into());
    }
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Instance {
        instance_id: String,
    }
    let instance: Instance = response
        .json()
        .await
        .map_err(|_| failure("服务端实例标识无效"))?;
    if !looks_like_uuid(&instance.instance_id) {
        return Err(failure("服务端实例标识无效").into());
    }
    Ok(instance.instance_id)
}

fn parse_stored_token(raw: &str) -> Result<StoredToken> {
    let invalid = || failure("本机凭据缺少有效的服务端实例标识，请重新运行 cairn auth pair");
    let token: StoredToken = serde_json::from_str(raw).map_err(|_| invalid())?;
    if !looks_like_uuid(&token.instance_id) {
        return Err(invalid().into());
    }
    Ok(token)
}

async fn verify_instance(client: &Client, server: &Url, expected: &str) -> Result<()> {
    if !server_instance_id(client, server)
        .await?
        .eq_ignore_ascii_case(expected)
    {
        return Err(failure("服务端实例标识已变更，请确认地址后重新运行 cairn auth pair").into());
    }
    Ok(())
}

async fn pair(client: &Client, server: &Url, code: &str, device_name: Option<&str>) -> Result<()> {
    let code = code.trim();
    if code.is_empty() || code.len() > 256 || code.chars().any(char::is_control) {
        return Err(failure("配对密钥无效").into());
    }
    let store = build_token_store(server)?;
    let _lock = acquire_refresh_lock(&store, server, REFRESH_LOCK_TIMEOUT).await?;
    let mut form = vec![
        ("client_id", CLIENT_ID),
        (
            "grant_type",
            "urn:cairn:params:oauth:grant-type:pairing_code",
        ),
        ("pairing_code", code),
        ("scope", "cairn.read cairn.write offline_access"),
    ];
    if let Some(name) = device_name {
        form.push(("device_name", name));
    }
    let config_path = default_config_path()?;
    let instance_id = server_instance_id(client, server).await?;
    let response = client
        .post(endpoint(server, &["connect", "token"])?)
        .form(&form)
        .send()
        .await?;
    let status = response.status();
    if !status.is_success() {
        return Err(failure(format!(
            "配对失败（HTTP {status}），请检查服务端地址和配对密钥"
        ))
        .into());
    }
    let reply = response
        .json::<TokenReply>()
        .await
        .map_err(|_| failure("配对响应无效"))?;
    let access_token = reply.access_token.clone();
    let mut keyring_saved = false;
    let outcome = finish_pairing(
        reply,
        instance_id,
        |value| {
            store.set(value)?;
            keyring_saved = true;
            Ok(())
        },
        config_path.as_deref(),
        server,
    );
    if outcome.is_err() && !keyring_saved {
        // The grant was issued but local storage failed. Revoke the new device
        // without overwriting the previous default or deleting its credential.
        let _ = client
            .delete(endpoint(server, &["v1", "auth", "devices", "current"])?)
            .bearer_auth(access_token)
            .timeout(REFRESH_HTTP_TIMEOUT)
            .send()
            .await;
        return Err(failure("系统凭据库无法保存配对凭据").into());
    }
    outcome?;
    println!("配对成功，凭据已保存到系统凭据库。");
    Ok(())
}

fn finish_pairing(
    reply: TokenReply,
    instance_id: String,
    store: impl FnOnce(&str) -> Result<()>,
    config_path: Option<&Path>,
    server: &Url,
) -> Result<()> {
    store_token_with(reply, instance_id, store)?;
    if let Some(path) = config_path {
        save_default_server(path, server)?;
    }
    Ok(())
}

#[derive(Debug)]
struct ApiHttpError {
    status: reqwest::StatusCode,
    body: Value,
}

impl ApiHttpError {
    fn from_reply(status: reqwest::StatusCode, reply: Value) -> Self {
        // Service errors can carry resource-specific recovery fields outside "details".
        let mut body = match reply {
            Value::Object(map) if map.get("error").is_some_and(Value::is_string) => map,
            Value::Object(mut problem) => {
                problem.retain(|key, value| {
                    matches!(key.as_str(), "title" | "errors" | "detail")
                        || key == "code" && value.is_string()
                });
                problem
            }
            _ => serde_json::Map::new(),
        };
        if !body.get("error").is_some_and(Value::is_string) {
            body.insert("error".into(), Value::from("request_failed"));
        }
        body.insert("status".into(), Value::from(status.as_u16()));
        let mut body = Value::Object(body);
        Self::remove_credentials(&mut body);
        Self { status, body }
    }

    fn remove_credentials(value: &mut Value) {
        match value {
            Value::Object(fields) => fields.retain(|name, v| {
                let key = name.to_ascii_lowercase().replace(['_', '-'], "");
                if matches!(
                    key.as_str(),
                    "authorization"
                        | "cookie"
                        | "setcookie"
                        | "apikey"
                        | "tokentype"
                        | "pairingcode"
                        | "accesscode"
                        | "k"
                ) || key.ends_with("token")
                    || key.ends_with("password")
                    || key.ends_with("secret")
                {
                    return false;
                }
                Self::remove_credentials(v);
                true
            }),
            Value::Array(items) => items.iter_mut().for_each(Self::remove_credentials),
            Value::String(text) => *text = diagnostics::sanitize_text(text),
            _ => {}
        }
    }
}

impl std::fmt::Display for ApiHttpError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let code = self.body["error"].as_str().unwrap_or("request_failed");
        write!(formatter, "HTTP {}: {code}", self.status)?;
        if self.status == reqwest::StatusCode::PRECONDITION_FAILED {
            write!(formatter, "（ETag 版本冲突，请重读对象并核对变更后重试）")?;
        }
        if let Some(recovery) = self.body["recovery"].as_str() {
            write!(formatter, " ({recovery})")?;
        }
        Ok(())
    }
}

impl Error for ApiHttpError {}

async fn checked(response: Response) -> Result<Response> {
    checked_with_idle(response, download::RESPONSE_BODY_IDLE_TIMEOUT).await
}

async fn checked_with_idle(response: Response, idle: std::time::Duration) -> Result<Response> {
    if response.status().is_success() {
        return Ok(response);
    }
    let status = response.status();
    let body = download::read_response_body_idle(response, idle).await?;
    let value: Value = serde_json::from_slice(&body).unwrap_or(Value::Null);
    Err(ApiHttpError::from_reply(status, value).into())
}

#[derive(Debug, PartialEq, Eq)]
enum RevisionSelector {
    Id(String),
    Number(i64),
    Current,
}

fn looks_like_uuid(value: &str) -> bool {
    let bytes = value.as_bytes();
    bytes.len() == 36
        && [8, 13, 18, 23].into_iter().all(|idx| bytes[idx] == b'-')
        && bytes
            .iter()
            .enumerate()
            .all(|(idx, byte)| matches!(idx, 8 | 13 | 18 | 23) || byte.is_ascii_hexdigit())
}

fn parse_revision_selector(raw: &str) -> Result<RevisionSelector> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err(failure("版本标识不能为空").into());
    }
    if looks_like_uuid(trimmed) {
        return Ok(RevisionSelector::Id(trimmed.to_string()));
    }
    if trimmed.eq_ignore_ascii_case("current") || trimmed.eq_ignore_ascii_case("head") {
        return Ok(RevisionSelector::Current);
    }
    let digits = trimmed
        .strip_prefix('v')
        .or_else(|| trimmed.strip_prefix('V'))
        .unwrap_or(trimmed);
    if digits.bytes().all(|byte| byte.is_ascii_digit())
        && let Ok(number) = digits.parse::<i64>()
        && number >= 1
    {
        return Ok(RevisionSelector::Number(number));
    }
    Err(failure(format!(
        "无效的版本标识 `{trimmed}`：请提供版本 UUID、版本号（如 v4 或 4）或 current"
    ))
    .into())
}

struct RevisionsPage {
    body: Value,
    etag: Option<header::HeaderValue>,
}

impl RevisionsPage {
    fn write_etag(&self, mut output: impl io::Write) -> Result<()> {
        if let Some(etag) = &self.etag {
            writeln!(output, "Current-Revision-ETag: {}", etag.to_str()?)?;
        }
        Ok(())
    }
}

async fn fetch_revisions_page(
    client: &Client,
    server: &Url,
    store: &impl TokenStore,
    workspace: &str,
    node: &str,
    limit: usize,
    before: Option<i32>,
) -> Result<RevisionsPage> {
    let mut url = endpoint(
        server,
        &[
            "v1",
            "workspaces",
            workspace,
            "files",
            "nodes",
            node,
            "revisions",
        ],
    )?;
    {
        let mut query = url.query_pairs_mut();
        query.append_pair("limit", &limit.to_string());
        if let Some(before_num) = before {
            query.append_pair("beforeRevisionNumber", &before_num.to_string());
        }
    }
    let response = execute_authorized_with_store(client, server, store, |token| {
        let client = client.clone();
        let url = url.clone();
        async move { Ok(client.get(url).bearer_auth(token)) }
    })
    .await?;
    let etag = response.headers().get(header::ETAG).cloned();
    Ok(RevisionsPage {
        body: response.json().await?,
        etag,
    })
}

async fn resolve_revision_id_with_store(
    client: &Client,
    server: &Url,
    store: &impl TokenStore,
    workspace: &str,
    node: &str,
    raw: &str,
) -> Result<String> {
    match parse_revision_selector(raw)? {
        RevisionSelector::Id(id) => Ok(id),
        RevisionSelector::Current => {
            let page =
                fetch_revisions_page(client, server, store, workspace, node, 1, None).await?;
            page.body
                .get("currentRevisionId")
                .and_then(Value::as_str)
                .map(str::to_string)
                .ok_or_else(|| failure("该节点暂无当前版本").into())
        }
        RevisionSelector::Number(target_number) => {
            let mut before: Option<i32> = None;
            for _ in 0..50 {
                let page =
                    fetch_revisions_page(client, server, store, workspace, node, 100, before)
                        .await?
                        .body;
                if let Some(items) = page.get("items").and_then(Value::as_array) {
                    for item in items {
                        if item.get("revisionNumber").and_then(Value::as_i64) == Some(target_number)
                            && let Some(id) = item.get("id").and_then(Value::as_str)
                        {
                            return Ok(id.to_string());
                        }
                    }
                }
                let has_more = page
                    .get("hasMore")
                    .and_then(Value::as_bool)
                    .unwrap_or(false);
                let next_before = page
                    .get("nextBeforeRevisionNumber")
                    .and_then(Value::as_i64)
                    .and_then(|value| i32::try_from(value).ok());
                match (has_more, next_before) {
                    (true, Some(next)) if Some(next) != before => before = Some(next),
                    _ => break,
                }
            }
            Err(failure(format!("未找到版本号 v{target_number}")).into())
        }
    }
}

#[allow(clippy::too_many_arguments)]
async fn execute_diff_with_store(
    client: &Client,
    server: &Url,
    store: &impl TokenStore,
    workspace: &str,
    node: &str,
    base_raw: &str,
    target_raw: Option<&str>,
    mode: DiffMode,
    context_lines: usize,
) -> Result<Value> {
    let base_id =
        resolve_revision_id_with_store(client, server, store, workspace, node, base_raw).await?;
    let target_id = match target_raw {
        Some(raw) => {
            resolve_revision_id_with_store(client, server, store, workspace, node, raw).await?
        }
        None => {
            resolve_revision_id_with_store(client, server, store, workspace, node, "current")
                .await?
        }
    };
    let mut url = endpoint(
        server,
        &[
            "v1",
            "workspaces",
            workspace,
            "files",
            "nodes",
            node,
            "compare",
        ],
    )?;
    url.query_pairs_mut()
        .append_pair("baseRevisionId", &base_id)
        .append_pair("targetRevisionId", &target_id)
        .append_pair("mode", mode.as_query())
        .append_pair("contextLines", &context_lines.to_string());
    let response = execute_authorized_with_store(client, server, store, |token| {
        let client = client.clone();
        let url = url.clone();
        async move { Ok(client.get(url).bearer_auth(token)) }
    })
    .await?;
    Ok(response.json().await?)
}

#[allow(clippy::too_many_arguments)]
async fn execute_restore_with_store(
    client: &Client,
    server: &Url,
    store: &impl TokenStore,
    workspace: &str,
    node: &str,
    revision_raw: &str,
    if_match: &str,
    note: Option<&str>,
) -> Result<Value> {
    let trimmed_etag = if_match.trim();
    if trimmed_etag.is_empty() {
        return Err(failure("--if-match 不能为空").into());
    }
    let revision_id =
        resolve_revision_id_with_store(client, server, store, workspace, node, revision_raw)
            .await?;
    let url = endpoint(
        server,
        &[
            "v1",
            "workspaces",
            workspace,
            "files",
            "nodes",
            node,
            "revisions",
            &revision_id,
            "restore",
        ],
    )?;
    let body = serde_json::to_vec(&serde_json::json!({
        "note": note.map(str::trim).filter(|value| !value.is_empty()),
    }))?;
    let response = execute_authorized_with_store(client, server, store, |token| {
        let client = client.clone();
        let url = url.clone();
        let body = body.clone();
        let etag = trimmed_etag.to_string();
        async move {
            Ok(client
                .post(url)
                .bearer_auth(token)
                .header(header::IF_MATCH, etag)
                .header(header::CONTENT_TYPE, "application/json")
                .body(body))
        }
    })
    .await?;
    Ok(response.json().await?)
}

fn format_diff_human(value: &Value) -> String {
    let base = &value["base"];
    let target = &value["target"];
    let summary = &value["summary"];
    let mode = value["compareMode"].as_str().unwrap_or("unknown");
    let mut lines = vec![
        format!(
            "--- v{} ({}) · {} ({})",
            base["revisionNumber"].as_i64().unwrap_or(0),
            base["id"].as_str().unwrap_or("?"),
            base["authorDisplayName"].as_str().unwrap_or("?"),
            base["createdAt"].as_str().unwrap_or("")
        ),
        format!(
            "+++ v{} ({}) · {} ({})",
            target["revisionNumber"].as_i64().unwrap_or(0),
            target["id"].as_str().unwrap_or("?"),
            target["authorDisplayName"].as_str().unwrap_or("?"),
            target["createdAt"].as_str().unwrap_or("")
        ),
        format!(
            "[compareMode={mode}] +{} -{} delta={}B hunks={}",
            summary["addedLines"].as_i64().unwrap_or(0),
            summary["removedLines"].as_i64().unwrap_or(0),
            summary["deltaBytes"].as_i64().unwrap_or(0),
            summary["hunkCount"].as_i64().unwrap_or(0),
        ),
    ];

    match mode {
        "identical" => lines.push("两个版本内容完全一致。".into()),
        "text_diff" => {
            if let Some(patch) = value.get("unifiedDiff").and_then(Value::as_str) {
                if !patch.is_empty() {
                    lines.push(patch.trim_end_matches('\n').to_string());
                } else {
                    lines.push("（无正文文本行变更）".into());
                }
            } else {
                lines.push(
                    "（未返回 Patch 正文；如需 Unified Diff 请改用 --mode full 或 --mode patch）"
                        .into(),
                );
            }
            if summary["patchTruncated"].as_bool().unwrap_or(false) {
                lines.push(
                    "[提示] 差异较大，服务端已按安全上限截断（patchTruncated=true）。".into(),
                );
            }
        }
        "too_large" => {
            let reason = value["exceededReason"].as_str().unwrap_or("limit");
            lines.push(format!(
                "文件超出交互式 Diff 阈值（{reason}），请使用 revision-get 分别下载比较。"
            ));
        }
        "timeout" => {
            lines.push(
                "差异计算超时（compareMode=timeout），请使用 revision-get 下载后在本地比对。"
                    .into(),
            );
        }
        "image" => {
            lines.push("图片版本不支持文本 Patch，请使用 revision-get 下载或浏览器查看。".into());
        }
        "pdf_visual" => {
            lines.push("PDF 版本暂不输出文本 Diff，请使用隔离查看器或 revision-get 下载。".into());
        }
        _ => {
            lines.push("二进制版本不支持文本 Diff，请使用 revision-get 分别下载。".into());
        }
    }
    lines.join("\n")
}

async fn print_json(response: Response) -> Result<()> {
    print_json_with_idle(response, download::RESPONSE_BODY_IDLE_TIMEOUT).await
}

async fn print_json_with_idle(response: Response, idle: std::time::Duration) -> Result<()> {
    let body = download::read_response_body_idle(response, idle).await?;
    let value: Value = serde_json::from_slice(&body)?;
    println!("{}", serde_json::to_string_pretty(&value)?);
    Ok(())
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
struct FileTreeNode {
    #[serde(default)]
    id: String,
    #[serde(default)]
    name: String,
    #[serde(default)]
    kind: i32,
    #[serde(default)]
    description: String,
    #[serde(default)]
    tags: Vec<String>,
    #[serde(default)]
    tree_version: i64,
    #[serde(default)]
    current_revision_id: Option<String>,
    #[serde(default)]
    has_children: bool,
}

#[derive(Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
struct FileTreeChildrenResponse {
    #[serde(default)]
    parent_id: Option<String>,
    #[serde(default)]
    nodes: Vec<FileTreeNode>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct TreeOutputNode {
    id: String,
    name: String,
    path: String,
    kind: i32,
    kind_name: &'static str,
    description: String,
    tags: Vec<String>,
    tree_version: i64,
    current_revision_id: Option<String>,
    has_children: bool,
    children: Vec<TreeOutputNode>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct TreeOutput {
    workspace_id: String,
    parent_id: String,
    truncated: bool,
    nodes: Vec<TreeOutputNode>,
}

struct TreeOptions {
    parent: Option<String>,
    recursive: bool,
    max_depth: Option<usize>,
    kinds: Vec<TreeKind>,
    format: TreeFormat,
}

#[derive(Debug)]
struct TreeResult {
    stdout: String,
    warning: Option<String>,
}

fn validate_tree_parent(parent: Option<&str>) -> Result<()> {
    if let Some(parent) = parent
        && !looks_like_uuid(parent)
    {
        return Err(failure("--parent 必须使用 UUID").into());
    }
    Ok(())
}

fn is_tree_fast_path(options: &TreeOptions) -> bool {
    options.format == TreeFormat::Json
        && options.parent.is_none()
        && !options.recursive
        && options.max_depth.is_none()
        && options.kinds.is_empty()
}

fn tree_children_url(server: &Url, workspace: &str, parent: Option<&str>) -> Result<Url> {
    let mut url = endpoint(server, &["v1", "workspaces", workspace, "files", "tree"])?;
    if let Some(parent) = parent.filter(|value| !value.is_empty()) {
        url.query_pairs_mut().append_pair("parentId", parent);
    }
    Ok(url)
}

async fn fetch_raw_tree_response<S: TokenStore>(
    client: &Client,
    server: &Url,
    store: &S,
    workspace: &str,
    parent: Option<&str>,
) -> Result<Response> {
    let url = tree_children_url(server, workspace, parent)?;
    execute_authorized_with_store(client, server, store, |token| {
        let client = client.clone();
        let url = url.clone();
        async move { Ok(client.get(url).bearer_auth(token)) }
    })
    .await
}

async fn execute_tree_fast_path<S: TokenStore>(
    client: &Client,
    server: &Url,
    store: &S,
    workspace: &str,
) -> Result<()> {
    print_json(fetch_raw_tree_response(client, server, store, workspace, None).await?).await
}

async fn fetch_tree_children<S: TokenStore>(
    client: &Client,
    server: &Url,
    store: &S,
    workspace: &str,
    parent: String,
) -> Result<(String, Vec<FileTreeNode>)> {
    let response = fetch_raw_tree_response(client, server, store, workspace, Some(&parent)).await?;
    let body =
        download::read_response_body_idle(response, download::RESPONSE_BODY_IDLE_TIMEOUT).await?;
    let parsed: FileTreeChildrenResponse = serde_json::from_slice(&body)?;
    let resolved_parent = parsed
        .parent_id
        .filter(|value| !value.is_empty())
        .unwrap_or(parent);
    Ok((resolved_parent, parsed.nodes))
}

async fn run_tree<S: TokenStore>(
    client: &Client,
    server: &Url,
    store: &S,
    workspace: &str,
    options: &TreeOptions,
    max_nodes: usize,
) -> Result<()> {
    let result = gather_tree_output(client, server, store, workspace, options, max_nodes).await?;
    if !result.stdout.is_empty() {
        print!("{}", result.stdout);
    }
    if let Some(warning) = result.warning {
        eprintln!("{warning}");
    }
    Ok(())
}

async fn gather_tree_output<S: TokenStore>(
    client: &Client,
    server: &Url,
    store: &S,
    workspace: &str,
    options: &TreeOptions,
    max_nodes: usize,
) -> Result<TreeResult> {
    validate_tree_parent(options.parent.as_deref())?;
    let effective_depth = if options.recursive || options.max_depth.is_some() {
        options.max_depth.unwrap_or(DEFAULT_MAX_TREE_DEPTH)
    } else {
        1
    };
    let kind_codes: Vec<i32> = options.kinds.iter().map(|kind| kind.code()).collect();
    let mut collector = TreeCollector {
        fetch: |parent: String| {
            let client = client.clone();
            let server = server.clone();
            let workspace = workspace.to_string();
            async move { fetch_tree_children(&client, &server, store, &workspace, parent).await }
        },
        visited: HashSet::new(),
        max_depth: effective_depth,
        max_nodes,
        count: 0,
        truncated: false,
    };
    let (parent_id, nodes) = collector.collect(options.parent.clone()).await?;
    let warning = (collector.truncated && options.format != TreeFormat::Json)
        .then(|| format!("警告：节点数已达上限 {max_nodes}，树输出已截断。"));

    let stdout = match options.format {
        TreeFormat::Json => {
            let nodes = prune_tree_nodes(nodes, &kind_codes);
            let output = TreeOutput {
                workspace_id: workspace.to_string(),
                parent_id,
                truncated: collector.truncated,
                nodes,
            };
            format!("{}\n", serde_json::to_string_pretty(&output)?)
        }
        TreeFormat::Tree => {
            let nodes = prune_tree_nodes(nodes, &kind_codes);
            format_tree_text(&nodes)
        }
        TreeFormat::Paths => format_paths_text(&nodes, &kind_codes),
    };
    Ok(TreeResult { stdout, warning })
}

struct TreeCollector<F> {
    fetch: F,
    visited: HashSet<String>,
    max_depth: usize,
    max_nodes: usize,
    count: usize,
    truncated: bool,
}

impl<F, Fut> TreeCollector<F>
where
    F: FnMut(String) -> Fut,
    Fut: std::future::Future<Output = Result<(String, Vec<FileTreeNode>)>>,
{
    async fn collect(&mut self, parent: Option<String>) -> Result<(String, Vec<TreeOutputNode>)> {
        let (parent_id, roots) = (self.fetch)(parent.clone().unwrap_or_default()).await?;
        let root_id = if parent_id.is_empty() {
            parent.unwrap_or_default()
        } else {
            parent_id
        };
        if !root_id.is_empty() {
            self.visited.insert(root_id.clone());
        }
        let nodes = self.expand(roots, String::new(), 1).await?;
        Ok((root_id, nodes))
    }

    fn expand(
        &mut self,
        nodes: Vec<FileTreeNode>,
        prefix: String,
        depth: usize,
    ) -> std::pin::Pin<Box<dyn std::future::Future<Output = Result<Vec<TreeOutputNode>>> + '_>>
    {
        Box::pin(async move {
            let mut output = Vec::new();
            for node in nodes {
                if !self.visited.insert(node.id.clone()) {
                    continue;
                }
                if self.count >= self.max_nodes {
                    self.truncated = true;
                    break;
                }
                self.count += 1;
                let path = if prefix.is_empty() {
                    node.name.clone()
                } else {
                    format!("{prefix}/{}", node.name)
                };
                let should_descend = depth < self.max_depth && node.has_children;
                let children = if should_descend {
                    if self.count >= self.max_nodes {
                        self.truncated = true;
                        Vec::new()
                    } else {
                        let (_, children) = (self.fetch)(node.id.clone()).await?;
                        self.expand(children, path.clone(), depth + 1).await?
                    }
                } else {
                    Vec::new()
                };
                output.push(TreeOutputNode {
                    id: node.id,
                    name: node.name,
                    path,
                    kind: node.kind,
                    kind_name: tree_kind_name(node.kind),
                    description: node.description,
                    tags: node.tags,
                    tree_version: node.tree_version,
                    current_revision_id: node.current_revision_id,
                    has_children: node.has_children,
                    children,
                });
            }
            Ok(output)
        })
    }
}

fn link_audit_url(
    server: &Url,
    workspace: &str,
    root: Option<&str>,
    node: Option<&str>,
    include_valid: bool,
    limit: Option<usize>,
) -> Result<Url> {
    let mut url = endpoint(
        server,
        &["v1", "workspaces", workspace, "files", "link-audit"],
    )?;
    {
        let mut pairs = url.query_pairs_mut();
        if let Some(root) = root {
            pairs.append_pair("rootNodeId", root);
        }
        if let Some(node) = node {
            pairs.append_pair("nodeId", node);
        }
        if include_valid {
            pairs.append_pair("includeValid", "true");
        }
        if let Some(limit) = limit {
            pairs.append_pair("limit", &limit.to_string());
        }
    }
    Ok(url)
}

fn format_link_audit_summary(payload: &Value) -> (String, Option<String>) {
    let scope = payload["scope"].as_str().unwrap_or("workspace");
    let scanned = payload["scannedDocuments"].as_u64().unwrap_or(0);
    let total = payload["totalLinksChecked"].as_u64().unwrap_or(0);
    let valid_count = payload["validLinkCount"].as_u64().unwrap_or(0);
    let broken_count = payload["brokenLinkCount"].as_u64().unwrap_or(0);
    let truncated = payload["truncated"].as_bool().unwrap_or(false);

    let mut out = String::new();
    out.push_str(&format!(
        "范围: {scope} | 已扫描文档: {scanned} | 检查链接: {total} | 有效: {valid_count} | 断链: {broken_count}\n"
    ));

    if let Some(broken) = payload["brokenLinks"].as_array()
        && !broken.is_empty()
    {
        out.push_str("\n断链:\n");
        for item in broken {
            let source = item["sourcePath"].as_str().unwrap_or("");
            let target = item["rawTarget"].as_str().unwrap_or("");
            let reason = item["reason"].as_str().unwrap_or("");
            out.push_str(&format!("  - {source} -> {target} ({reason})\n"));
        }
    }

    if let Some(unreadable) = payload["unreadableNodes"].as_array()
        && !unreadable.is_empty()
    {
        out.push_str("\n异常文档:\n");
        for item in unreadable {
            let path = item["path"].as_str().unwrap_or("");
            let reason = item["reason"].as_str().unwrap_or("");
            out.push_str(&format!("  - {path} ({reason})\n"));
        }
    }

    if let Some(backlinks) = payload["backlinks"].as_array()
        && !backlinks.is_empty()
    {
        out.push_str("\n反向链接 (Top 10):\n");
        for item in backlinks.iter().take(10) {
            let path = item["targetPath"].as_str().unwrap_or("");
            let count = item["incomingCount"].as_u64().unwrap_or(0);
            out.push_str(&format!("  - {path} ({count})\n"));
        }
    }

    let warning = truncated.then(|| "警告：结果数量已达 limit 上限，列表已截断。".to_string());
    (out, warning)
}

fn tree_kind_name(kind: i32) -> &'static str {
    match kind {
        0 => "folder",
        1 => "markdown",
        2 => "html",
        3 => "image",
        4 => "asset",
        _ => "unknown",
    }
}

fn prune_tree_nodes(nodes: Vec<TreeOutputNode>, kinds: &[i32]) -> Vec<TreeOutputNode> {
    if kinds.is_empty() {
        return nodes;
    }
    let mut result = Vec::new();
    for mut node in nodes {
        node.children = prune_tree_nodes(node.children, kinds);
        if kinds.contains(&node.kind) || !node.children.is_empty() {
            result.push(node);
        }
    }
    result
}

fn format_tree_text(nodes: &[TreeOutputNode]) -> String {
    let mut output = String::new();
    for (index, node) in nodes.iter().enumerate() {
        render_tree_node(node, "", index + 1 == nodes.len(), &mut output);
    }
    output
}

fn render_tree_node(node: &TreeOutputNode, prefix: &str, last: bool, output: &mut String) {
    let connector = if last { "└── " } else { "├── " };
    output.push_str(prefix);
    output.push_str(connector);
    output.push_str(&node.name);
    if node.kind == 0 {
        output.push('/');
    }
    output.push('\n');
    let child_prefix = format!("{prefix}{}", if last { "    " } else { "│   " });
    for (index, child) in node.children.iter().enumerate() {
        render_tree_node(
            child,
            &child_prefix,
            index + 1 == node.children.len(),
            output,
        );
    }
}

fn format_paths_text(nodes: &[TreeOutputNode], kinds: &[i32]) -> String {
    let mut output = String::new();
    for node in nodes {
        collect_paths(node, kinds, &mut output);
    }
    output
}

fn collect_paths(node: &TreeOutputNode, kinds: &[i32], output: &mut String) {
    if kinds.is_empty() || kinds.contains(&node.kind) {
        output.push_str(&node.path);
        if node.kind == 0 {
            output.push('/');
        }
        output.push('\n');
    }
    for child in &node.children {
        collect_paths(child, kinds, output);
    }
}

fn file_type(path: &Path) -> Result<&'static str> {
    match path
        .extension()
        .and_then(|part| part.to_str())
        .map(str::to_ascii_lowercase)
        .as_deref()
    {
        Some("md") => Ok("text/markdown"),
        Some("html" | "htm") => Ok("text/html"),
        Some("png") => Ok("image/png"),
        Some("jpg" | "jpeg") => Ok("image/jpeg"),
        Some("gif") => Ok("image/gif"),
        Some("webp") => Ok("image/webp"),
        Some("pdf") => Ok("application/pdf"),
        Some("pptx") => {
            Ok("application/vnd.openxmlformats-officedocument.presentationml.presentation")
        }
        Some("mp4") => Ok("video/mp4"),
        Some("mp3") => Ok("audio/mpeg"),
        Some("m4a") => Ok("audio/mp4"),
        // 附件类资产统一声明为不透明字节；具体白名单由服务端判定。
        Some(
            "ppt" | "doc" | "xls" | "docx" | "xlsx" | "odt" | "ods" | "odp" | "rtf" | "txt" | "csv"
            | "tsv" | "json" | "xml" | "yaml" | "yml" | "log" | "sql" | "tex" | "bmp" | "avif"
            | "tif" | "tiff" | "heic" | "ico" | "webm" | "mov" | "avi" | "mkv" | "flv" | "wmv"
            | "m4v" | "wav" | "ogg" | "opus" | "flac" | "aac" | "zip" | "rar" | "7z" | "tar" | "gz"
            | "tgz" | "psd" | "ai" | "sketch" | "fig" | "dwg",
        ) => Ok("application/octet-stream"),
        _ => Err(failure("仅支持 Markdown、HTML、图片与已登记的资产 / 附件扩展名").into()),
    }
}

fn site_type(path: &Path) -> Result<&'static str> {
    match path
        .extension()
        .and_then(|part| part.to_str())
        .map(str::to_ascii_lowercase)
        .as_deref()
    {
        Some("zip") => Ok("application/zip"),
        Some("html" | "htm") => Ok("text/html"),
        _ => Err(failure("站点发布文件必须是 HTML 或 ZIP").into()),
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum PrereleaseIdentifier {
    Numeric(u64),
    AlphaNumeric(String),
}

impl Ord for PrereleaseIdentifier {
    fn cmp(&self, other: &Self) -> std::cmp::Ordering {
        match (self, other) {
            (Self::Numeric(a), Self::Numeric(b)) => a.cmp(b),
            (Self::Numeric(_), Self::AlphaNumeric(_)) => std::cmp::Ordering::Less,
            (Self::AlphaNumeric(_), Self::Numeric(_)) => std::cmp::Ordering::Greater,
            (Self::AlphaNumeric(a), Self::AlphaNumeric(b)) => a.cmp(b),
        }
    }
}

impl PartialOrd for PrereleaseIdentifier {
    fn partial_cmp(&self, other: &Self) -> Option<std::cmp::Ordering> {
        Some(self.cmp(other))
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct SemVer {
    major: u64,
    minor: u64,
    patch: u64,
    prerelease: Vec<PrereleaseIdentifier>,
}

impl Ord for SemVer {
    fn cmp(&self, other: &Self) -> std::cmp::Ordering {
        (self.major, self.minor, self.patch)
            .cmp(&(other.major, other.minor, other.patch))
            .then_with(
                || match (self.prerelease.is_empty(), other.prerelease.is_empty()) {
                    (true, true) => std::cmp::Ordering::Equal,
                    (true, false) => std::cmp::Ordering::Greater,
                    (false, true) => std::cmp::Ordering::Less,
                    (false, false) => self.prerelease.cmp(&other.prerelease),
                },
            )
    }
}

impl PartialOrd for SemVer {
    fn partial_cmp(&self, other: &Self) -> Option<std::cmp::Ordering> {
        Some(self.cmp(other))
    }
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PublicDownloadItem {
    id: String,
    available: bool,
    #[serde(default)]
    version: Option<String>,
    #[serde(default)]
    min_supported_version: Option<String>,
    #[serde(default)]
    commit: Option<String>,
    #[serde(default)]
    sha256: Option<String>,
    #[serde(default)]
    notes: Option<String>,
    #[serde(default)]
    published_at: Option<String>,
    #[serde(default)]
    download_path: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
enum UpdateStatus {
    UpdateRequired,
    UpdateAvailable,
    UpToDate,
    Unavailable,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct UpdateCheckReport {
    status: UpdateStatus,
    platform: Option<String>,
    artifact_id: Option<String>,
    server: String,
    current_version: String,
    current_commit: Option<String>,
    latest_version: Option<String>,
    min_supported_version: Option<String>,
    latest_commit: Option<String>,
    sha256: Option<String>,
    notes: Option<String>,
    published_at: Option<String>,
    download_path: Option<String>,
    download_url: Option<String>,
}

#[derive(Debug, Default, Serialize, Deserialize)]
struct UpdateCheckCacheFile {
    #[serde(default)]
    servers: BTreeMap<String, UpdateCacheEntry>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct UpdateCacheEntry {
    checked_at: u64,
    #[serde(default)]
    latest_version: Option<String>,
    #[serde(default)]
    min_supported_version: Option<String>,
    #[serde(default)]
    latest_commit: Option<String>,
    #[serde(default)]
    notes: Option<String>,
}

fn should_run_passive_update_check(command: &Command) -> bool {
    !matches!(
        command,
        Command::Update { .. }
            | Command::Auth { .. }
            | Command::Request(RequestArgs {
                response_meta: true,
                ..
            })
    )
}

fn is_passive_update_check_disabled() -> bool {
    is_update_check_disabled_value(std::env::var("CAIRN_NO_UPDATE_CHECK").ok().as_deref())
}

fn is_update_check_disabled_value(value: Option<&str>) -> bool {
    matches!(
        value.map(str::trim),
        Some("1" | "true" | "TRUE" | "yes" | "YES")
    )
}

fn current_skill_platform() -> Option<&'static str> {
    match (std::env::consts::OS, std::env::consts::ARCH) {
        ("windows", "x86_64") => Some("windows-x64"),
        ("macos", "aarch64") => Some("macos-arm64"),
        ("macos", "x86_64") => Some("macos-x64"),
        ("linux", "x86_64") => Some("linux-x64"),
        _ => None,
    }
}

fn parse_semver(raw: &str) -> Option<SemVer> {
    let trimmed = raw.trim();
    if trimmed.contains('+') {
        return None;
    }
    let (core, prerelease_raw) = match trimmed.split_once('-') {
        Some((core, pre)) => (core, Some(pre)),
        None => (trimmed, None),
    };
    let mut parts = core.split('.');
    let major = parse_semver_part(parts.next()?)?;
    let minor = parse_semver_part(parts.next()?)?;
    let patch = parse_semver_part(parts.next()?)?;
    if parts.next().is_some() {
        return None;
    }
    let prerelease = match prerelease_raw {
        Some(pre) => {
            if pre.is_empty() {
                return None;
            }
            pre.split('.')
                .map(parse_prerelease_identifier)
                .collect::<Option<Vec<_>>>()?
        }
        None => Vec::new(),
    };
    Some(SemVer {
        major,
        minor,
        patch,
        prerelease,
    })
}

fn parse_prerelease_identifier(part: &str) -> Option<PrereleaseIdentifier> {
    if part.is_empty() || !part.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-') {
        return None;
    }
    if part.bytes().all(|b| b.is_ascii_digit()) {
        if part.len() > 1 && part.starts_with('0') {
            return None;
        }
        return part.parse::<u64>().ok().map(PrereleaseIdentifier::Numeric);
    }
    Some(PrereleaseIdentifier::AlphaNumeric(part.to_string()))
}

fn parse_semver_part(part: &str) -> Option<u64> {
    if part.is_empty() || !part.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    if part.len() > 1 && part.starts_with('0') {
        return None;
    }
    part.parse().ok()
}

fn normalize_non_empty(raw: Option<&str>) -> Option<String> {
    raw.map(str::trim)
        .filter(|value| !value.is_empty())
        .map(ToOwned::to_owned)
}

fn normalize_hex40(raw: Option<&str>) -> Option<String> {
    let value = raw?.trim();
    if value.len() == 40 && value.bytes().all(|b| b.is_ascii_hexdigit()) {
        Some(value.to_ascii_lowercase())
    } else {
        None
    }
}

fn read_local_manifest_commit() -> Option<String> {
    let exe = std::env::current_exe().ok()?;
    read_local_manifest_commit_from_exe(&exe)
}

fn read_local_manifest_commit_from_exe(exe_path: &Path) -> Option<String> {
    let manifest_path = exe_path.parent()?.parent()?.join("manifest.json");
    let metadata = std::fs::metadata(&manifest_path).ok()?;
    if metadata.len() == 0 || metadata.len() > MAX_LOCAL_MANIFEST_BYTES {
        return None;
    }
    let bytes = std::fs::read(&manifest_path).ok()?;
    if bytes.len() as u64 > MAX_LOCAL_MANIFEST_BYTES {
        return None;
    }
    let value: Value = serde_json::from_slice(&bytes).ok()?;
    normalize_hex40(value.get("commit").and_then(Value::as_str))
}

fn safe_download_url(server: &Url, raw_path: &str) -> Result<Url> {
    let trimmed = raw_path.trim();
    let Some(rest) = trimmed.strip_prefix("/downloads/") else {
        return Err(failure("服务端返回的下载路径必须以 /downloads/ 开头").into());
    };
    if rest.is_empty()
        || rest.starts_with('.')
        || trimmed.contains("..")
        || trimmed.contains('\\')
        || trimmed.contains('?')
        || trimmed.contains('#')
        || !rest
            .chars()
            .all(|ch| ch.is_ascii_alphanumeric() || matches!(ch, '-' | '_' | '.'))
    {
        return Err(failure("服务端返回的下载路径不安全，已拒绝").into());
    }
    let joined = server.join(trimmed)?;
    if joined.origin() != server.origin()
        || !joined.path().starts_with("/downloads/")
        || joined.path().contains("..")
    {
        return Err(failure("服务端返回的下载路径离开当前站点，已拒绝").into());
    }
    Ok(joined)
}

fn evaluate_update_status(
    current_version: &str,
    current_commit: Option<&str>,
    latest_version: Option<&str>,
    min_supported_version: Option<&str>,
    latest_commit: Option<&str>,
) -> UpdateStatus {
    let Some(current) = parse_semver(current_version) else {
        return UpdateStatus::Unavailable;
    };
    if let Some(min_ver) = min_supported_version.and_then(parse_semver)
        && current < min_ver
    {
        return UpdateStatus::UpdateRequired;
    }
    let Some(latest) = latest_version.and_then(parse_semver) else {
        return UpdateStatus::Unavailable;
    };
    if latest > current {
        return UpdateStatus::UpdateAvailable;
    }
    if latest == current
        && let (Some(local_sha), Some(remote_sha)) = (
            normalize_hex40(current_commit),
            normalize_hex40(latest_commit),
        )
        && local_sha != remote_sha
    {
        return UpdateStatus::UpdateAvailable;
    }
    UpdateStatus::UpToDate
}

fn evaluate_catalog_for_update(
    server: &Url,
    platform: Option<&str>,
    current_version: &str,
    current_commit: Option<&str>,
    items: &[PublicDownloadItem],
) -> Result<UpdateCheckReport> {
    let normalized_local_commit = normalize_hex40(current_commit);
    let Some(platform_name) = platform else {
        return Ok(UpdateCheckReport {
            status: UpdateStatus::Unavailable,
            platform: None,
            artifact_id: None,
            server: server.as_str().to_string(),
            current_version: current_version.to_string(),
            current_commit: normalized_local_commit,
            latest_version: None,
            min_supported_version: None,
            latest_commit: None,
            sha256: None,
            notes: None,
            published_at: None,
            download_path: None,
            download_url: None,
        });
    };

    let artifact_id = format!("skill-{platform_name}");
    let Some(item) = items
        .iter()
        .find(|entry| entry.id == artifact_id && entry.available)
    else {
        return Ok(UpdateCheckReport {
            status: UpdateStatus::Unavailable,
            platform: Some(platform_name.to_string()),
            artifact_id: Some(artifact_id),
            server: server.as_str().to_string(),
            current_version: current_version.to_string(),
            current_commit: normalized_local_commit,
            latest_version: None,
            min_supported_version: None,
            latest_commit: None,
            sha256: None,
            notes: None,
            published_at: None,
            download_path: None,
            download_url: None,
        });
    };

    let candidate_path = match normalize_non_empty(item.download_path.as_deref()) {
        Some(path) => path,
        None => format!("/downloads/{}", item.id),
    };
    let download_url = safe_download_url(server, &candidate_path)?;
    let latest_version = normalize_non_empty(item.version.as_deref());
    let min_supported_version = normalize_non_empty(item.min_supported_version.as_deref());
    let latest_commit = normalize_hex40(item.commit.as_deref());

    let status = evaluate_update_status(
        current_version,
        normalized_local_commit.as_deref(),
        latest_version.as_deref(),
        min_supported_version.as_deref(),
        latest_commit.as_deref(),
    );

    Ok(UpdateCheckReport {
        status,
        platform: Some(platform_name.to_string()),
        artifact_id: Some(artifact_id),
        server: server.as_str().to_string(),
        current_version: current_version.to_string(),
        current_commit: normalized_local_commit,
        latest_version,
        min_supported_version,
        latest_commit,
        sha256: normalize_non_empty(item.sha256.as_deref()),
        notes: normalize_non_empty(item.notes.as_deref()),
        published_at: normalize_non_empty(item.published_at.as_deref()),
        download_path: Some(candidate_path),
        download_url: Some(download_url.to_string()),
    })
}

async fn fetch_public_downloads(
    server: &Url,
    timeout: Duration,
) -> Result<Vec<PublicDownloadItem>> {
    let client = transport::client_builder().timeout(timeout).build()?;
    let url = endpoint(server, &["downloads"])?;
    let response = checked(client.get(url).send().await?).await?;
    Ok(response.json::<Vec<PublicDownloadItem>>().await?)
}

fn default_update_cache_path() -> Option<PathBuf> {
    let base = if cfg!(target_os = "windows") {
        std::env::var_os("LOCALAPPDATA")
            .map(PathBuf::from)
            .or_else(|| {
                std::env::var_os("USERPROFILE")
                    .map(|home| PathBuf::from(home).join("AppData").join("Local"))
            })
    } else if cfg!(target_os = "macos") {
        std::env::var_os("XDG_CACHE_HOME")
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
            .or_else(|| {
                std::env::var_os("HOME")
                    .map(|home| PathBuf::from(home).join("Library").join("Caches"))
            })
    } else {
        std::env::var_os("XDG_CACHE_HOME")
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
            .or_else(|| std::env::var_os("HOME").map(|home| PathBuf::from(home).join(".cache")))
    }?;
    Some(base.join("cairn").join("update-check.json"))
}

fn load_update_cache(path: &Path) -> UpdateCheckCacheFile {
    let Ok(metadata) = std::fs::metadata(path) else {
        return UpdateCheckCacheFile::default();
    };
    if metadata.len() == 0 || metadata.len() > MAX_UPDATE_CACHE_BYTES {
        return UpdateCheckCacheFile::default();
    }
    std::fs::read(path)
        .ok()
        .and_then(|bytes| serde_json::from_slice::<UpdateCheckCacheFile>(&bytes).ok())
        .unwrap_or_default()
}

fn save_update_cache_entry(path: &Path, server: &Url, entry: UpdateCacheEntry) {
    let Some(parent) = path.parent() else {
        return;
    };
    if std::fs::create_dir_all(parent).is_err() {
        return;
    }
    let mut cache = load_update_cache(path);
    cache.servers.insert(server.as_str().to_string(), entry);
    let Ok(bytes) = serde_json::to_vec_pretty(&cache) else {
        return;
    };
    let tmp_name = format!(
        "update-check.{}.{}.tmp",
        std::process::id(),
        now().unwrap_or(0)
    );
    let tmp_path = parent.join(tmp_name);
    if std::fs::write(&tmp_path, bytes).is_ok() && std::fs::rename(&tmp_path, path).is_err() {
        let _ = std::fs::remove_file(&tmp_path);
    }
}

async fn run_update_check(
    server: &Url,
    platform: Option<&str>,
    current_version: &str,
    current_commit: Option<&str>,
    cache_path: Option<&Path>,
    now_secs: u64,
) -> Result<UpdateCheckReport> {
    let items = fetch_public_downloads(server, UPDATE_CHECK_TIMEOUT).await?;
    let report =
        evaluate_catalog_for_update(server, platform, current_version, current_commit, &items)?;
    if let Some(path) = cache_path {
        save_update_cache_entry(
            path,
            server,
            UpdateCacheEntry {
                checked_at: now_secs,
                latest_version: report.latest_version.clone(),
                min_supported_version: report.min_supported_version.clone(),
                latest_commit: report.latest_commit.clone(),
                notes: report.notes.clone(),
            },
        );
    }
    Ok(report)
}

async fn passive_update_check(
    server: &Url,
    platform: Option<&str>,
    current_version: &str,
    current_commit: Option<&str>,
    cache_path: Option<&Path>,
    now_secs: u64,
    timeout: Duration,
) -> Option<String> {
    platform?;
    if let Some(path) = cache_path {
        let cache = load_update_cache(path);
        if let Some(entry) = cache.servers.get(server.as_str())
            && now_secs >= entry.checked_at
            && now_secs - entry.checked_at < UPDATE_CACHE_TTL_SECS
        {
            return format_passive_update_notice(
                current_version,
                current_commit,
                entry.latest_version.as_deref(),
                entry.min_supported_version.as_deref(),
                entry.latest_commit.as_deref(),
            );
        }
    }

    let items = fetch_public_downloads(server, timeout).await.ok()?;
    let report =
        evaluate_catalog_for_update(server, platform, current_version, current_commit, &items)
            .ok()?;
    if let Some(path) = cache_path {
        save_update_cache_entry(
            path,
            server,
            UpdateCacheEntry {
                checked_at: now_secs,
                latest_version: report.latest_version.clone(),
                min_supported_version: report.min_supported_version.clone(),
                latest_commit: report.latest_commit.clone(),
                notes: report.notes.clone(),
            },
        );
    }
    format_passive_update_notice(
        current_version,
        current_commit,
        report.latest_version.as_deref(),
        report.min_supported_version.as_deref(),
        report.latest_commit.as_deref(),
    )
}

fn format_passive_update_notice(
    current_version: &str,
    current_commit: Option<&str>,
    latest_version: Option<&str>,
    min_supported_version: Option<&str>,
    latest_commit: Option<&str>,
) -> Option<String> {
    let status = evaluate_update_status(
        current_version,
        current_commit,
        latest_version,
        min_supported_version,
        latest_commit,
    );
    match status {
        UpdateStatus::UpdateRequired => {
            let min_text = min_supported_version.unwrap_or("新版");
            let latest_text = latest_version.unwrap_or(min_text);
            Some(format!(
                "[cairn] 当前版本 v{current_version} 低于最低支持版本 v{min_text}，请升级至 v{latest_text}（运行 `cairn update check` 查看升级方式）"
            ))
        }
        UpdateStatus::UpdateAvailable => {
            let latest_text = latest_version.unwrap_or(current_version);
            if latest_text != current_version {
                Some(format!(
                    "[cairn] 发现新版本 v{current_version} -> v{latest_text}（运行 `cairn update check` 查看详情与下载地址）"
                ))
            } else {
                Some(format!(
                    "[cairn] 发现同版本新构建 v{current_version}（运行 `cairn update check` 查看详情与下载地址）"
                ))
            }
        }
        UpdateStatus::UpToDate | UpdateStatus::Unavailable => None,
    }
}

fn write_update_check_output(
    out: &mut impl io::Write,
    report: &UpdateCheckReport,
    json: bool,
) -> Result<()> {
    if json {
        writeln!(out, "{}", serde_json::to_string_pretty(report)?)?;
    } else {
        writeln!(out, "{}", format_update_check_human(report))?;
    }
    out.flush()?;
    Ok(())
}

fn emit_passive_update_notice(err: &mut impl io::Write, notice: &str) {
    let _ = writeln!(err, "{notice}");
    let _ = err.flush();
}

fn format_update_check_human(report: &UpdateCheckReport) -> String {
    let mut lines = Vec::new();
    let headline = match report.status {
        UpdateStatus::UpdateRequired => "检查结果：当前版本过旧，必须升级（update_required）",
        UpdateStatus::UpdateAvailable => "检查结果：发现新版本可升级（update_available）",
        UpdateStatus::UpToDate => "检查结果：当前已是最新版本（up_to_date）",
        UpdateStatus::Unavailable => "检查结果：暂未获取到当前平台的可用版本信息（unavailable）",
    };
    lines.push(headline.to_string());
    lines.push(format!("站点地址：{}", report.server));
    if let Some(ref platform) = report.platform {
        lines.push(format!("当前平台：{platform}"));
    }
    let current_suffix = report
        .current_commit
        .as_deref()
        .map(|sha| format!(" ({})", sha.chars().take(7).collect::<String>()))
        .unwrap_or_default();
    lines.push(format!(
        "当前版本：v{}{current_suffix}",
        report.current_version
    ));

    if let Some(ref latest) = report.latest_version {
        let latest_suffix = report
            .latest_commit
            .as_deref()
            .map(|sha| format!(" ({})", sha.chars().take(7).collect::<String>()))
            .unwrap_or_default();
        lines.push(format!("最新版本：v{latest}{latest_suffix}"));
    }
    if let Some(ref min_ver) = report.min_supported_version {
        lines.push(format!("最低支持版本：v{min_ver}"));
    }
    if let Some(ref notes) = report.notes {
        lines.push(format!("更新说明：{notes}"));
    }
    if let Some(ref sha256) = report.sha256 {
        lines.push(format!("包 SHA-256：{sha256}"));
    }
    if let Some(ref url) = report.download_url {
        lines.push(format!("下载地址：{url}"));
    }
    if matches!(
        report.status,
        UpdateStatus::UpdateRequired | UpdateStatus::UpdateAvailable
    ) {
        lines.push(
            "升级步骤：下载上方 Skill ZIP 并覆盖解压到原 cairn 目录（设备凭据保存在系统凭据库中，无需重新登录）；完成后执行 `cairn --version` 核验。"
                .to_string(),
        );
    }
    lines.join("\n")
}

fn failure(message: impl Into<String>) -> io::Error {
    io::Error::other(message.into())
}

fn build_search_url(
    server: &Url,
    query: Option<&str>,
    kind: Option<SearchKind>,
    tag: Option<&str>,
    limit: Option<u16>,
    cursor: Option<&str>,
) -> Result<Url> {
    let query = query.map(str::trim).filter(|value| !value.is_empty());
    let tag = tag.map(str::trim).filter(|value| !value.is_empty());
    if query.is_none() && tag.is_none() {
        return Err(failure("请提供关键词或 --tag 标签").into());
    }
    let cursor = match cursor {
        Some(raw) => {
            let trimmed = raw.trim();
            if trimmed.is_empty() {
                return Err(failure("--cursor 不能为空").into());
            }
            Some(trimmed)
        }
        None => None,
    };
    let mut url = endpoint(server, &["v1", "search"])?;
    {
        let mut pairs = url.query_pairs_mut();
        if let Some(query) = query {
            pairs.append_pair("q", query);
        }
        if let Some(kind) = kind {
            pairs.append_pair("type", kind.as_query());
        }
        if let Some(tag) = tag {
            pairs.append_pair("tag", tag);
        }
        if let Some(limit) = limit {
            pairs.append_pair("limit", &limit.to_string());
        }
        if let Some(cursor) = cursor {
            pairs.append_pair("cursor", cursor);
        }
    }
    Ok(url)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::wsl_credential::CredentialBridge as _;
    use serde_json::json;
    use std::io::{BufRead, BufReader, Read, Write};
    use std::net::TcpListener;
    use std::sync::atomic::AtomicBool;
    use std::sync::{Arc, atomic::Ordering};
    use tokio_util::io::ReaderStream;

    const TEST_INSTANCE_ID: &str = "34e29c6b-c7ed-42ce-84bf-e9b0cf6baa98";
    const OTHER_INSTANCE_ID: &str = "dfb7f5b4-c866-4a27-ac72-e959d1a60f95";

    fn reply_json(stream: &mut std::net::TcpStream, status: &str, body: &str) {
        write!(
            stream,
            "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
            body.len()
        ).unwrap();
    }

    fn answer_instance_config(stream: &mut std::net::TcpStream, first: &str) -> bool {
        if !first.starts_with("GET /v1/auth/config ") {
            return false;
        }
        reply_json(
            stream,
            "200 OK",
            &serde_json::json!({"instanceId": TEST_INSTANCE_ID}).to_string(),
        );
        true
    }

    #[test]
    fn api_paths_stay_on_management_api() {
        let server = server_url("https://knowledge.example.com").unwrap();
        assert_eq!(
            api_url(&server, "/v1/sites?query=a%20b").unwrap().as_str(),
            "https://knowledge.example.com/v1/sites?query=a%20b"
        );
        for path in [
            "https://evil.example/v1/sites",
            "//evil.example/v1/sites",
            "/v1/../connect/token",
            "/v1/workspaces/ws//shares",
            "/v1//sites",
            "/v1/sites#fragment",
            "/s/123",
        ] {
            assert!(api_url(&server, path).is_err(), "accepted {path}");
        }
    }

    #[test]
    fn search_command_parses_extended_kinds_limit_and_cursor() {
        for (raw, expected) in [
            ("workspace", SearchKind::Workspace),
            ("project", SearchKind::Project),
            ("requirement", SearchKind::Requirement),
            ("task", SearchKind::Task),
            ("document", SearchKind::Document),
            ("markdown", SearchKind::Markdown),
            ("html", SearchKind::Html),
            ("image", SearchKind::Image),
            ("asset", SearchKind::Asset),
            ("site", SearchKind::Site),
            ("TASK", SearchKind::Task),
            ("Document", SearchKind::Document),
        ] {
            let args = Args::try_parse_from([
                "cairn",
                "search",
                "权限",
                "--kind",
                raw,
                "--limit",
                "20",
                "--cursor",
                "cur_abc123",
            ])
            .unwrap_or_else(|e| panic!("failed to parse --kind {raw}: {e}"));
            match args.command {
                Command::Search {
                    query,
                    kind,
                    tag,
                    limit,
                    cursor,
                } => {
                    assert_eq!(query.as_deref(), Some("权限"));
                    assert_eq!(kind, Some(expected));
                    assert_eq!(tag, None);
                    assert_eq!(limit, Some(20));
                    assert_eq!(cursor.as_deref(), Some("cur_abc123"));
                }
                _ => panic!("expected Command::Search"),
            }
        }

        for valid_limit in ["1", "20", "50"] {
            let args = Args::try_parse_from(["cairn", "search", "q", "--limit", valid_limit])
                .unwrap_or_else(|e| panic!("failed to parse --limit {valid_limit}: {e}"));
            match args.command {
                Command::Search { limit, .. } => {
                    assert_eq!(limit, Some(valid_limit.parse().unwrap()));
                }
                _ => panic!("expected Command::Search"),
            }
        }

        // Invalid kind or out-of-range limit must be rejected by clap.
        assert!(Args::try_parse_from(["cairn", "search", "q", "--kind", "unknown"]).is_err());
        assert!(Args::try_parse_from(["cairn", "search", "q", "--limit", "0"]).is_err());
        assert!(Args::try_parse_from(["cairn", "search", "q", "--limit", "-1"]).is_err());
        assert!(Args::try_parse_from(["cairn", "search", "q", "--limit", "51"]).is_err());
    }

    #[test]
    fn build_search_url_encodes_optional_parameters_and_preserves_backward_compat() {
        let server = server_url("https://cairn.example.com").unwrap();

        let basic = build_search_url(&server, Some("部署"), None, None, None, None).unwrap();
        assert_eq!(
            basic.as_str(),
            "https://cairn.example.com/v1/search?q=%E9%83%A8%E7%BD%B2"
        );

        let tag_only = build_search_url(&server, None, None, Some("P0"), None, None).unwrap();
        assert_eq!(
            tag_only.as_str(),
            "https://cairn.example.com/v1/search?tag=P0"
        );

        let extended = build_search_url(
            &server,
            Some("  站点 & 权限=1  "),
            Some(SearchKind::Requirement),
            Some("P0/核心"),
            Some(15),
            Some("  v1|1.2|3|4|5  "),
        )
        .unwrap();
        let pairs: BTreeMap<String, String> = extended.query_pairs().into_owned().collect();
        assert_eq!(pairs.get("q").map(String::as_str), Some("站点 & 权限=1"));
        assert_eq!(pairs.get("type").map(String::as_str), Some("requirement"));
        assert_eq!(pairs.get("tag").map(String::as_str), Some("P0/核心"));
        assert_eq!(pairs.get("limit").map(String::as_str), Some("15"));
        assert_eq!(
            pairs.get("cursor").map(String::as_str),
            Some("v1|1.2|3|4|5")
        );
        assert!(extended.query().unwrap().contains("v1%7C1.2%7C3%7C4%7C5"));
        assert!(extended.query().unwrap().contains("%26"));

        assert!(build_search_url(&server, None, None, None, None, None).is_err());
        assert!(build_search_url(&server, Some("   "), None, Some(" "), None, None).is_err());
        assert!(build_search_url(&server, Some("q"), None, None, None, Some("")).is_err());
        assert!(build_search_url(&server, Some("q"), None, None, None, Some("   ")).is_err());
    }

    #[test]
    fn request_command_accepts_json_options() {
        let args = Args::try_parse_from([
            "knowledge",
            "request",
            "PATCH",
            "/v1/workspaces/123/files/nodes/456",
            "--body-file",
            "-",
            "--if-match",
            "\"revision\"",
        ])
        .unwrap();
        assert!(matches!(
            args.command,
            Command::Request(RequestArgs {
                method: ApiMethod::Patch,
                ..
            })
        ));
    }

    #[tokio::test]
    async fn request_sends_bearer_json_and_precondition() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let mut reader = BufReader::new(stream.try_clone().unwrap());
            let mut first = String::new();
            reader.read_line(&mut first).unwrap();
            assert_eq!(first, "PUT /v1/sites/123/metadata HTTP/1.1\r\n");
            let mut headers = String::new();
            let mut content_length = 0;
            loop {
                let mut line = String::new();
                reader.read_line(&mut line).unwrap();
                if line == "\r\n" {
                    break;
                }
                if line.to_ascii_lowercase().starts_with("content-length:") {
                    content_length = line.split(':').nth(1).unwrap().trim().parse().unwrap();
                }
                headers.push_str(&line.to_ascii_lowercase());
            }
            assert!(headers.contains("authorization: bearer test-token\r\n"));
            assert!(headers.contains("content-type: application/json\r\n"));
            assert!(headers.contains("if-match: \"m1\"\r\n"));
            let mut body = vec![0; content_length];
            reader.read_exact(&mut body).unwrap();
            assert_eq!(body, br#"{"title":"Updated"}"#);
            stream.write_all(b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nETag: \"m2\"\r\nContent-Length: 11\r\nConnection: close\r\n\r\n{\"ok\":true}").unwrap();
        });
        let client = Client::new();
        let response = send_api_request(
            &client,
            &server,
            "test-token",
            ApiMethod::Put,
            "/v1/sites/123/metadata",
            Some(br#"{"title":"Updated"}"#.to_vec()),
            Some("\"m1\""),
            None,
        )
        .await
        .unwrap();
        assert_eq!(response.headers()[header::ETAG], "\"m2\"");
        assert_eq!(response.json::<Value>().await.unwrap()["ok"], true);
        server_thread.join().unwrap();
    }

    #[tokio::test]
    async fn invalid_json_is_rejected_before_request() {
        let server = server_url("http://127.0.0.1:1").unwrap();
        let error = send_api_request(
            &Client::new(),
            &server,
            "token",
            ApiMethod::Post,
            "/v1/workspaces",
            Some(b"not json".to_vec()),
            None,
            None,
        )
        .await;
        assert!(error.is_err());
    }

    #[test]
    fn discussions_delete_comment_cli_parses_moderation_flag() {
        let args = Args::try_parse_from([
            "knowledge",
            "discussions",
            "delete-comment",
            "ws-1",
            "node-1",
            "thread-1",
            "comment-1",
            "--if-match",
            "\"c3\"",
            "--confirm-moderation",
        ])
        .unwrap();
        assert!(matches!(
            args.command,
            Command::Discussions {
                action: DiscussionsAction::DeleteComment {
                    confirm_moderation: true,
                    ..
                }
            }
        ));
    }

    #[tokio::test]
    async fn discussions_delete_comment_sends_moderation_confirmation_header() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            for expect_header in [true, false] {
                let (mut stream, _) = listener.accept().unwrap();
                let mut reader = BufReader::new(stream.try_clone().unwrap());
                let mut first = String::new();
                reader.read_line(&mut first).unwrap();
                assert_eq!(
                    first,
                    "DELETE /v1/workspaces/ws-1/files/nodes/node-1/discussions/t-1/comments/c-1 HTTP/1.1\r\n"
                );
                let mut headers = String::new();
                loop {
                    let mut line = String::new();
                    reader.read_line(&mut line).unwrap();
                    if line == "\r\n" {
                        break;
                    }
                    headers.push_str(&line.to_ascii_lowercase());
                }
                assert!(headers.contains("authorization: bearer test-token\r\n"));
                assert!(headers.contains("if-match: \"c5\"\r\n"));
                assert_eq!(
                    headers.contains("x-moderation-confirmed: true\r\n"),
                    expect_header
                );
                stream
                    .write_all(b"HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                    .unwrap();
            }
        });
        let client = Client::new();
        for confirm in [true, false] {
            let response = delete_discussion_comment(
                &client,
                &server,
                "test-token",
                CommentTarget {
                    workspace: "ws-1",
                    node: "node-1",
                    thread: "t-1",
                    comment: "c-1",
                },
                "\"c5\"",
                confirm,
            )
            .await
            .unwrap();
            assert_eq!(response.status(), reqwest::StatusCode::NO_CONTENT);
        }
        server_thread.join().unwrap();
    }

    #[tokio::test]
    async fn logout_clears_local_credential_on_401_and_network_error() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = listener.local_addr().unwrap();
        let server = server_url(&format!("http://{addr}")).unwrap();
        let server_thread = std::thread::spawn(move || {
            let (mut config, _) = listener.accept().unwrap();
            let (first, headers, _) = read_http_request(&mut config);
            assert!(!headers.contains("authorization:"));
            assert!(answer_instance_config(&mut config, &first));
            let (mut revoke, _) = listener.accept().unwrap();
            let (first, _, _) = read_http_request(&mut revoke);
            assert!(first.starts_with("DELETE /v1/auth/devices/current "));
            reply_json(&mut revoke, "401 Unauthorized", "{}");
        });

        let client = Client::new();
        let store = MemoryTokenStore::with_token(StoredToken {
            access_token: "expired-at".into(),
            refresh_token: "rt".into(),
            expires_at: now().unwrap().saturating_add(3600),
            instance_id: TEST_INSTANCE_ID.into(),
        });
        let original = store.get().unwrap().unwrap();
        logout_with_store(&client, &server, &store).await.unwrap();
        assert!(store.get().unwrap().is_none());
        server_thread.join().unwrap();

        store.set(&original).unwrap();
        logout_with_store(&client, &server, &store).await.unwrap();
        assert!(store.get().unwrap().is_none());
    }

    #[tokio::test]
    async fn put_and_get_stream_payload_across_http() {
        let payload = vec![b'A'; 128 * 1024];
        let tmp = std::env::temp_dir().join(format!("kb-cli-stream-{}.md", now().unwrap()));
        tokio::fs::write(&tmp, &payload).await.unwrap();

        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let expected_len = payload.len();
        let expected_body = payload.clone();
        let server_thread = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let mut reader = BufReader::new(stream.try_clone().unwrap());
            let mut first = String::new();
            reader.read_line(&mut first).unwrap();
            assert_eq!(first, "PUT /v1/workspaces/ws/files/stream.md HTTP/1.1\r\n");
            let mut content_length = 0usize;
            loop {
                let mut line = String::new();
                reader.read_line(&mut line).unwrap();
                if line == "\r\n" {
                    break;
                }
                if line.to_ascii_lowercase().starts_with("content-length:") {
                    content_length = line.split(':').nth(1).unwrap().trim().parse().unwrap();
                }
            }
            assert_eq!(content_length, expected_len);
            let mut received = vec![0; content_length];
            reader.read_exact(&mut received).unwrap();
            assert_eq!(received, expected_body);
            stream
                .write_all(b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 11\r\nConnection: close\r\n\r\n{\"ok\":true}")
                .unwrap();
        });

        let file = tokio::fs::File::open(&tmp).await.unwrap();
        let length = file.metadata().await.unwrap().len();
        let response = checked(
            Client::new()
                .put(file_url(&server, "ws", "stream.md").unwrap())
                .header(header::CONTENT_LENGTH, length)
                .body(reqwest::Body::wrap_stream(ReaderStream::new(file)))
                .send()
                .await
                .unwrap(),
        )
        .await
        .unwrap();
        assert_eq!(response.json::<Value>().await.unwrap()["ok"], true);
        server_thread.join().unwrap();
        let _ = tokio::fs::remove_file(&tmp).await;
    }

    #[derive(Default)]
    struct MemoryTokenStore {
        value: std::sync::Mutex<Option<String>>,
        server_source: ServerSource,
        lock_dir: Option<PathBuf>,
    }

    impl MemoryTokenStore {
        fn with_token(token: StoredToken) -> Self {
            Self {
                value: std::sync::Mutex::new(Some(serde_json::to_string(&token).unwrap())),
                ..Self::default()
            }
        }

        fn with_token_and_lock_dir(token: StoredToken, lock_dir: PathBuf) -> Self {
            Self {
                value: std::sync::Mutex::new(Some(serde_json::to_string(&token).unwrap())),
                server_source: ServerSource::Explicit,
                lock_dir: Some(lock_dir),
            }
        }

        fn read_parsed(&self) -> Option<StoredToken> {
            self.value
                .lock()
                .unwrap()
                .as_deref()
                .map(|raw| serde_json::from_str(raw).unwrap())
        }
    }

    impl TokenStore for MemoryTokenStore {
        fn get(&self) -> Result<Option<String>> {
            Ok(self.value.lock().unwrap().clone())
        }

        fn set(&self, value: &str) -> Result<()> {
            *self.value.lock().unwrap() = Some(value.to_string());
            Ok(())
        }

        fn delete(&self) -> Result<()> {
            *self.value.lock().unwrap() = None;
            Ok(())
        }

        fn server_source(&self) -> ServerSource {
            self.server_source
        }

        fn refresh_lock_dir(&self) -> Option<PathBuf> {
            self.lock_dir.clone()
        }
    }

    #[tokio::test]
    async fn cached_access_and_refresh_require_an_instance_binding() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let client = Client::new();
        let store = MemoryTokenStore::default();
        for value in [
            None,
            Some(Value::Null),
            Some(Value::from("")),
            Some(Value::from("invalid")),
        ] {
            for expires_at in [0, now().unwrap() + 3600] {
                let mut stored = serde_json::json!({
                    "access_token": "fixture-access",
                    "refresh_token": "fixture-refresh",
                    "expires_at": expires_at,
                });
                if let Some(value) = &value {
                    stored["instance_id"] = value.clone();
                }
                let raw = stored.to_string();
                store.set(&raw).unwrap();
                let access = ensure_access_token_with_store(&client, &server, &store).await;
                let refresh = refresh_after_unauthorized_with_store(
                    &client,
                    &server,
                    &store,
                    "fixture-access",
                )
                .await;
                assert!(access.unwrap_err().to_string().contains("cairn auth pair"));
                assert!(refresh.unwrap_err().to_string().contains("cairn auth pair"));
                assert!(store.get().unwrap().is_some_and(|saved| saved == raw));
            }
        }
        assert_eq!(
            listener.accept().unwrap_err().kind(),
            io::ErrorKind::WouldBlock
        );
    }

    #[tokio::test]
    async fn cached_access_and_refresh_stop_when_server_instance_changes() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let mock = std::thread::spawn(move || {
            for _ in 0..3 {
                let (mut stream, _) = listener.accept().unwrap();
                let (first, headers, _) = read_http_request(&mut stream);
                assert!(first.starts_with("GET /v1/auth/config "));
                assert!(!headers.contains("authorization:"));
                reply_json(
                    &mut stream,
                    "200 OK",
                    &serde_json::json!({"instanceId": OTHER_INSTANCE_ID}).to_string(),
                );
            }
        });
        let client = Client::new();
        for expires_at in [0, now().unwrap() + 3600] {
            let store = MemoryTokenStore::with_token(StoredToken {
                access_token: "fixture-access".into(),
                refresh_token: "fixture-refresh".into(),
                expires_at,
                instance_id: TEST_INSTANCE_ID.into(),
            });
            let original = store.get().unwrap();
            let access = ensure_access_token_with_store(&client, &server, &store).await;
            assert!(access.unwrap_err().to_string().contains("已变更"));
            if expires_at != 0 {
                let refresh = refresh_after_unauthorized_with_store(
                    &client,
                    &server,
                    &store,
                    "fixture-access",
                )
                .await;
                assert!(refresh.unwrap_err().to_string().contains("已变更"));
            }
            assert!(store.get().unwrap() == original);
        }
        mock.join().unwrap();
    }

    #[tokio::test]
    async fn api_request_401_auto_refreshes_stores_rotated_tokens_and_retries_once() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            for _ in 0..3 {
                let (mut stream, first, headers, body_buf) = accept_data_request(&listener);
                let reply = if first.starts_with("POST /connect/token ") {
                    let form = String::from_utf8_lossy(&body_buf);
                    assert!(form.contains("grant_type=refresh_token"));
                    assert!(form.contains("refresh_token=old-90d"));
                    r#"{"access_token":"fresh-6h","refresh_token":"rotated-90d","expires_in":21600}"#
                } else if first.starts_with("GET /v1/workspaces ")
                    && headers.contains("authorization: Bearer fresh-6h\r\n")
                {
                    r#"[{"id":"ws-1"}]"#
                } else if first.starts_with("GET /v1/workspaces ") {
                    let err = r#"{"error":"invalid_token"}"#;
                    let resp = format!(
                        "HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{err}",
                        err.len()
                    );
                    stream.write_all(resp.as_bytes()).unwrap();
                    continue;
                } else {
                    panic!("unexpected request: {first}");
                };
                let resp = format!(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{reply}",
                    reply.len()
                );
                stream.write_all(resp.as_bytes()).unwrap();
            }
        });

        let client = Client::new();
        let store = MemoryTokenStore::with_token(StoredToken {
            access_token: "revoked-6h".into(),
            refresh_token: "old-90d".into(),
            expires_at: now().unwrap().saturating_add(3600),
            instance_id: TEST_INSTANCE_ID.into(),
        });
        let url = endpoint(&server, &["v1", "workspaces"]).unwrap();
        let response = execute_authorized_with_store(&client, &server, &store, |token| {
            let client = client.clone();
            let url = url.clone();
            async move { Ok(client.get(url).bearer_auth(token)) }
        })
        .await
        .unwrap();

        let body: Value = response.json().await.unwrap();
        assert_eq!(body[0]["id"], "ws-1");
        let saved = store.read_parsed().unwrap();
        assert_eq!(saved.access_token, "fresh-6h");
        assert_eq!(saved.refresh_token, "rotated-90d");
        assert_eq!(saved.instance_id, TEST_INSTANCE_ID);
        server_thread.join().unwrap();
    }

    #[tokio::test]
    async fn revoked_refresh_token_400_clears_local_credential_and_prompts_relogin() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            for _ in 0..2 {
                let (mut stream, first, _, _) = accept_data_request(&listener);
                if first.starts_with("POST /connect/token ") {
                    let body = r#"{"error":"invalid_grant"}"#;
                    let resp = format!(
                        "HTTP/1.1 400 Bad Request\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                        body.len()
                    );
                    stream.write_all(resp.as_bytes()).unwrap();
                } else {
                    let body = r#"{"error":"invalid_token"}"#;
                    let resp = format!(
                        "HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                        body.len()
                    );
                    stream.write_all(resp.as_bytes()).unwrap();
                }
            }
        });

        let client = Client::new();
        let store = MemoryTokenStore::with_token(StoredToken {
            access_token: "revoked-6h".into(),
            refresh_token: "revoked-90d".into(),
            expires_at: now().unwrap().saturating_add(3600),
            instance_id: TEST_INSTANCE_ID.into(),
        });
        let url = endpoint(&server, &["v1", "workspaces"]).unwrap();
        let err = execute_authorized_with_store(&client, &server, &store, |token| {
            let client = client.clone();
            let url = url.clone();
            async move { Ok(client.get(url).bearer_auth(token)) }
        })
        .await
        .unwrap_err();

        assert!(
            err.to_string().contains("auth pair"),
            "unexpected error: {err}"
        );
        assert!(store.read_parsed().is_none(), "已吊销凭据应清理本地缓存");
        server_thread.join().unwrap();
    }

    #[tokio::test]
    async fn transient_503_on_refresh_preserves_local_credential() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            for _ in 0..2 {
                let (mut stream, first, _, _) = accept_data_request(&listener);
                if first.starts_with("POST /connect/token ") {
                    let body = r#"{"error":"temporarily_unavailable"}"#;
                    let resp = format!(
                        "HTTP/1.1 503 Service Unavailable\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                        body.len()
                    );
                    stream.write_all(resp.as_bytes()).unwrap();
                } else {
                    let body = r#"{"error":"invalid_token"}"#;
                    let resp = format!(
                        "HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                        body.len()
                    );
                    stream.write_all(resp.as_bytes()).unwrap();
                }
            }
        });

        let client = Client::new();
        let store = MemoryTokenStore::with_token(StoredToken {
            access_token: "expired-6h".into(),
            refresh_token: "still-valid-90d".into(),
            expires_at: now().unwrap().saturating_add(3600),
            instance_id: TEST_INSTANCE_ID.into(),
        });
        let url = endpoint(&server, &["v1", "workspaces"]).unwrap();
        let err = execute_authorized_with_store(&client, &server, &store, |token| {
            let client = client.clone();
            let url = url.clone();
            async move { Ok(client.get(url).bearer_auth(token)) }
        })
        .await
        .unwrap_err();

        assert!(err.to_string().contains("503"), "unexpected error: {err}");
        let kept = store.read_parsed().expect("503 不得清除本地 90 天刷新密钥");
        assert_eq!(kept.refresh_token, "still-valid-90d");
        server_thread.join().unwrap();
    }

    #[test]
    fn revisions_diff_and_restore_cli_parsing() {
        let rev_args = Args::try_parse_from([
            "knowledge",
            "revisions",
            "ws-1",
            "node-1",
            "--limit",
            "10",
            "--before",
            "5",
        ])
        .unwrap();
        assert!(matches!(
            rev_args.command,
            Command::Revisions {
                limit: 10,
                before: Some(5),
                ..
            }
        ));

        let diff_args = Args::try_parse_from([
            "knowledge",
            "diff",
            "ws-1",
            "node-1",
            "--base",
            "v4",
            "--target",
            "5",
            "--mode",
            "summary",
            "--context-lines",
            "5",
            "--json",
        ])
        .unwrap();
        assert!(matches!(
            diff_args.command,
            Command::Diff {
                mode: DiffMode::Summary,
                context_lines: 5,
                json: true,
                target: Some(_),
                ..
            }
        ));

        let restore_args = Args::try_parse_from([
            "knowledge",
            "restore",
            "ws-1",
            "node-1",
            "v4",
            "--if-match",
            "\"r5\"",
            "--note",
            "回滚至稳定稿",
        ])
        .unwrap();
        assert!(matches!(
            restore_args.command,
            Command::Restore { note: Some(_), .. }
        ));
    }

    #[test]
    fn revision_selector_parses_uuid_version_and_current() {
        let uuid = "11111111-2222-3333-4444-555555555555";
        assert_eq!(
            parse_revision_selector(uuid).unwrap(),
            RevisionSelector::Id(uuid.into())
        );
        assert_eq!(
            parse_revision_selector("v4").unwrap(),
            RevisionSelector::Number(4)
        );
        assert_eq!(
            parse_revision_selector("V12").unwrap(),
            RevisionSelector::Number(12)
        );
        assert_eq!(
            parse_revision_selector("7").unwrap(),
            RevisionSelector::Number(7)
        );
        assert_eq!(
            parse_revision_selector("current").unwrap(),
            RevisionSelector::Current
        );
        assert!(parse_revision_selector("v0").is_err());
        assert!(parse_revision_selector("../escape").is_err());
    }

    #[tokio::test]
    async fn resolve_revision_id_pages_revisions_and_retries_401() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            for step in 0..4 {
                let (mut stream, first, headers, _) = accept_data_request(&listener);
                match step {
                    0 => {
                        assert!(first.contains("/revisions?limit=100 "));
                        let resp = "HTTP/1.1 401 Unauthorized\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}";
                        stream.write_all(resp.as_bytes()).unwrap();
                    }
                    1 => {
                        assert!(first.starts_with("POST /connect/token "));
                        let body = r#"{"access_token":"fresh-cli","refresh_token":"ref-2","expires_in":21600}"#;
                        let resp = format!(
                            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                            body.len()
                        );
                        stream.write_all(resp.as_bytes()).unwrap();
                    }
                    2 => {
                        assert!(headers.contains("Bearer fresh-cli"));
                        let body = serde_json::json!({
                            "currentRevisionId": "rev-6-uuid",
                            "hasMore": true,
                            "nextBeforeRevisionNumber": 5,
                            "items": [
                                { "id": "rev-6-uuid", "revisionNumber": 6 },
                                { "id": "rev-5-uuid", "revisionNumber": 5 }
                            ]
                        })
                        .to_string();
                        let resp = format!(
                            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                            body.len()
                        );
                        stream.write_all(resp.as_bytes()).unwrap();
                    }
                    _ => {
                        assert!(first.contains("beforeRevisionNumber=5"));
                        let body = serde_json::json!({
                            "currentRevisionId": "rev-6-uuid",
                            "hasMore": false,
                            "items": [
                                { "id": "rev-4-uuid", "revisionNumber": 4 },
                                { "id": "rev-3-uuid", "revisionNumber": 3 }
                            ]
                        })
                        .to_string();
                        let resp = format!(
                            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                            body.len()
                        );
                        stream.write_all(resp.as_bytes()).unwrap();
                    }
                }
            }
        });

        let client = Client::new();
        let store = MemoryTokenStore::with_token(StoredToken {
            access_token: "stale-cli".into(),
            refresh_token: "ref-1".into(),
            expires_at: now().unwrap().saturating_add(3600),
            instance_id: TEST_INSTANCE_ID.into(),
        });
        let resolved =
            resolve_revision_id_with_store(&client, &server, &store, "ws-1", "node-1", "v4")
                .await
                .unwrap();
        assert_eq!(resolved, "rev-4-uuid");
        assert_eq!(store.read_parsed().unwrap().access_token, "fresh-cli");
        server_thread.join().unwrap();
    }

    #[tokio::test]
    async fn diff_command_formats_unified_diff_and_truncation_notice() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            for step in 0..2 {
                let (mut stream, first, _, _) = accept_data_request(&listener);
                let body = if step == 0 {
                    assert!(first.contains("/revisions?limit=100"));
                    serde_json::json!({
                        "currentRevisionId": "22222222-2222-2222-2222-222222222222",
                        "hasMore": false,
                        "items": [
                            { "id": "22222222-2222-2222-2222-222222222222", "revisionNumber": 5 },
                            { "id": "11111111-1111-1111-1111-111111111111", "revisionNumber": 4 }
                        ]
                    })
                    .to_string()
                } else {
                    assert!(first.contains("/compare?"));
                    assert!(first.contains("baseRevisionId=11111111-1111-1111-1111-111111111111"));
                    assert!(
                        first.contains("targetRevisionId=22222222-2222-2222-2222-222222222222")
                    );
                    assert!(first.contains("mode=full"));
                    assert!(first.contains("contextLines=3"));
                    serde_json::json!({
                        "compareMode": "text_diff",
                        "base": {
                            "id": "11111111-1111-1111-1111-111111111111",
                            "revisionNumber": 4,
                            "authorDisplayName": "Alice",
                            "createdAt": "2026-11-14T08:00:00Z"
                        },
                        "target": {
                            "id": "22222222-2222-2222-2222-222222222222",
                            "revisionNumber": 5,
                            "authorDisplayName": "Bob",
                            "createdAt": "2026-11-14T09:00:00Z"
                        },
                        "summary": {
                            "addedLines": 1,
                            "removedLines": 1,
                            "hunkCount": 1,
                            "deltaBytes": 12,
                            "patchTruncated": true
                        },
                        "unifiedDiff": "@@ -1,1 +1,1 @@\n-old\n+new\n"
                    })
                    .to_string()
                };
                let resp = format!(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                    body.len()
                );
                stream.write_all(resp.as_bytes()).unwrap();
            }
        });

        let client = Client::new();
        let store = MemoryTokenStore::with_token(StoredToken {
            access_token: "tok-ok".into(),
            refresh_token: "ref-ok".into(),
            expires_at: now().unwrap().saturating_add(3600),
            instance_id: TEST_INSTANCE_ID.into(),
        });
        let value = execute_diff_with_store(
            &client,
            &server,
            &store,
            "ws-1",
            "node-1",
            "4",
            Some("22222222-2222-2222-2222-222222222222"),
            DiffMode::Full,
            3,
        )
        .await
        .unwrap();
        let formatted = format_diff_human(&value);
        assert!(formatted.contains("-old"));
        assert!(formatted.contains("+new"));
        assert!(formatted.contains("patchTruncated=true"));
        server_thread.join().unwrap();
    }

    #[test]
    fn visitor_link_mutations_match_route_structure() {
        let server = Url::parse("http://127.0.0.1:18760").unwrap();
        let id = "34e29c6b-c7ed-42ce-84bf-e9b0cf6baa98";
        let routes = [
            (ApiMethod::Post, format!("/v1/workspaces/{id}/shares")),
            (
                ApiMethod::Post,
                format!("/v1/workspaces/{id}/files/{id}/shares"),
            ),
            (
                ApiMethod::Post,
                format!("/v1/workspaces/{id}/files/nodes/{id}/shares"),
            ),
            (
                ApiMethod::Put,
                format!("/v1/workspaces/{id}/files/nodes/{id}/shares/{id}/state"),
            ),
            (ApiMethod::Put, format!("/v1/shares/{id}/state")),
            (
                ApiMethod::Post,
                format!("/v1/sites/{id}/PUBLIC%2dLINKS/?flag=1"),
            ),
            (
                ApiMethod::Put,
                format!("/v1/sites/{id}/public-links/{id}/state"),
            ),
            (ApiMethod::Put, format!("/v1/sites/{id}/sharing")),
        ];
        for (method, path) in routes {
            let url = api_url(&server, &path).unwrap();
            assert!(visitor_link_mutation(method, &url), "{path}");
            assert!(!visitor_link_mutation(ApiMethod::Get, &url), "{path}");
        }

        let document = api_url(
            &server,
            &format!("/v1/workspaces/{id}/files/nodes/notes/shares/report.md"),
        )
        .unwrap();
        assert!(!visitor_link_mutation(ApiMethod::Put, &document));

        let double_slash = Url::parse(&format!(
            "http://127.0.0.1:18760/v1/workspaces/{id}//shares"
        ))
        .unwrap();
        assert!(visitor_link_mutation(ApiMethod::Post, &double_slash));
    }

    #[test]
    fn generic_requests_cannot_reach_vault_routes() {
        let server = Url::parse("http://127.0.0.1:18760").unwrap();
        for path in [
            "/v1/vault/cli/status",
            "/v1/Vault/items",
            "/v1/%76ault/cli/import",
            "//v1//vault",
        ] {
            let url = Url::parse(&format!("http://127.0.0.1:18760{path}")).unwrap();
            assert!(vault_path(&url), "{path}");
        }
        assert!(!vault_path(&api_url(&server, "/v1/vaults").unwrap()));
        assert!(!vault_path(&api_url(&server, "/v1/workspaces").unwrap()));
    }

    #[tokio::test]
    async fn discussions_list_resolves_revision_and_builds_query_url() {
        let args =
            Args::try_parse_from(["knowledge", "discussions", "list", "ws-1", "node-1"]).unwrap();
        assert!(matches!(
            args.command,
            Command::Discussions {
                action: DiscussionsAction::List { revision: None, .. }
            }
        ));
        let explicit = Args::try_parse_from([
            "knowledge",
            "discussions",
            "list",
            "ws-1",
            "node-1",
            "--revision",
            "rev-override",
        ])
        .unwrap();
        assert!(matches!(
            explicit.command,
            Command::Discussions {
                action: DiscussionsAction::List {
                    revision: Some(ref rev),
                    ..
                }
            } if rev == "rev-override"
        ));

        const CURRENT_REV: &str = "01234567-89ab-cdef-0123-456789abcdef";
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            let (mut stream, first, _, _) = accept_data_request(&listener);
            assert_eq!(
                first,
                "GET /v1/workspaces/ws-1/files/nodes/node-1 HTTP/1.1\r\n"
            );
            let body = serde_json::json!({ "currentRevisionId": CURRENT_REV }).to_string();
            write!(
                stream,
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            )
            .unwrap();
        });
        let client = Client::builder()
            .timeout(Duration::from_secs(5))
            .build()
            .unwrap();
        let store = MemoryTokenStore::with_token(StoredToken {
            access_token: "tok-ok".into(),
            refresh_token: "ref-ok".into(),
            expires_at: now().unwrap().saturating_add(3600),
            instance_id: TEST_INSTANCE_ID.into(),
        });
        let explicit_rev = resolve_discussions_revision_with_store(
            &client,
            &server,
            &store,
            "ws-1",
            "node-1",
            Some(" rev-manual "),
        )
        .await
        .unwrap();
        assert_eq!(explicit_rev, "rev-manual");

        let resolved = resolve_discussions_revision_with_store(
            &client, &server, &store, "ws-1", "node-1", None,
        )
        .await
        .unwrap();
        assert_eq!(resolved, CURRENT_REV);
        let list_url = discussions_list_url(&server, "ws-1", "node-1", &resolved).unwrap();
        assert_eq!(
            list_url.path(),
            "/v1/workspaces/ws-1/files/nodes/node-1/discussions"
        );
        assert_eq!(
            list_url.query(),
            Some(&format!("revision={CURRENT_REV}")[..])
        );
        server_thread.join().unwrap();
    }

    #[tokio::test]
    async fn revisions_etag_round_trips_to_restore_until_it_becomes_stale() {
        const CURRENT_ID: &str = "01234567-89ab-cdef-0123-456789abcdef";
        const CURRENT_ETAG: &str = "\"0123456789abcdef0123456789abcdef\"";
        const RESTORED_ETAG: &str = "\"33333333333333333333333333333333\"";
        const TARGET_ID: &str = "11111111-1111-1111-1111-111111111111";
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            let (mut stream, first, _, _) = accept_data_request(&listener);
            assert_eq!(
                first,
                "GET /v1/workspaces/ws-1/files/nodes/node-1/revisions?limit=30 HTTP/1.1\r\n"
            );
            let body = serde_json::json!({ "currentRevisionId": CURRENT_ID }).to_string();
            write!(stream,
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nETag: {CURRENT_ETAG}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            ).unwrap();
            drop(stream);

            let mut current_etag = CURRENT_ETAG;
            for _ in 0..2 {
                let (mut stream, first, headers, req_body) = accept_data_request(&listener);
                assert_eq!(
                    first,
                    format!(
                        "POST /v1/workspaces/ws-1/files/nodes/node-1/revisions/{TARGET_ID}/restore HTTP/1.1\r\n"
                    )
                );
                let if_match = headers
                    .lines()
                    .find_map(|line| line.strip_prefix("if-match: "));
                assert_eq!(if_match, Some(CURRENT_ETAG));
                let request: Value = serde_json::from_slice(&req_body).unwrap();
                assert_eq!(request["note"], "回滚");

                let (status, body) = if if_match == Some(current_etag) {
                    current_etag = RESTORED_ETAG;
                    ("200 OK", r#"{"restored":true,"revisionNumber":6}"#)
                } else {
                    (
                        "412 Precondition Failed",
                        r#"{"error":"revision_conflict"}"#,
                    )
                };
                write!(stream,
                    "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nETag: {current_etag}\r\nConnection: close\r\n\r\n{body}",
                    body.len()
                ).unwrap();
            }
        });

        let client = Client::builder()
            .timeout(Duration::from_secs(5))
            .build()
            .unwrap();
        let store = MemoryTokenStore::with_token(StoredToken {
            access_token: "tok-ok".into(),
            refresh_token: "ref-ok".into(),
            expires_at: now().unwrap().saturating_add(3600),
            instance_id: TEST_INSTANCE_ID.into(),
        });
        let page = fetch_revisions_page(&client, &server, &store, "ws-1", "node-1", 30, None)
            .await
            .unwrap();
        assert_eq!(page.body["currentRevisionId"], CURRENT_ID);
        let mut stderr = Vec::new();
        page.write_etag(&mut stderr).unwrap();
        let printed_etag = std::str::from_utf8(&stderr)
            .unwrap()
            .strip_prefix("Current-Revision-ETag: ")
            .unwrap()
            .strip_suffix('\n')
            .unwrap();
        assert_eq!(printed_etag, CURRENT_ETAG);

        let args = Args::try_parse_from([
            "cairn",
            "restore",
            "ws-1",
            "node-1",
            TARGET_ID,
            "--if-match",
            printed_etag,
            "--note",
            "回滚",
        ])
        .unwrap();
        let Command::Restore {
            workspace,
            node,
            revision,
            if_match,
            note,
        } = args.command
        else {
            unreachable!();
        };
        let restore = || {
            execute_restore_with_store(
                &client,
                &server,
                &store,
                &workspace,
                &node,
                &revision,
                &if_match,
                note.as_deref(),
            )
        };

        let ok = restore().await.unwrap();
        assert_eq!(ok["restored"], true);
        assert_eq!(ok["revisionNumber"], 6);

        let err = restore().await.unwrap_err();
        let msg = err.to_string();
        assert!(
            msg.contains("412") && msg.contains("ETag"),
            "unexpected conflict message: {msg}"
        );

        server_thread.join().unwrap();
    }

    #[test]
    fn semver_parsing_and_update_status_rules() {
        assert_eq!(
            parse_semver("0.2.0"),
            Some(SemVer {
                major: 0,
                minor: 2,
                patch: 0,
                prerelease: Vec::new(),
            })
        );
        assert!(parse_semver("0.2.9").unwrap() < parse_semver("0.10.0").unwrap());
        assert!(parse_semver("0.9.9").unwrap() < parse_semver("1.0.0").unwrap());
        assert!(parse_semver("0.1.0-alpha").unwrap() < parse_semver("0.1.0-alpha.1").unwrap());
        assert!(parse_semver("0.1.0-alpha.1").unwrap() < parse_semver("0.1.0-beta").unwrap());
        assert!(parse_semver("0.1.0-beta").unwrap() < parse_semver("0.1.0-rc.1").unwrap());
        assert!(parse_semver("0.1.0-rc.1").unwrap() < parse_semver("0.1.0-rc.2").unwrap());
        assert!(parse_semver("0.1.0-rc.2").unwrap() < parse_semver("0.1.0-rc.10").unwrap());
        assert!(parse_semver("0.1.0-rc.10").unwrap() < parse_semver("0.1.0").unwrap());
        assert!(parse_semver("0.1.0-1").unwrap() < parse_semver("0.1.0-rc.1").unwrap());
        for invalid in [
            "",
            "0.2",
            "0.2.0.1",
            "v0.2.0",
            "01.2.0",
            "0.2.0-",
            "0.2.0-rc..1",
            "0.2.0-01",
            "0.2.0+build.1",
        ] {
            assert_eq!(parse_semver(invalid), None, "accepted invalid {invalid}");
        }

        assert_eq!(
            evaluate_update_status(
                "0.1.0-rc.1",
                None,
                Some("0.1.0-rc.2"),
                Some("0.1.0-rc.1"),
                None
            ),
            UpdateStatus::UpdateAvailable
        );
        assert_eq!(
            evaluate_update_status("0.1.0-rc.1", None, Some("0.1.0"), Some("0.1.0"), None),
            UpdateStatus::UpdateRequired
        );
        assert_eq!(
            evaluate_update_status("0.1.0", None, Some("0.2.0"), Some("0.2.0"), None),
            UpdateStatus::UpdateRequired
        );
        assert_eq!(
            evaluate_update_status("0.1.0", None, Some("0.2.0"), Some("0.1.0"), None),
            UpdateStatus::UpdateAvailable
        );
        assert_eq!(
            evaluate_update_status("0.2.0", None, Some("0.2.0"), Some("0.1.0"), None),
            UpdateStatus::UpToDate
        );
        assert_eq!(
            evaluate_update_status("0.3.0", None, Some("0.2.0"), None, None),
            UpdateStatus::UpToDate
        );
        assert_eq!(
            evaluate_update_status("0.2.0", None, None, None, None),
            UpdateStatus::Unavailable
        );
    }

    #[test]
    fn commit_diff_triggers_update_available_when_same_version_and_both_hex40() {
        let local_sha = "0123456789abcdef0123456789abcdef01234567";
        let remote_sha = "fedcba9876543210fedcba9876543210fedcba98";
        assert_eq!(
            evaluate_update_status(
                "0.2.0",
                Some(local_sha),
                Some("0.2.0"),
                None,
                Some(remote_sha)
            ),
            UpdateStatus::UpdateAvailable
        );
        assert_eq!(
            evaluate_update_status(
                "0.2.0",
                Some(&local_sha.to_ascii_uppercase()),
                Some("0.2.0"),
                None,
                Some(local_sha)
            ),
            UpdateStatus::UpToDate
        );
        assert_eq!(
            evaluate_update_status(
                "0.2.0",
                Some("shortsha"),
                Some("0.2.0"),
                None,
                Some(remote_sha)
            ),
            UpdateStatus::UpToDate
        );
        assert_eq!(
            evaluate_update_status("0.2.0", None, Some("0.2.0"), None, Some(remote_sha)),
            UpdateStatus::UpToDate
        );

        let root = std::env::temp_dir().join(format!("cairn-manifest-test-{}", now().unwrap_or(0)));
        let assets = root.join("assets");
        std::fs::create_dir_all(&assets).unwrap();
        let manifest_path = root.join("manifest.json");
        std::fs::write(
            &manifest_path,
            format!(
                r#"{{"version":"0.2.0","commit":"{}"}}"#,
                local_sha.to_ascii_uppercase()
            ),
        )
        .unwrap();
        let fake_exe = assets.join("cairn.exe");
        assert_eq!(
            read_local_manifest_commit_from_exe(&fake_exe).as_deref(),
            Some(local_sha)
        );
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn safe_download_url_rejects_external_and_traversal_paths() {
        let server = server_url("https://cairn.example.com").unwrap();
        assert_eq!(
            safe_download_url(&server, "/downloads/skill-windows-x64")
                .unwrap()
                .as_str(),
            "https://cairn.example.com/downloads/skill-windows-x64"
        );
        for bad in [
            "https://evil.example/downloads/skill-windows-x64",
            "//evil.example/downloads/skill-windows-x64",
            "/downloads/../v1/auth/me",
            "/downloads/skill-windows-x64/../../secret",
            "/downloads/..skill",
            "/downloads/.hidden",
            "/downloads/",
            "/v1/public/downloads",
            "/downloads/skill-windows-x64?redirect=https://evil.example",
            "/downloads/skill-windows-x64#frag",
            "/downloads/skill\\..\\evil",
        ] {
            assert!(
                safe_download_url(&server, bad).is_err(),
                "accepted unsafe downloadPath: {bad}"
            );
        }
    }

    #[test]
    fn update_cli_flags_and_passive_opt_out_rules() {
        let parsed = Args::try_parse_from(["cairn", "update", "check", "--json"]).unwrap();
        assert!(matches!(
            parsed.command,
            Command::Update {
                action: UpdateAction::Check { json: true }
            }
        ));
        assert!(!should_run_passive_update_check(&parsed.command));

        let logout = Args::try_parse_from(["cairn", "auth", "logout"]).unwrap();
        assert!(!should_run_passive_update_check(&logout.command));

        let request_meta = Args::try_parse_from([
            "cairn",
            "request",
            "GET",
            "/v1/workspaces",
            "--response-meta",
        ])
        .unwrap();
        assert!(!should_run_passive_update_check(&request_meta.command));

        let request_plain =
            Args::try_parse_from(["cairn", "request", "GET", "/v1/workspaces"]).unwrap();
        assert!(should_run_passive_update_check(&request_plain.command));

        let workspaces = Args::try_parse_from(["cairn", "workspaces"]).unwrap();
        assert!(should_run_passive_update_check(&workspaces.command));

        assert!(is_update_check_disabled_value(Some("1")));
        assert!(is_update_check_disabled_value(Some(" 1 ")));
        assert!(is_update_check_disabled_value(Some("true")));
        assert!(!is_update_check_disabled_value(Some("0")));
        assert!(!is_update_check_disabled_value(Some("")));
        assert!(!is_update_check_disabled_value(None));
    }

    #[tokio::test]
    async fn update_check_json_fetches_public_downloads_and_rejects_bad_download_path() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            for step in 0..2 {
                let (mut stream, _) = listener.accept().unwrap();
                let mut reader = BufReader::new(stream.try_clone().unwrap());
                let mut first = String::new();
                reader.read_line(&mut first).unwrap();
                assert_eq!(first, "GET /downloads HTTP/1.1\r\n");
                let mut headers = String::new();
                loop {
                    let mut line = String::new();
                    reader.read_line(&mut line).unwrap();
                    if line == "\r\n" {
                        break;
                    }
                    headers.push_str(&line.to_ascii_lowercase());
                }
                assert!(!headers.contains("authorization:"));
                let body = if step == 0 {
                    serde_json::json!([
                        {
                            "id": "skill-windows-x64",
                            "label": "cairn · Windows x64",
                            "fileName": "cairn-skill-windows-x64.zip",
                            "available": true,
                            "sizeBytes": 12345,
                            "version": "0.3.0",
                            "minSupportedVersion": "0.1.0",
                            "commit": "fedcba9876543210fedcba9876543210fedcba98",
                            "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                            "notes": "新增版本升级检查",
                            "publishedAt": "2026-11-19T08:00:00Z",
                            "downloadPath": "/downloads/skill-windows-x64"
                        }
                    ])
                    .to_string()
                } else {
                    serde_json::json!([
                        {
                            "id": "skill-windows-x64",
                            "available": true,
                            "version": "0.3.0",
                            "downloadPath": "https://evil.example/skill.zip"
                        }
                    ])
                    .to_string()
                };
                let resp = format!(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                    body.len()
                );
                stream.write_all(resp.as_bytes()).unwrap();
            }
        });

        let cache_dir =
            std::env::temp_dir().join(format!("cairn-update-test-{}", now().unwrap_or(0)));
        let cache_file = cache_dir.join("update-check.json");

        let report = run_update_check(
            &server,
            Some("windows-x64"),
            "0.2.0",
            None,
            Some(&cache_file),
            1_763_536_000,
        )
        .await
        .unwrap();
        assert_eq!(report.status, UpdateStatus::UpdateAvailable);
        assert_eq!(report.latest_version.as_deref(), Some("0.3.0"));
        assert_eq!(
            report.download_url.as_deref(),
            Some(format!("{server}downloads/skill-windows-x64").as_str())
        );

        let mut stdout_buf = Vec::new();
        write_update_check_output(&mut stdout_buf, &report, true).unwrap();
        let parsed: Value = serde_json::from_slice(&stdout_buf).unwrap();
        assert_eq!(parsed["status"], "update_available");
        assert_eq!(parsed["currentVersion"], "0.2.0");
        assert_eq!(parsed["latestVersion"], "0.3.0");
        assert_eq!(parsed["downloadPath"], "/downloads/skill-windows-x64");

        let human = format_update_check_human(&report);
        assert!(human.contains("v0.2.0"));
        assert!(human.contains("v0.3.0"));
        assert!(human.contains("新增版本升级检查"));
        assert!(human.contains("/downloads/skill-windows-x64"));

        let cached_raw = std::fs::read_to_string(&cache_file).unwrap();
        assert!(!cached_raw.contains("token"));
        assert!(cached_raw.contains("\"latestVersion\": \"0.3.0\""));

        let err = run_update_check(
            &server,
            Some("windows-x64"),
            "0.2.0",
            None,
            Some(&cache_file),
            1_763_536_001,
        )
        .await
        .unwrap_err();
        assert!(err.to_string().contains("/downloads/"));

        let _ = std::fs::remove_dir_all(&cache_dir);
        server_thread.join().unwrap();
    }

    #[tokio::test]
    async fn passive_update_check_uses_cache_without_network_and_keeps_stdout_pure() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let request_count = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let counter = Arc::clone(&request_count);
        let server_thread = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            counter.fetch_add(1, Ordering::SeqCst);
            let mut reader = BufReader::new(stream.try_clone().unwrap());
            let mut first = String::new();
            reader.read_line(&mut first).unwrap();
            loop {
                let mut line = String::new();
                reader.read_line(&mut line).unwrap();
                if line == "\r\n" {
                    break;
                }
            }
            let body = serde_json::json!([
                {
                    "id": "skill-linux-x64",
                    "available": true,
                    "version": "0.3.0",
                    "minSupportedVersion": "0.1.0",
                    "notes": "升级测试",
                    "downloadPath": "/downloads/skill-linux-x64"
                }
            ])
            .to_string();
            let resp = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            );
            stream.write_all(resp.as_bytes()).unwrap();
        });

        let cache_dir =
            std::env::temp_dir().join(format!("cairn-passive-test-{}", now().unwrap_or(0)));
        let cache_file = cache_dir.join("update-check.json");

        // 1st call: cache miss -> fetches once and writes cache.
        let notice1 = passive_update_check(
            &server,
            Some("linux-x64"),
            "0.2.0",
            None,
            Some(&cache_file),
            1_763_536_000,
            Duration::from_millis(1500),
        )
        .await
        .unwrap();
        assert!(notice1.contains("v0.2.0 -> v0.3.0"));
        assert!(notice1.contains("cairn update check"));
        assert_eq!(request_count.load(Ordering::SeqCst), 1);

        // 2nd call within 24h: cache hit -> 0 network calls!
        let notice2 = passive_update_check(
            &server,
            Some("linux-x64"),
            "0.2.0",
            None,
            Some(&cache_file),
            1_763_536_000 + 3600,
            Duration::from_millis(1500),
        )
        .await
        .unwrap();
        assert_eq!(notice2, notice1);
        assert_eq!(request_count.load(Ordering::SeqCst), 1);

        // Verify stdout JSON purity: command writes JSON to stdout, reminder goes exclusively to stderr.
        let mut stdout_buf = Vec::new();
        let mut stderr_buf = Vec::new();
        writeln!(&mut stdout_buf, r#"{{"items":[1,2,3]}}"#).unwrap();
        emit_passive_update_notice(&mut stderr_buf, &notice2);
        let parsed_stdout: Value = serde_json::from_slice(&stdout_buf).unwrap();
        assert_eq!(parsed_stdout["items"][1], 2);
        let stderr_text = String::from_utf8(stderr_buf).unwrap();
        assert!(stderr_text.contains("v0.2.0 -> v0.3.0"));

        // Verify disabled flag suppresses stderr output completely.
        let mut suppressed_stderr = Vec::new();
        if !is_update_check_disabled_value(Some("1")) {
            emit_passive_update_notice(&mut suppressed_stderr, &notice2);
        }
        assert!(suppressed_stderr.is_empty());

        let _ = std::fs::remove_dir_all(&cache_dir);
        server_thread.join().unwrap();
    }

    #[test]
    fn non_ascii_or_malformed_commit_never_panics_when_formatting_update_report() {
        let server = server_url("https://cairn.example.com").unwrap();
        let items = vec![PublicDownloadItem {
            id: "skill-windows-x64".to_string(),
            available: true,
            version: Some("0.3.0".to_string()),
            min_supported_version: None,
            commit: Some("中文提交哈希值示例".to_string()),
            sha256: None,
            notes: None,
            published_at: None,
            download_path: Some("/downloads/skill-windows-x64".to_string()),
        }];
        let evaluated =
            evaluate_catalog_for_update(&server, Some("windows-x64"), "0.2.0", None, &items)
                .unwrap();
        assert_eq!(evaluated.latest_commit, None);
        assert_eq!(evaluated.status, UpdateStatus::UpdateAvailable);

        let report_with_multibyte = UpdateCheckReport {
            current_commit: Some("甲乙丙丁戊己庚辛".to_string()),
            latest_commit: Some("中文提交哈希值示例".to_string()),
            ..evaluated
        };
        let formatted = format_update_check_human(&report_with_multibyte);
        assert!(formatted.contains("v0.2.0 (甲乙丙丁戊己庚)"));
        assert!(formatted.contains("v0.3.0 (中文提交哈希值)"));
    }

    #[test]
    fn server_resolution_precedence_and_config_persistence() {
        let root = std::env::temp_dir().join(format!(
            "cairn-server-res-test-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&root).unwrap();
        let config_path = root.join("config.json");
        let cache_path = root.join("update-check.json");

        // 1. Nothing saved -> local fallback.
        let resolved = resolve_server_from_sources(None, Some(&config_path), false).unwrap();
        assert_eq!(resolved.source, ServerSource::LocalFallback);
        assert_eq!(resolved.url.as_str(), "http://127.0.0.1:18760/");

        // 2. The passive update-check cache is never a server source and cannot hijack the default.
        std::fs::write(
            &cache_path,
            serde_json::to_string_pretty(&serde_json::json!({
                "servers": {
                    "http://127.0.0.1:18760/": { "checkedAt": 9999 },
                    "https://localhost:18443/": { "checkedAt": 9998 },
                    "https://cairn.example.com/": { "checkedAt": 500 }
                }
            }))
            .unwrap(),
        )
        .unwrap();
        let resolved = resolve_server_from_sources(Some("   "), Some(&config_path), false).unwrap();
        assert_eq!(resolved.source, ServerSource::LocalFallback);

        // 3. Successful pairing can select HTTPS or loopback as the default.
        save_default_server(&config_path, &server_url("http://127.0.0.1:18760").unwrap()).unwrap();
        save_default_server(
            &config_path,
            &server_url("https://cairn.example.com").unwrap(),
        )
        .unwrap();
        let saved = load_cli_config(&config_path);
        assert_eq!(
            saved.default_server.as_deref(),
            Some("https://cairn.example.com/")
        );

        // 4. A one-off --server takes precedence but never rewrites the persisted default;
        //    only an explicit `auth pair` may persist it.
        let persisted_before = std::fs::read(&config_path).unwrap();
        let resolved_explicit = resolve_server_from_sources(
            Some("https://override.example.com"),
            Some(&config_path),
            false,
        )
        .unwrap();
        assert_eq!(resolved_explicit.source, ServerSource::Explicit);
        assert_eq!(
            resolved_explicit.url.as_str(),
            "https://override.example.com/"
        );
        assert_eq!(std::fs::read(&config_path).unwrap(), persisted_before);

        let resolved_saved = resolve_server_from_sources(None, Some(&config_path), false).unwrap();
        assert_eq!(resolved_saved.source, ServerSource::SavedConfig);
        assert_eq!(resolved_saved.url.as_str(), "https://cairn.example.com/");

        // 5. An unparsable saved default falls back locally without consulting the update cache.
        std::fs::write(&config_path, r#"{"defaultServer":"not a url"}"#).unwrap();
        let resolved = resolve_server_from_sources(None, Some(&config_path), false).unwrap();
        assert_eq!(resolved.source, ServerSource::LocalFallback);

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn pairing_persists_per_origin_consent_only_after_keyring_success() {
        let dir = tempfile::tempdir().unwrap();
        let config = dir.path().join("config.json");
        let private = "http://100.64.5.6:18760";
        let (server, _) = transport::origin(private).unwrap();
        let reply = || TokenReply {
            access_token: "test-access".into(),
            refresh_token: "test-refresh".into(),
            expires_in: 360,
        };
        let resolve = |origin, consent| resolve_server_from_sources(origin, Some(&config), consent);

        assert!(resolve(Some(private), false).is_err());
        assert_eq!(resolve(Some(private), true).unwrap().url, server);
        assert!(
            finish_pairing(
                reply(),
                TEST_INSTANCE_ID.into(),
                |_| Err(failure("keyring unavailable").into()),
                Some(&config),
                &server
            )
            .is_err()
        );
        assert!(!config.exists());
        assert!(!has_private_http_consent(&config, &server));

        finish_pairing(
            reply(),
            TEST_INSTANCE_ID.into(),
            |_| Ok(()),
            Some(&config),
            &server,
        )
        .unwrap();
        assert_eq!(resolve(None, false).unwrap().url, server);
        assert!(resolve(Some("http://100.64.5.6:18761"), false).is_err());
        assert!(resolve(Some("http://example.test"), true).is_err());
        let (public, _) = transport::origin("https://cairn.example.test").unwrap();
        assert!(
            finish_pairing(
                reply(),
                TEST_INSTANCE_ID.into(),
                |_| Err(failure("keyring unavailable").into()),
                Some(&config),
                &public
            )
            .is_err()
        );
        assert_eq!(resolve(None, false).unwrap().url, server);
        finish_pairing(
            reply(),
            TEST_INSTANCE_ID.into(),
            |_| Ok(()),
            Some(&config),
            &public,
        )
        .unwrap();
        assert_eq!(resolve(None, false).unwrap().url, public);
        assert_eq!(resolve(Some(private), false).unwrap().url, server);
        let persisted = fs::read_to_string(config).unwrap();
        assert!(!persisted.contains("test-access"));
        assert!(!persisted.contains("test-refresh"));
    }

    #[test]
    fn missing_auth_error_reports_target_server_and_local_fallback_hint() {
        let local = server_url(DEFAULT_FALLBACK_SERVER).unwrap();
        let fallback_msg = missing_auth_error(&local, ServerSource::LocalFallback).to_string();
        assert!(fallback_msg.contains("尚未授权"));
        assert!(fallback_msg.contains("http://127.0.0.1:18760/"));
        assert!(fallback_msg.contains("CAIRN_URL"));
        assert!(fallback_msg.contains("https://cairn.example.com/"));

        let prod = server_url("https://cairn.example.com").unwrap();
        for source in [ServerSource::Explicit, ServerSource::SavedConfig] {
            let msg = missing_auth_error(&prod, source).to_string();
            assert!(msg.contains("尚未授权"));
            assert!(msg.contains("https://cairn.example.com/"));
            assert!(!msg.contains("127.0.0.1:18760"));
        }
    }

    fn read_http_request(stream: &mut std::net::TcpStream) -> (String, String, Vec<u8>) {
        stream
            .set_read_timeout(Some(Duration::from_secs(5)))
            .unwrap();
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
            if let Some((k, v)) = line.split_once(':')
                && k.eq_ignore_ascii_case("content-length")
            {
                content_length = v.trim().parse().unwrap_or(0);
            }
            headers.push_str(&line);
        }
        let mut body = vec![0u8; content_length];
        if content_length > 0 {
            reader.read_exact(&mut body).unwrap();
        }
        (first, headers, body)
    }

    fn accept_data_request(
        listener: &TcpListener,
    ) -> (std::net::TcpStream, String, String, Vec<u8>) {
        loop {
            let (mut stream, _) = listener.accept().unwrap();
            let (first, headers, body) = read_http_request(&mut stream);
            if !answer_instance_config(&mut stream, &first) {
                return (stream, first, headers, body);
            }
            assert!(!headers.contains("authorization:"));
        }
    }

    fn unique_temp_root(label: &str) -> PathBuf {
        let root = std::env::temp_dir().join(format!(
            "cairn-cli-{label}-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&root).unwrap();
        root
    }

    fn serve_single_http_response(payload: &'static [u8], content_length: usize) -> Url {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            stream.set_nonblocking(false).unwrap();
            let _ = read_http_request(&mut stream);
            let header = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {content_length}\r\nConnection: close\r\n\r\n"
            );
            stream.write_all(header.as_bytes()).unwrap();
            stream.write_all(payload).unwrap();
            stream.flush().unwrap();
            let _ = stream.shutdown(std::net::Shutdown::Write);
        });
        server
    }

    fn directory_entries(root: &Path) -> Vec<String> {
        let mut names: Vec<String> = std::fs::read_dir(root)
            .unwrap()
            .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
            .collect();
        names.sort();
        names
    }

    #[tokio::test]
    async fn interrupted_download_preserves_existing_file_and_cleans_temporary() {
        let root = unique_temp_root("atomic-download-interrupted");
        let target = root.join("document.bin");
        std::fs::write(&target, b"original").unwrap();

        // Promise 10 bytes but deliver only 3 and close: the transfer must fail mid-stream.
        let server = serve_single_http_response(b"abc", 10);
        let client = Client::new();
        let mut response = client
            .get(server.join("v1/files/content").unwrap())
            .send()
            .await
            .unwrap();
        let outcome = download::stream_response_to_output(
            &mut response,
            download::OutputTarget::File(target.clone()),
        )
        .await;

        assert!(outcome.is_err());
        assert_eq!(std::fs::read(&target).unwrap(), b"original");
        assert_eq!(directory_entries(&root), vec!["document.bin".to_string()]);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[tokio::test]
    async fn successful_download_replaces_existing_file_atomically() {
        let root = unique_temp_root("atomic-download-success");
        let target = root.join("document.bin");
        std::fs::write(&target, b"original").unwrap();

        let server = serve_single_http_response(b"replacement", 11);
        let client = Client::new();
        let mut response = client
            .get(server.join("v1/files/content").unwrap())
            .send()
            .await
            .unwrap();
        download::stream_response_to_output(
            &mut response,
            download::OutputTarget::File(target.clone()),
        )
        .await
        .unwrap();

        assert_eq!(std::fs::read(&target).unwrap(), b"replacement");
        assert_eq!(directory_entries(&root), vec!["document.bin".to_string()]);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[tokio::test]
    async fn output_download_preserves_destination_on_http_error_and_204() {
        let cases: [(&str, &[u8]); 2] = [
            (
                "HTTP/1.1 500 Internal Server Error\r\nContent-Type: application/json\r\nContent-Length: 16\r\nConnection: close\r\n\r\n",
                br#"{"error":"boom"}"#,
            ),
            (
                "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                b"",
            ),
        ];
        for (head, payload) in cases {
            let root = unique_temp_root("output-preserve");
            let target = root.join("document.bin");
            std::fs::write(&target, b"original").unwrap();

            let listener = TcpListener::bind("127.0.0.1:0").unwrap();
            let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
            std::thread::spawn(move || {
                let (mut stream, _) = listener.accept().unwrap();
                let _ = read_http_request(&mut stream);
                stream.write_all(head.as_bytes()).unwrap();
                stream.write_all(payload).unwrap();
                let _ = stream.shutdown(std::net::Shutdown::Write);
            });
            let mut response = Client::new()
                .get(server.join("v1/files/content").unwrap())
                .send()
                .await
                .unwrap();
            let outcome = download::stream_response_to_output(
                &mut response,
                download::OutputTarget::File(target.clone()),
            )
            .await;

            assert!(outcome.is_err(), "status head {head:?} must fail");
            assert_eq!(std::fs::read(&target).unwrap(), b"original");
            assert_eq!(directory_entries(&root), vec!["document.bin".to_string()]);
            let _ = std::fs::remove_dir_all(&root);
        }
    }

    #[tokio::test]
    async fn output_download_can_stream_to_stdout_and_reports_byte_count() {
        let server = serve_single_http_response(b"streamed", 8);
        let mut response = Client::new()
            .get(server.join("v1/files/content").unwrap())
            .send()
            .await
            .unwrap();
        let written =
            download::stream_response_to_output(&mut response, download::OutputTarget::Stdout)
                .await
                .unwrap();
        assert_eq!(8, written);
    }

    #[test]
    fn get_requires_exactly_one_of_path_or_node() {
        const NODE: &str = "11111111-1111-4111-8111-111111111111";
        let by_node =
            Args::try_parse_from(["knowledge", "get", "ws", "--node", NODE, "--output", "-"])
                .unwrap();
        assert!(matches!(
            by_node.command,
            Command::Get { path: None, node: Some(ref node), output: Some(ref output), .. }
                if node == NODE && output == Path::new("-")
        ));
        let by_path = Args::try_parse_from(["knowledge", "get", "ws", "docs/spec.md"]).unwrap();
        assert!(matches!(
            by_path.command,
            Command::Get { path: Some(ref path), node: None, .. } if path == "docs/spec.md"
        ));
        assert!(Args::try_parse_from(["knowledge", "get", "ws"]).is_err());
        assert!(
            Args::try_parse_from(["knowledge", "get", "ws", "docs/spec.md", "--node", NODE])
                .is_err()
        );
    }

    #[test]
    fn request_output_and_response_meta_parse_together() {
        let args = Args::try_parse_from([
            "knowledge",
            "request",
            "GET",
            "/v1/workspaces/ws/files/nodes/11111111-1111-4111-8111-111111111111/content",
            "--output",
            "out.bin",
            "--response-meta",
        ])
        .unwrap();
        assert!(matches!(
            args.command,
            Command::Request(RequestArgs { output: Some(ref output), response_meta: true, .. })
                if output == Path::new("out.bin")
        ));
    }

    #[tokio::test]
    async fn checked_and_print_json_apply_response_body_idle_timeouts() {
        use std::io::Write;

        fn stalled_json_server() -> (std::net::SocketAddr, std::thread::JoinHandle<()>) {
            let listener = TcpListener::bind("127.0.0.1:0").unwrap();
            let address = listener.local_addr().unwrap();
            let server = std::thread::spawn(move || {
                let (mut stream, _) = listener.accept().unwrap();
                let _ = read_http_request(&mut stream);
                stream
                    .write_all(b"HTTP/1.1 500 Internal Server Error\r\nContent-Type: application/json\r\nContent-Length: 100\r\nConnection: close\r\n\r\n{")
                    .unwrap();
                stream.flush().unwrap();
                std::thread::sleep(Duration::from_millis(400));
            });
            (address, server)
        }

        let (address, server) = stalled_json_server();
        let url = reqwest::Url::parse(&format!("http://{address}")).unwrap();
        let response = Client::new().get(url).send().await.unwrap();
        let error = checked_with_idle(response, Duration::from_millis(80))
            .await
            .unwrap_err();
        assert!(error.to_string().contains("response_timeout"), "{error}");
        server.join().unwrap();

        let (address, server) = stalled_json_server();
        let url = reqwest::Url::parse(&format!("http://{address}")).unwrap();
        let response = Client::new().get(url).send().await.unwrap();
        let error = print_json_with_idle(response, Duration::from_millis(80))
            .await
            .unwrap_err();
        assert!(error.to_string().contains("response_timeout"), "{error}");
        server.join().unwrap();
    }

    #[tokio::test]
    async fn truncated_refresh_error_body_still_clears_local_credentials() {
        use std::io::Write;

        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let server_thread = std::thread::spawn(move || {
            let (mut stream, first, _, _) = accept_data_request(&listener);
            assert!(first.starts_with("POST /connect/token "));
            stream
                .write_all(b"HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: 64\r\nConnection: close\r\n\r\n{\"error\":\"invalid_")
                .unwrap();
            stream.flush().unwrap();
            let _ = stream.shutdown(std::net::Shutdown::Write);
        });
        let store = MemoryTokenStore::with_token(StoredToken {
            access_token: "old".into(),
            refresh_token: "revoked-refresh".into(),
            expires_at: 0,
            instance_id: TEST_INSTANCE_ID.into(),
        });
        let client = Client::new();
        let error = ensure_access_token_with_store(&client, &server, &store)
            .await
            .unwrap_err();
        assert!(error.to_string().contains("cairn auth pair"), "{error}");
        assert!(store.get().unwrap().is_none());
        server_thread.join().unwrap();
    }

    #[tokio::test]
    async fn concurrent_proactive_refresh_is_serialized_by_file_lock_and_sends_single_token_request()
     {
        use std::sync::atomic::AtomicUsize;

        let lock_dir = std::env::temp_dir().join(format!(
            "cairn-cli-proactive-lock-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();

        let refresh_calls = Arc::new(AtomicUsize::new(0));
        let done = Arc::new(AtomicBool::new(false));
        let refresh_counter = Arc::clone(&refresh_calls);
        let done_flag = Arc::clone(&done);
        let server_thread = std::thread::spawn(move || {
            let mut handlers = Vec::new();
            while !done_flag.load(Ordering::SeqCst) {
                match listener.accept() {
                    Ok((mut stream, _)) => {
                        let refresh_counter = Arc::clone(&refresh_counter);
                        handlers.push(std::thread::spawn(move || {
                            stream.set_nonblocking(false).unwrap();
                            let (first, _, body) = read_http_request(&mut stream);
                            if answer_instance_config(&mut stream, &first) {
                                return;
                            }
                            assert!(first.starts_with("POST /connect/token "));
                            let form = String::from_utf8_lossy(&body);
                            let seq = refresh_counter.fetch_add(1, Ordering::SeqCst);
                            if seq == 0 && form.contains("refresh_token=old-90d") {
                                std::thread::sleep(Duration::from_millis(150));
                                let reply = r#"{"access_token":"fresh-6h","refresh_token":"rotated-90d","expires_in":21600}"#;
                                let resp = format!(
                                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{reply}",
                                    reply.len()
                                );
                                stream.write_all(resp.as_bytes()).unwrap();
                            } else {
                                let err = r#"{"error":"invalid_grant"}"#;
                                let resp = format!(
                                    "HTTP/1.1 400 Bad Request\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{err}",
                                    err.len()
                                );
                                stream.write_all(resp.as_bytes()).unwrap();
                            }
                        }));
                    }
                    Err(err) if err.kind() == io::ErrorKind::WouldBlock => {
                        std::thread::sleep(Duration::from_millis(10));
                    }
                    Err(err) => panic!("accept error: {err}"),
                }
            }
            for h in handlers {
                h.join().unwrap();
            }
        });

        let store = MemoryTokenStore::with_token_and_lock_dir(
            StoredToken {
                access_token: "expiring-6h".into(),
                refresh_token: "old-90d".into(),
                expires_at: now().unwrap().saturating_sub(10),
                instance_id: TEST_INSTANCE_ID.into(),
            },
            lock_dir.clone(),
        );
        let client = Client::new();
        let (r1, r2, r3) = tokio::join!(
            ensure_access_token_with_store(&client, &server, &store),
            ensure_access_token_with_store(&client, &server, &store),
            ensure_access_token_with_store(&client, &server, &store),
        );
        done.store(true, Ordering::SeqCst);
        server_thread.join().unwrap();

        assert_eq!(r1.unwrap(), "fresh-6h");
        assert_eq!(r2.unwrap(), "fresh-6h");
        assert_eq!(r3.unwrap(), "fresh-6h");
        assert_eq!(refresh_calls.load(Ordering::SeqCst), 1);
        let saved = store.read_parsed().unwrap();
        assert_eq!(saved.access_token, "fresh-6h");
        assert_eq!(saved.refresh_token, "rotated-90d");
        let _ = std::fs::remove_dir_all(&lock_dir);
    }

    #[tokio::test]
    async fn concurrent_401_refresh_is_serialized_by_file_lock_and_sends_single_token_request() {
        use std::sync::atomic::AtomicUsize;

        let lock_dir = std::env::temp_dir().join(format!(
            "cairn-cli-401-lock-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();

        let refresh_calls = Arc::new(AtomicUsize::new(0));
        let ok_calls = Arc::new(AtomicUsize::new(0));
        let done = Arc::new(AtomicBool::new(false));
        let refresh_counter = Arc::clone(&refresh_calls);
        let ok_counter = Arc::clone(&ok_calls);
        let done_flag = Arc::clone(&done);
        let server_thread = std::thread::spawn(move || {
            let mut handlers = Vec::new();
            while !done_flag.load(Ordering::SeqCst) {
                match listener.accept() {
                    Ok((mut stream, _)) => {
                        let refresh_counter = Arc::clone(&refresh_counter);
                        let ok_counter = Arc::clone(&ok_counter);
                        handlers.push(std::thread::spawn(move || {
                            stream.set_nonblocking(false).unwrap();
                            let (first, headers, body) = read_http_request(&mut stream);
                            if answer_instance_config(&mut stream, &first) {
                                return;
                            }
                            if first.starts_with("POST /connect/token ") {
                                let form = String::from_utf8_lossy(&body);
                                let seq = refresh_counter.fetch_add(1, Ordering::SeqCst);
                                if seq == 0 && form.contains("refresh_token=old-90d") {
                                    std::thread::sleep(Duration::from_millis(150));
                                    let reply = r#"{"access_token":"fresh-6h","refresh_token":"rotated-90d","expires_in":21600}"#;
                                    let resp = format!(
                                        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{reply}",
                                        reply.len()
                                    );
                                    stream.write_all(resp.as_bytes()).unwrap();
                                } else {
                                    let err = r#"{"error":"invalid_grant"}"#;
                                    let resp = format!(
                                        "HTTP/1.1 400 Bad Request\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{err}",
                                        err.len()
                                    );
                                    stream.write_all(resp.as_bytes()).unwrap();
                                }
                            } else if first.starts_with("GET /v1/workspaces ")
                                && headers.contains("authorization: Bearer fresh-6h\r\n")
                            {
                                ok_counter.fetch_add(1, Ordering::SeqCst);
                                let body = r#"[{"id":"ws-1"}]"#;
                                let resp = format!(
                                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                                    body.len()
                                );
                                stream.write_all(resp.as_bytes()).unwrap();
                            } else if first.starts_with("GET /v1/workspaces ") {
                                let err = r#"{"error":"invalid_token"}"#;
                                let resp = format!(
                                    "HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{err}",
                                    err.len()
                                );
                                stream.write_all(resp.as_bytes()).unwrap();
                            } else {
                                panic!("unexpected request: {first}");
                            }
                        }));
                    }
                    Err(err) if err.kind() == io::ErrorKind::WouldBlock => {
                        std::thread::sleep(Duration::from_millis(10));
                    }
                    Err(err) => panic!("accept error: {err}"),
                }
            }
            for h in handlers {
                h.join().unwrap();
            }
        });

        let store = MemoryTokenStore::with_token_and_lock_dir(
            StoredToken {
                access_token: "revoked-early-6h".into(),
                refresh_token: "old-90d".into(),
                expires_at: now().unwrap().saturating_add(3600),
                instance_id: TEST_INSTANCE_ID.into(),
            },
            lock_dir.clone(),
        );
        let client = Client::new();
        let url = endpoint(&server, &["v1", "workspaces"]).unwrap();
        let call = || {
            let client = client.clone();
            let url = url.clone();
            let store = &store;
            let server = &server;
            async move {
                execute_authorized_with_store(&client, server, store, |token| {
                    let client = client.clone();
                    let url = url.clone();
                    async move { Ok(client.get(url).bearer_auth(token)) }
                })
                .await
            }
        };
        let (r1, r2, r3) = tokio::join!(call(), call(), call());
        done.store(true, Ordering::SeqCst);
        server_thread.join().unwrap();

        for resp in [r1, r2, r3] {
            let body: Value = resp.unwrap().json().await.unwrap();
            assert_eq!(body[0]["id"], "ws-1");
        }
        assert_eq!(refresh_calls.load(Ordering::SeqCst), 1);
        assert_eq!(ok_calls.load(Ordering::SeqCst), 3);
        let saved = store.read_parsed().unwrap();
        assert_eq!(saved.access_token, "fresh-6h");
        assert_eq!(saved.refresh_token, "rotated-90d");
        let _ = std::fs::remove_dir_all(&lock_dir);
    }

    #[test]
    fn wsl_windows_store_roundtrip_and_no_entry() {
        let server = server_url("https://wsl2-cred-roundtrip-test.invalid/").unwrap();
        let store = WslWindowsTokenStore::with_parts(
            server,
            Box::new(wsl_credential::MockCredentialBridge::new()),
            Arc::new(wsl_credential::MockLockProvider::succeeding()),
            PathBuf::from(r"C:\Users\test\AppData\Local\cairn\locks"),
        );

        // Missing entry maps to `Ok(None)` (keyring::Error::NoEntry parity).
        assert!(store.get().unwrap().is_none());
        store.set("{\"accessToken\":\"a\"}").unwrap();
        assert_eq!(
            store.get().unwrap().as_deref(),
            Some("{\"accessToken\":\"a\"}")
        );
        store.delete().unwrap();
        assert!(store.get().unwrap().is_none());
        // Deleting an absent entry is idempotent (Ok).
        store.delete().unwrap();
    }

    #[test]
    fn wsl_windows_store_propagates_bridge_error() {
        let server = server_url("https://wsl2-cred-error-test.invalid/").unwrap();
        let store = WslWindowsTokenStore::with_parts(
            server,
            Box::new(wsl_credential::MockCredentialBridge::failing("bridge boom")),
            Arc::new(wsl_credential::MockLockProvider::succeeding()),
            PathBuf::from(r"C:\Users\test\AppData\Local\cairn\locks"),
        );
        let error = store.get().unwrap_err();
        assert!(
            error.to_string().contains("bridge boom"),
            "unexpected error: {error}"
        );
    }

    #[test]
    fn wsl_windows_store_targets_shared_windows_entry() {
        let server = server_url("https://cairn.example.com/").unwrap();
        let bridge = wsl_credential::MockCredentialBridge::new();
        let target = wsl_credential::windows_target_name(server.as_str());
        bridge
            .set(&target, server.as_str(), "shared-secret")
            .unwrap();
        let store = WslWindowsTokenStore::with_parts(
            server,
            Box::new(bridge),
            Arc::new(wsl_credential::MockLockProvider::succeeding()),
            PathBuf::from(r"C:\Users\test\AppData\Local\cairn\locks"),
        );
        assert_eq!(store.get().unwrap().as_deref(), Some("shared-secret"));
    }

    #[tokio::test]
    async fn wsl_windows_lock_timeout_preserves_local_credential() {
        let server = server_url("https://wsl2-lock-timeout-test.invalid/").unwrap();
        let expired = StoredToken {
            access_token: "expired".into(),
            refresh_token: "still-valid".into(),
            expires_at: now().unwrap().saturating_sub(10),
            instance_id: TEST_INSTANCE_ID.into(),
        };
        let bridge = wsl_credential::MockCredentialBridge::new();
        bridge
            .set(
                &wsl_credential::windows_target_name(server.as_str()),
                server.as_str(),
                &serde_json::to_string(&expired).unwrap(),
            )
            .unwrap();
        let store = WslWindowsTokenStore::with_parts(
            server.clone(),
            Box::new(bridge),
            Arc::new(wsl_credential::MockLockProvider::timing_out()),
            PathBuf::from(r"C:\Users\test\AppData\Local\cairn\locks"),
        );

        let client = Client::new();
        let error = execute_authorized_with_store(&client, &server, &store, |token| {
            let client = client.clone();
            async move { Ok(client.get("http://127.0.0.1:1/never").bearer_auth(token)) }
        })
        .await
        .unwrap_err();
        assert!(
            error.to_string().contains("保留本地凭据"),
            "unexpected error: {error}"
        );
        let saved: StoredToken = serde_json::from_str(&store.get().unwrap().unwrap()).unwrap();
        assert_eq!(saved.refresh_token, "still-valid");
    }

    #[tokio::test]
    async fn wsl_windows_lock_is_acquired_and_released_on_drop() {
        let server = server_url("https://wsl2-lock-guard-test.invalid/").unwrap();
        let provider = Arc::new(wsl_credential::MockLockProvider::succeeding());
        let store = WslWindowsTokenStore::with_parts(
            server.clone(),
            Box::new(wsl_credential::MockCredentialBridge::new()),
            provider.clone(),
            PathBuf::from(r"C:\Users\test\AppData\Local\cairn\locks"),
        );
        {
            let guard = acquire_refresh_lock(&store, &server, Duration::from_millis(50))
                .await
                .unwrap();
            assert!(guard.is_some());
            assert_eq!(provider.acquired.load(Ordering::SeqCst), 1);
            assert!(!provider.released.load(Ordering::SeqCst));
        }
        assert!(provider.released.load(Ordering::SeqCst));
    }

    #[test]
    fn wsl_shared_credential_lock_ignores_config_override() {
        const CHILD: &str = "CAIRN_TEST_WSL_LOCK_CHILD";
        if std::env::var_os(CHILD).is_none() {
            let custom_config = tempfile::tempdir().unwrap();
            let output = std::process::Command::new(std::env::current_exe().unwrap())
                .args([
                    "--exact",
                    "tests::wsl_shared_credential_lock_ignores_config_override",
                ])
                .env(CHILD, "1")
                .env("CAIRN_CONFIG_DIR", custom_config.path())
                .output()
                .unwrap();
            assert!(
                output.status.success(),
                "{}",
                String::from_utf8_lossy(&output.stdout)
            );
            assert!(String::from_utf8_lossy(&output.stdout).contains("1 passed"));
            return;
        }

        let custom_config = PathBuf::from(std::env::var_os("CAIRN_CONFIG_DIR").unwrap());
        assert_eq!(
            default_config_path().unwrap(),
            Some(custom_config.join("config.json"))
        );
        assert_eq!(
            wsl_lock_configuration(r"C:\Users\test\AppData\Local").unwrap(),
            PathBuf::from(r"C:\Users\test\AppData\Local\cairn\locks")
        );
    }

    #[tokio::test]
    async fn native_lock_failure_blocks_refresh_and_logout() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let lock_dir = tempfile::tempdir().unwrap();
        let blocked = lock_dir.path().join("not-a-directory");
        fs::write(&blocked, []).unwrap();
        let store = MemoryTokenStore::with_token_and_lock_dir(
            StoredToken {
                access_token: "expired-access".into(),
                refresh_token: "fixture-refresh".into(),
                expires_at: 0,
                instance_id: TEST_INSTANCE_ID.into(),
            },
            blocked,
        );
        let client = Client::new();
        let refresh = ensure_access_token_with_store(&client, &server, &store).await;
        assert!(
            refresh
                .unwrap_err()
                .to_string()
                .contains("无法创建刷新锁目录")
        );
        let logout = logout_with_store(&client, &server, &store).await;
        assert!(
            logout
                .unwrap_err()
                .to_string()
                .contains("无法创建刷新锁目录")
        );
        assert!(store.read_parsed().is_some());
        assert_eq!(
            listener.accept().unwrap_err().kind(),
            io::ErrorKind::WouldBlock
        );
    }

    const TREE_ROOT_UUID: &str = "11111111-1111-4111-8111-111111111111";
    const TREE_PARENT_UUID: &str = "22222222-2222-4222-8222-222222222222";

    fn tree_fixture_node(id: &str, name: &str, kind: i32, has_children: bool) -> FileTreeNode {
        FileTreeNode {
            id: id.into(),
            name: name.into(),
            kind,
            description: String::new(),
            tags: Vec::new(),
            tree_version: 1,
            current_revision_id: None,
            has_children,
        }
    }

    fn tree_output_node(
        id: &str,
        name: &str,
        path: &str,
        kind: i32,
        children: Vec<TreeOutputNode>,
    ) -> TreeOutputNode {
        TreeOutputNode {
            id: id.into(),
            name: name.into(),
            path: path.into(),
            kind,
            kind_name: tree_kind_name(kind),
            description: "desc".into(),
            tags: vec!["tag".into()],
            tree_version: 2,
            current_revision_id: Some("rev-1".into()),
            has_children: !children.is_empty(),
            children,
        }
    }

    fn tree_mock_responses() -> BTreeMap<String, Value> {
        let prefix = "/v1/workspaces/ws-1/files/tree";
        BTreeMap::from([
            (
                prefix.to_string(),
                json!({
                    "parentId": TREE_ROOT_UUID,
                    "nodes": [
                        {"id": "n-docs", "name": "docs", "kind": 0, "description": "Docs folder",
                         "tags": ["public"], "treeVersion": 3, "currentRevisionId": null, "hasChildren": true},
                        {"id": "n-readme", "name": "readme.md", "kind": 1, "description": "Readme",
                         "tags": [], "treeVersion": 7, "currentRevisionId": "rev-readme", "hasChildren": true},
                        {"id": "n-banner", "name": "banner.png", "kind": 3, "description": "",
                         "tags": [], "treeVersion": 1, "currentRevisionId": "rev-banner", "hasChildren": false}
                    ]
                }),
            ),
            (
                format!("{prefix}?parentId=n-docs"),
                json!({
                    "parentId": "n-docs",
                    "nodes": [
                        {"id": "n-guide", "name": "guide.md", "kind": 1, "hasChildren": false},
                        {"id": "n-page", "name": "page.html", "kind": 2, "hasChildren": true}
                    ]
                }),
            ),
            (
                format!("{prefix}?parentId=n-page"),
                json!({
                    "parentId": "n-page",
                    "nodes": [
                        {"id": "n-page-intro", "name": "intro.md", "kind": 1, "hasChildren": false}
                    ]
                }),
            ),
            (
                format!("{prefix}?parentId=n-readme"),
                json!({
                    "parentId": "n-readme",
                    "nodes": [
                        {"id": "n-readme-intro", "name": "intro.md", "kind": 1, "hasChildren": false},
                        {"id": "n-readme-deep", "name": "deep.md", "kind": 1, "hasChildren": true}
                    ]
                }),
            ),
            (
                format!("{prefix}?parentId=n-readme-deep"),
                json!({
                    "parentId": "n-readme-deep",
                    "nodes": [
                        {"id": "n-readme-leaf", "name": "leaf.md", "kind": 1, "hasChildren": false}
                    ]
                }),
            ),
        ])
    }

    fn spawn_tree_mock(
        responses: BTreeMap<String, Value>,
        expected_requests: usize,
    ) -> (Url, std::thread::JoinHandle<Vec<String>>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let handle = std::thread::spawn(move || {
            let mut seen = Vec::new();
            for _ in 0..expected_requests {
                let (mut stream, first, headers, _) = accept_data_request(&listener);
                assert!(first.starts_with("GET "), "unexpected request: {first}");
                assert!(
                    headers
                        .to_ascii_lowercase()
                        .contains("authorization: bearer test-token\r\n"),
                    "missing bearer token: {headers}"
                );
                let path = first.split_whitespace().nth(1).unwrap().to_string();
                let body = responses
                    .get(&path)
                    .unwrap_or_else(|| panic!("unexpected tree request: {path}"));
                reply_json(&mut stream, "200 OK", &body.to_string());
                seen.push(path);
            }
            seen
        });
        (server, handle)
    }

    fn test_memory_store() -> MemoryTokenStore {
        MemoryTokenStore::with_token(StoredToken {
            access_token: "test-token".into(),
            refresh_token: "test-refresh".into(),
            expires_at: now().unwrap().saturating_add(3600),
            instance_id: TEST_INSTANCE_ID.into(),
        })
    }

    fn tree_options(
        parent: Option<&str>,
        recursive: bool,
        max_depth: Option<usize>,
        kinds: &[TreeKind],
        format: TreeFormat,
    ) -> TreeOptions {
        TreeOptions {
            parent: parent.map(str::to_string),
            recursive,
            max_depth,
            kinds: kinds.to_vec(),
            format,
        }
    }

    #[test]
    fn tree_command_parses_options_and_validates_bounds() {
        let default_args = Args::try_parse_from(["cairn", "tree", "ws-1"]).unwrap();
        match default_args.command {
            Command::Tree {
                workspace,
                parent,
                recursive,
                max_depth,
                kind,
                format,
            } => {
                assert_eq!(workspace, "ws-1");
                assert_eq!(parent, None);
                assert!(!recursive);
                assert_eq!(max_depth, None);
                assert!(kind.is_empty());
                assert_eq!(format, TreeFormat::Json);
                assert!(is_tree_fast_path(&tree_options(
                    parent.as_deref(),
                    recursive,
                    max_depth,
                    &kind,
                    format
                )));
            }
            _ => panic!("expected Command::Tree"),
        }

        let args = Args::try_parse_from([
            "cairn",
            "tree",
            "ws-1",
            "--parent",
            TREE_PARENT_UUID,
            "-r",
            "--max-depth",
            "3",
            "--kind",
            "MaRkDoWn",
            "--kind",
            "HTML",
            "--format",
            "TREE",
        ])
        .unwrap();
        match args.command {
            Command::Tree {
                parent,
                recursive,
                max_depth,
                kind,
                format,
                ..
            } => {
                assert_eq!(parent.as_deref(), Some(TREE_PARENT_UUID));
                assert!(recursive);
                assert_eq!(max_depth, Some(3));
                assert_eq!(kind, vec![TreeKind::Markdown, TreeKind::Html]);
                assert_eq!(format, TreeFormat::Tree);
                assert!(!is_tree_fast_path(&tree_options(
                    parent.as_deref(),
                    recursive,
                    max_depth,
                    &kind,
                    format
                )));
            }
            _ => panic!("expected Command::Tree"),
        }

        for invalid in [
            vec!["cairn", "tree", "ws", "--max-depth", "0"],
            vec!["cairn", "tree", "ws", "--max-depth", "65"],
            vec!["cairn", "tree", "ws", "--max-depth", "-1"],
            vec!["cairn", "tree", "ws", "--format", "yaml"],
            vec!["cairn", "tree", "ws", "--kind", "video"],
        ] {
            assert!(
                Args::try_parse_from(invalid.clone()).is_err(),
                "accepted invalid args: {invalid:?}"
            );
        }

        assert!(validate_tree_parent(None).is_ok());
        assert!(validate_tree_parent(Some(TREE_PARENT_UUID)).is_ok());
        assert_eq!(
            validate_tree_parent(Some("not-a-uuid"))
                .unwrap_err()
                .to_string(),
            "--parent 必须使用 UUID"
        );
    }

    #[test]
    fn tree_format_renders_unicode_connectors_and_document_children() {
        let nodes = vec![
            tree_output_node(
                "d",
                "docs",
                "docs",
                0,
                vec![tree_output_node(
                    "g",
                    "guide.md",
                    "docs/guide.md",
                    1,
                    vec![
                        tree_output_node("i", "intro.md", "docs/guide.md/intro.md", 1, vec![]),
                        tree_output_node("n", "notes.html", "docs/guide.md/notes.html", 2, vec![]),
                    ],
                )],
            ),
            tree_output_node(
                "r",
                "readme.md",
                "readme.md",
                1,
                vec![tree_output_node(
                    "s",
                    "sub.md",
                    "readme.md/sub.md",
                    1,
                    vec![],
                )],
            ),
        ];
        assert_eq!(
            format_tree_text(&nodes),
            "├── docs/\n│   └── guide.md\n│       ├── intro.md\n│       └── notes.html\n└── readme.md\n    └── sub.md\n"
        );
        assert_eq!(format_tree_text(&[]), "");
    }

    #[test]
    fn tree_paths_format_filters_kinds_and_preserves_preorder() {
        let nodes = vec![
            tree_output_node(
                "d",
                "docs",
                "docs",
                0,
                vec![
                    tree_output_node("g", "guide.md", "docs/guide.md", 1, vec![]),
                    tree_output_node(
                        "p",
                        "page.html",
                        "docs/page.html",
                        2,
                        vec![tree_output_node(
                            "i",
                            "intro.md",
                            "docs/page.html/intro.md",
                            1,
                            vec![],
                        )],
                    ),
                ],
            ),
            tree_output_node("b", "banner.png", "banner.png", 3, vec![]),
        ];
        assert_eq!(
            format_paths_text(&nodes, &[]),
            "docs/\ndocs/guide.md\ndocs/page.html\ndocs/page.html/intro.md\nbanner.png\n"
        );
        assert_eq!(
            format_paths_text(&nodes, &[TreeKind::Markdown.code()]),
            "docs/guide.md\ndocs/page.html/intro.md\n"
        );
        assert_eq!(
            format_paths_text(
                &nodes,
                &[TreeKind::Folder.code(), TreeKind::Markdown.code()]
            ),
            "docs/\ndocs/guide.md\ndocs/page.html/intro.md\n"
        );
        assert_eq!(format_paths_text(&[], &[]), "");
    }

    #[test]
    fn tree_structured_json_prunes_non_matching_subtrees_and_keeps_ancestors() {
        let nodes = vec![
            tree_output_node(
                "d",
                "docs",
                "docs",
                0,
                vec![
                    tree_output_node("a", "a.md", "docs/a.md", 1, vec![]),
                    tree_output_node(
                        "h",
                        "b.html",
                        "docs/b.html",
                        2,
                        vec![tree_output_node("c", "c.md", "docs/b.html/c.md", 1, vec![])],
                    ),
                    tree_output_node("i", "pic.png", "docs/pic.png", 3, vec![]),
                ],
            ),
            tree_output_node("x", "other.bin", "other.bin", 99, vec![]),
        ];
        let pruned = prune_tree_nodes(nodes.clone(), &[TreeKind::Markdown.code()]);
        assert_eq!(pruned.len(), 1);
        assert_eq!(pruned[0].name, "docs");
        assert_eq!(pruned[0].children.len(), 2);
        assert_eq!(pruned[0].children[0].name, "a.md");
        assert_eq!(pruned[0].children[1].name, "b.html");
        assert_eq!(pruned[0].children[1].children[0].path, "docs/b.html/c.md");
        assert!(prune_tree_nodes(nodes.clone(), &[TreeKind::Asset.code()]).is_empty());

        let output = TreeOutput {
            workspace_id: "ws-1".into(),
            parent_id: TREE_ROOT_UUID.into(),
            truncated: false,
            nodes,
        };
        let value = serde_json::to_value(&output).unwrap();
        assert_eq!(value["workspaceId"], "ws-1");
        assert_eq!(value["parentId"], TREE_ROOT_UUID);
        assert_eq!(value["truncated"], false);
        assert_eq!(value["nodes"][0]["kindName"], "folder");
        assert_eq!(value["nodes"][0]["description"], "desc");
        assert_eq!(value["nodes"][0]["tags"][0], "tag");
        assert_eq!(value["nodes"][0]["treeVersion"], 2);
        assert_eq!(value["nodes"][0]["currentRevisionId"], "rev-1");
        assert_eq!(value["nodes"][0]["hasChildren"], true);
        assert_eq!(value["nodes"][1]["kindName"], "unknown");
        assert_eq!(value["nodes"][1]["hasChildren"], false);
        assert_eq!(value["nodes"][1]["children"], json!([]));
    }

    #[tokio::test]
    async fn tree_collector_respects_depth_and_has_children_for_all_container_kinds() {
        let responses = BTreeMap::from([
            (
                String::new(),
                vec![
                    tree_fixture_node("a", "folder", 0, true),
                    tree_fixture_node("m", "markdown.md", 1, true),
                    tree_fixture_node("h", "page.html", 2, true),
                    tree_fixture_node("i", "image.png", 3, false),
                ],
            ),
            ("a".into(), vec![tree_fixture_node("a1", "a1.md", 1, false)]),
            ("m".into(), vec![tree_fixture_node("m1", "m1.md", 1, true)]),
            (
                "m1".into(),
                vec![tree_fixture_node("m2", "m2.md", 1, false)],
            ),
            (
                "h".into(),
                vec![tree_fixture_node("h1", "h1.html", 2, false)],
            ),
        ]);
        let mut seen = Vec::new();
        let mut collector = TreeCollector {
            fetch: |parent: String| {
                seen.push(parent.clone());
                let found = responses.get(&parent).cloned().unwrap_or_default();
                std::future::ready(Ok((parent, found)))
            },
            visited: HashSet::new(),
            max_depth: 2,
            max_nodes: 100,
            count: 0,
            truncated: false,
        };
        let (_, nodes) = collector.collect(None).await.unwrap();
        assert!(!collector.truncated);
        assert_eq!(seen, vec!["", "a", "m", "h"]);
        assert_eq!(nodes[0].children[0].path, "folder/a1.md");
        assert_eq!(nodes[1].children[0].path, "markdown.md/m1.md");
        assert!(nodes[1].children[0].has_children);
        assert!(nodes[1].children[0].children.is_empty());
        assert_eq!(nodes[2].children[0].path, "page.html/h1.html");
        assert!(nodes[3].children.is_empty());

        let mut collector = TreeCollector {
            fetch: |parent: String| {
                let found = responses.get(&parent).cloned().unwrap_or_default();
                std::future::ready(Ok((parent, found)))
            },
            visited: HashSet::new(),
            max_depth: 3,
            max_nodes: 100,
            count: 0,
            truncated: false,
        };
        let (_, nodes) = collector.collect(None).await.unwrap();
        assert_eq!(
            nodes[1].children[0].children[0].path,
            "markdown.md/m1.md/m2.md"
        );
    }

    #[tokio::test]
    async fn tree_collector_prevents_cycles_and_duplicate_node_ids() {
        let responses = BTreeMap::from([
            (
                "".to_string(),
                vec![
                    tree_fixture_node("a", "a", 0, true),
                    tree_fixture_node("a", "a-duplicate", 0, true),
                ],
            ),
            ("a".into(), vec![tree_fixture_node("b", "b", 1, true)]),
            (
                "b".into(),
                vec![
                    tree_fixture_node("a", "cycle", 0, true),
                    tree_fixture_node("b2", "b2.md", 1, false),
                ],
            ),
        ]);
        let mut seen = Vec::new();
        let mut collector = TreeCollector {
            fetch: |parent: String| {
                seen.push(parent.clone());
                let found = responses.get(&parent).cloned().unwrap_or_default();
                std::future::ready(Ok((parent, found)))
            },
            visited: HashSet::new(),
            max_depth: 64,
            max_nodes: 100,
            count: 0,
            truncated: false,
        };
        let (_, nodes) = collector.collect(None).await.unwrap();
        assert!(!collector.truncated);
        assert_eq!(collector.count, 3);
        assert_eq!(seen, vec!["", "a", "b"]);
        assert_eq!(nodes.len(), 1);
        assert_eq!(nodes[0].children.len(), 1);
        assert_eq!(nodes[0].children[0].children.len(), 1);
        assert_eq!(nodes[0].children[0].children[0].name, "b2.md");
    }

    #[tokio::test]
    async fn tree_collector_truncates_at_max_nodes() {
        let many: Vec<FileTreeNode> = (1..=10)
            .map(|index| tree_fixture_node(&format!("n{index}"), &format!("{index}.md"), 1, false))
            .collect();
        let mut collector = TreeCollector {
            fetch: |parent: String| {
                let found = if parent.is_empty() {
                    many.clone()
                } else {
                    Vec::new()
                };
                std::future::ready(Ok((parent, found)))
            },
            visited: HashSet::new(),
            max_depth: 64,
            max_nodes: 4,
            count: 0,
            truncated: false,
        };
        let (_, nodes) = collector.collect(None).await.unwrap();
        assert!(collector.truncated);
        assert_eq!(nodes.len(), 4);

        let mut collector = TreeCollector {
            fetch: |parent: String| {
                let found = if parent.is_empty() {
                    many.clone()
                } else {
                    Vec::new()
                };
                std::future::ready(Ok((parent, found)))
            },
            visited: HashSet::new(),
            max_depth: 64,
            max_nodes: 10,
            count: 0,
            truncated: false,
        };
        let (_, nodes) = collector.collect(None).await.unwrap();
        assert!(!collector.truncated);
        assert_eq!(nodes.len(), 10);

        let mut fetches = Vec::new();
        let mut collector = TreeCollector {
            fetch: |parent: String| {
                fetches.push(parent.clone());
                let found = match parent.as_str() {
                    "" => vec![tree_fixture_node("a", "a", 0, true)],
                    "a" => vec![
                        tree_fixture_node("b", "b.md", 1, false),
                        tree_fixture_node("c", "c.md", 1, false),
                    ],
                    _ => Vec::new(),
                };
                std::future::ready(Ok((parent, found)))
            },
            visited: HashSet::new(),
            max_depth: 64,
            max_nodes: 2,
            count: 0,
            truncated: false,
        };
        let (_, nodes) = collector.collect(None).await.unwrap();
        assert!(collector.truncated);
        assert_eq!(collector.count, 2);
        assert_eq!(fetches, vec!["", "a"]);
        assert_eq!(nodes.len(), 1);
        assert_eq!(nodes[0].children.len(), 1);
    }

    #[tokio::test]
    async fn tree_mock_recurses_through_markdown_children_and_renders_all_formats() {
        let responses = tree_mock_responses();
        let expected_requests = responses.len() * 3;
        let (server, handle) = spawn_tree_mock(responses, expected_requests);
        let client = Client::new();
        let store = test_memory_store();

        let tree = gather_tree_output(
            &client,
            &server,
            &store,
            "ws-1",
            &tree_options(None, true, None, &[], TreeFormat::Tree),
            MAX_TREE_NODES,
        )
        .await
        .unwrap();
        assert_eq!(tree.warning, None);
        assert_eq!(
            tree.stdout,
            "├── docs/\n│   ├── guide.md\n│   └── page.html\n│       └── intro.md\n├── readme.md\n│   ├── intro.md\n│   └── deep.md\n│       └── leaf.md\n└── banner.png\n"
        );

        let paths = gather_tree_output(
            &client,
            &server,
            &store,
            "ws-1",
            &tree_options(None, true, None, &[], TreeFormat::Paths),
            MAX_TREE_NODES,
        )
        .await
        .unwrap();
        assert_eq!(paths.warning, None);
        assert_eq!(
            paths.stdout,
            "docs/\ndocs/guide.md\ndocs/page.html\ndocs/page.html/intro.md\nreadme.md\nreadme.md/intro.md\nreadme.md/deep.md\nreadme.md/deep.md/leaf.md\nbanner.png\n"
        );

        let structured = gather_tree_output(
            &client,
            &server,
            &store,
            "ws-1",
            &tree_options(None, true, None, &[], TreeFormat::Json),
            MAX_TREE_NODES,
        )
        .await
        .unwrap();
        assert_eq!(structured.warning, None);
        let value: Value = serde_json::from_str(&structured.stdout).unwrap();
        assert_eq!(value["workspaceId"], "ws-1");
        assert_eq!(value["parentId"], TREE_ROOT_UUID);
        assert_eq!(value["truncated"], false);
        assert_eq!(value["nodes"].as_array().unwrap().len(), 3);
        assert_eq!(value["nodes"][0]["path"], "docs");
        assert_eq!(value["nodes"][0]["kindName"], "folder");
        assert_eq!(value["nodes"][0]["description"], "Docs folder");
        assert_eq!(value["nodes"][0]["tags"][0], "public");
        assert_eq!(value["nodes"][0]["treeVersion"], 3);
        assert_eq!(
            value["nodes"][0]["children"][1]["children"][0]["path"],
            "docs/page.html/intro.md"
        );
        assert_eq!(value["nodes"][1]["kindName"], "markdown");
        assert_eq!(value["nodes"][1]["currentRevisionId"], "rev-readme");
        assert_eq!(
            value["nodes"][1]["children"][1]["children"][0]["path"],
            "readme.md/deep.md/leaf.md"
        );
        assert_eq!(value["nodes"][2]["kindName"], "image");
        assert_eq!(value["nodes"][2]["children"], json!([]));

        let seen = handle.join().unwrap();
        assert_eq!(
            seen,
            std::iter::repeat_n(
                vec![
                    "/v1/workspaces/ws-1/files/tree",
                    "/v1/workspaces/ws-1/files/tree?parentId=n-docs",
                    "/v1/workspaces/ws-1/files/tree?parentId=n-page",
                    "/v1/workspaces/ws-1/files/tree?parentId=n-readme",
                    "/v1/workspaces/ws-1/files/tree?parentId=n-readme-deep",
                ],
                3,
            )
            .flatten()
            .collect::<Vec<_>>()
        );
    }

    #[tokio::test]
    async fn tree_mock_parent_option_targets_uuid_and_sets_parent_id() {
        let path = format!("/v1/workspaces/ws-1/files/tree?parentId={TREE_PARENT_UUID}");
        let responses = BTreeMap::from([(
            path.clone(),
            json!({
                "parentId": TREE_PARENT_UUID,
                "nodes": [{"id": "child-1", "name": "child.md", "kind": 1, "hasChildren": false}]
            }),
        )]);
        let (server, handle) = spawn_tree_mock(responses, 1);
        let result = gather_tree_output(
            &Client::new(),
            &server,
            &test_memory_store(),
            "ws-1",
            &tree_options(Some(TREE_PARENT_UUID), false, None, &[], TreeFormat::Json),
            MAX_TREE_NODES,
        )
        .await
        .unwrap();
        assert_eq!(handle.join().unwrap(), vec![path]);
        let value: Value = serde_json::from_str(&result.stdout).unwrap();
        assert_eq!(value["parentId"], TREE_PARENT_UUID);
        assert_eq!(value["nodes"][0]["path"], "child.md");
        assert_eq!(value["nodes"][0]["kindName"], "markdown");
    }

    #[tokio::test]
    async fn tree_mock_max_depth_limits_requests() {
        let responses = tree_mock_responses();
        let (server, handle) = spawn_tree_mock(responses, 3);
        let result = gather_tree_output(
            &Client::new(),
            &server,
            &test_memory_store(),
            "ws-1",
            &tree_options(None, false, Some(2), &[], TreeFormat::Paths),
            MAX_TREE_NODES,
        )
        .await
        .unwrap();
        assert_eq!(
            result.stdout,
            "docs/\ndocs/guide.md\ndocs/page.html\nreadme.md\nreadme.md/intro.md\nreadme.md/deep.md\nbanner.png\n"
        );
        assert_eq!(
            handle.join().unwrap(),
            vec![
                "/v1/workspaces/ws-1/files/tree",
                "/v1/workspaces/ws-1/files/tree?parentId=n-docs",
                "/v1/workspaces/ws-1/files/tree?parentId=n-readme",
            ]
        );
    }

    #[tokio::test]
    async fn tree_mock_kind_filter_prunes_tree_and_filters_paths() {
        let responses = tree_mock_responses();
        let expected_requests = responses.len() * 3;
        let (server, handle) = spawn_tree_mock(responses, expected_requests);
        let client = Client::new();
        let store = test_memory_store();
        let kinds = [TreeKind::Markdown];

        let tree = gather_tree_output(
            &client,
            &server,
            &store,
            "ws-1",
            &tree_options(None, true, None, &kinds, TreeFormat::Tree),
            MAX_TREE_NODES,
        )
        .await
        .unwrap();
        assert_eq!(
            tree.stdout,
            "├── docs/\n│   ├── guide.md\n│   └── page.html\n│       └── intro.md\n└── readme.md\n    ├── intro.md\n    └── deep.md\n        └── leaf.md\n"
        );

        let paths = gather_tree_output(
            &client,
            &server,
            &store,
            "ws-1",
            &tree_options(None, true, None, &kinds, TreeFormat::Paths),
            MAX_TREE_NODES,
        )
        .await
        .unwrap();
        assert_eq!(
            paths.stdout,
            "docs/guide.md\ndocs/page.html/intro.md\nreadme.md\nreadme.md/intro.md\nreadme.md/deep.md\nreadme.md/deep.md/leaf.md\n"
        );

        let structured = gather_tree_output(
            &client,
            &server,
            &store,
            "ws-1",
            &tree_options(None, true, None, &kinds, TreeFormat::Json),
            MAX_TREE_NODES,
        )
        .await
        .unwrap();
        let value: Value = serde_json::from_str(&structured.stdout).unwrap();
        assert_eq!(value["nodes"].as_array().unwrap().len(), 2);
        assert_eq!(value["nodes"][0]["name"], "docs");
        assert_eq!(value["nodes"][0]["children"][1]["name"], "page.html");
        assert_eq!(value["nodes"][1]["name"], "readme.md");
        assert_eq!(handle.join().unwrap().len(), expected_requests);
    }

    #[tokio::test]
    async fn tree_mock_rejects_invalid_parent_without_network() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let server = server_url(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
        let error = gather_tree_output(
            &Client::new(),
            &server,
            &test_memory_store(),
            "ws-1",
            &tree_options(Some("not-a-uuid"), true, None, &[], TreeFormat::Json),
            MAX_TREE_NODES,
        )
        .await
        .unwrap_err();
        assert_eq!(error.to_string(), "--parent 必须使用 UUID");
        assert_eq!(
            listener.accept().unwrap_err().kind(),
            io::ErrorKind::WouldBlock
        );
    }

    #[tokio::test]
    async fn tree_mock_default_command_is_backward_compatible() {
        let path = "/v1/workspaces/ws-1/files/tree";
        let body = json!({
            "parentId": TREE_ROOT_UUID,
            "nodes": [{"id": "n1", "name": "docs", "kind": 0, "hasChildren": true}]
        });
        let responses = BTreeMap::from([(path.to_string(), body.clone())]);
        let (server, handle) = spawn_tree_mock(responses, 1);
        let response =
            fetch_raw_tree_response(&Client::new(), &server, &test_memory_store(), "ws-1", None)
                .await
                .unwrap();
        assert_eq!(handle.join().unwrap(), vec![path]);
        let printed: Value = response.json().await.unwrap();
        assert_eq!(printed, body);
        assert_eq!(
            serde_json::to_string_pretty(&printed).unwrap(),
            serde_json::to_string_pretty(&body).unwrap()
        );
    }

    #[tokio::test]
    async fn tree_mock_truncation_warns_on_stderr_without_polluting_stdout() {
        let path = "/v1/workspaces/ws-1/files/tree";
        let body = json!({
            "parentId": TREE_ROOT_UUID,
            "nodes": [
                {"id": "n1", "name": "a.md", "kind": 1, "hasChildren": false},
                {"id": "n2", "name": "b.md", "kind": 1, "hasChildren": false},
                {"id": "n3", "name": "c.md", "kind": 1, "hasChildren": false}
            ]
        });
        let (server, handle) = spawn_tree_mock(BTreeMap::from([(path.to_string(), body)]), 3);
        let client = Client::new();
        let store = test_memory_store();

        for format in [TreeFormat::Tree, TreeFormat::Paths] {
            let result = gather_tree_output(
                &client,
                &server,
                &store,
                "ws-1",
                &tree_options(None, true, None, &[], format),
                2,
            )
            .await
            .unwrap();
            assert_eq!(result.stdout.lines().count(), 2);
            assert!(!result.stdout.contains('警'));
            assert_eq!(
                result.warning.as_deref(),
                Some("警告：节点数已达上限 2，树输出已截断。")
            );
        }

        let structured = gather_tree_output(
            &client,
            &server,
            &store,
            "ws-1",
            &tree_options(None, true, None, &[], TreeFormat::Json),
            2,
        )
        .await
        .unwrap();
        let value: Value = serde_json::from_str(&structured.stdout).unwrap();
        assert_eq!(value["truncated"], true);
        assert_eq!(value["nodes"].as_array().unwrap().len(), 2);
        assert_eq!(structured.warning, None);
        assert_eq!(handle.join().unwrap().len(), 3);
    }

    #[test]
    fn link_audit_cli_parses_and_builds_url_and_summary() {
        let server = Url::parse("http://127.0.0.1:18760").unwrap();
        let ws = "11111111-1111-1111-1111-111111111111";
        let root = "22222222-2222-2222-2222-222222222222";
        let args = Args::try_parse_from([
            "cairn",
            "link-audit",
            ws,
            "--root",
            root,
            "--include-valid",
            "--limit",
            "50",
            "--format",
            "summary",
        ])
        .unwrap();
        match args.command {
            Command::LinkAudit {
                workspace,
                root: parsed_root,
                node,
                include_valid,
                limit,
                format,
            } => {
                assert_eq!(workspace, ws);
                assert_eq!(parsed_root.as_deref(), Some(root));
                assert_eq!(node, None);
                assert!(include_valid);
                assert_eq!(limit, Some(50));
                assert_eq!(format, LinkAuditFormat::Summary);
            }
            _ => panic!("expected link-audit"),
        }

        assert!(
            Args::try_parse_from(["cairn", "link-audit", ws, "--root", root, "--node", root])
                .is_err()
        );
        assert!(Args::try_parse_from(["cairn", "link-audit", ws, "--limit", "0"]).is_err());

        let url = link_audit_url(&server, ws, Some(root), None, true, Some(50)).unwrap();
        assert_eq!(
            url.as_str(),
            "http://127.0.0.1:18760/v1/workspaces/11111111-1111-1111-1111-111111111111/files/link-audit?rootNodeId=22222222-2222-2222-2222-222222222222&includeValid=true&limit=50"
        );

        let payload = serde_json::json!({
            "scope": "subtree",
            "scannedDocuments": 4,
            "totalLinksChecked": 6,
            "validLinkCount": 4,
            "brokenLinkCount": 2,
            "truncated": true,
            "brokenLinks": [
                { "sourcePath": "docs/a.md", "rawTarget": "../missing.md", "reason": "target_not_found" }
            ],
            "unreadableNodes": [
                { "path": "docs/bad.md", "reason": "blob_missing" }
            ],
            "backlinks": [
                { "targetPath": "docs/index.md", "incomingCount": 3 }
            ]
        });
        let (summary, warning) = format_link_audit_summary(&payload);
        assert!(summary.contains("范围: subtree"));
        assert!(summary.contains("docs/a.md -> ../missing.md (target_not_found)"));
        assert!(summary.contains("docs/bad.md (blob_missing)"));
        assert!(summary.contains("docs/index.md (3)"));
        assert!(warning.is_some());
    }
}
