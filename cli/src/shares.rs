use std::io;

use clap::{Args, Subcommand};
use reqwest::{Client, Method, Url};
use serde_json::{Value, json};

use crate::{
    Result, checked, endpoint, failure, looks_like_uuid, print_json, read_secret, send_authed,
};

#[derive(Args)]
pub(crate) struct LinkOptions {
    /// Read the optional visitor access code from one line on standard input.
    #[arg(long)]
    access_code_stdin: bool,
    #[arg(long, value_parser = clap::value_parser!(u32).range(1..=720))]
    duration_hours: Option<u32>,
}

impl LinkOptions {
    fn code(&self, input: impl io::BufRead) -> Result<Option<String>> {
        if !self.access_code_stdin {
            return Ok(None);
        }
        let code = read_secret(input, 64)?;
        if code.encode_utf16().count() < 6 {
            return Err(failure("访问码至少需要 6 个字符").into());
        }
        Ok(Some(code))
    }
}

#[derive(Subcommand)]
pub(crate) enum KnowledgeAction {
    /// Share an entire workspace, a page, or a subtree.
    Create {
        workspace: String,
        #[arg(long)]
        node: Option<String>,
        #[arg(long, requires = "node")]
        include_subpages: bool,
        /// Optional label (max 80 chars, no control characters).
        #[arg(long)]
        label: Option<String>,
        #[command(flatten)]
        options: LinkOptions,
    },
    /// Edit a share link's label, expiry, or access code.
    Edit {
        link: String,
        /// Optional label (max 80 chars, no control characters).
        #[arg(long)]
        label: Option<String>,
        #[arg(long, value_enum, ignore_case = true, default_value_t = ExpiryMode::Keep)]
        expiry_mode: ExpiryMode,
        #[arg(long, value_parser = clap::value_parser!(u32).range(1..=720))]
        duration_hours: Option<u32>,
        #[arg(long, value_enum, ignore_case = true, default_value_t = AccessCodeMode::Keep)]
        access_code_mode: AccessCodeMode,
        /// Read the new visitor access code from one line on standard input (required when --access-code-mode set).
        #[arg(long)]
        access_code_stdin: bool,
    },
    List {
        #[arg(long)]
        workspace: Option<String>,
        #[arg(long, requires = "workspace")]
        node: Option<String>,
    },
    Pause {
        link: String,
    },
    Resume {
        link: String,
    },
    Disable {
        link: String,
    },
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, clap::ValueEnum)]
pub(crate) enum ExpiryMode {
    Keep,
    SetDuration,
    Never,
}

impl ExpiryMode {
    fn as_api(self) -> &'static str {
        match self {
            Self::Keep => "keep",
            Self::SetDuration => "set_duration",
            Self::Never => "never",
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, clap::ValueEnum)]
pub(crate) enum AccessCodeMode {
    Keep,
    Set,
    Clear,
}

impl AccessCodeMode {
    fn as_api(self) -> &'static str {
        match self {
            Self::Keep => "keep",
            Self::Set => "set",
            Self::Clear => "clear",
        }
    }
}

#[derive(Subcommand)]
pub(crate) enum SiteAction {
    List,
    Links {
        site: String,
        #[command(subcommand)]
        action: SiteLinkAction,
    },
}

#[derive(Subcommand)]
pub(crate) enum SiteLinkAction {
    Create {
        /// Switch the site to link-only visibility and issue its first link.
        #[arg(long)]
        enable_sharing: bool,
        #[command(flatten)]
        options: LinkOptions,
    },
    List,
    Pause {
        link: String,
    },
    Resume {
        link: String,
    },
    Disable {
        link: String,
    },
}

fn id(value: &str) -> Result<&str> {
    if !looks_like_uuid(value) {
        return Err(failure("资源 ID 必须是 UUID").into());
    }
    Ok(value)
}

fn validate_label(label: &str) -> Result<()> {
    let trimmed = label.trim();
    if trimmed.encode_utf16().count() > 80 {
        return Err(failure("备注标签不能超过 80 个字符").into());
    }
    if trimmed.chars().any(char::is_control) {
        return Err(failure("备注标签不能包含控制字符").into());
    }
    Ok(())
}

fn build_edit_payload(
    label: Option<&str>,
    expiry_mode: ExpiryMode,
    duration_hours: Option<u32>,
    access_code_mode: AccessCodeMode,
    access_code_stdin: bool,
    input: impl io::BufRead,
) -> Result<Value> {
    if let Some(label) = label {
        validate_label(label)?;
    }
    if expiry_mode == ExpiryMode::SetDuration && duration_hours.is_none() {
        return Err(failure("--expiry-mode set-duration 需要指定 --duration-hours").into());
    }
    if expiry_mode != ExpiryMode::SetDuration && duration_hours.is_some() {
        return Err(failure("仅当 --expiry-mode set-duration 时可传入 --duration-hours").into());
    }
    let code = if access_code_mode == AccessCodeMode::Set {
        if !access_code_stdin {
            return Err(
                failure("--access-code-mode set 需要通过 --access-code-stdin 提供密码").into(),
            );
        }
        let secret = read_secret(input, 64)?;
        if secret.encode_utf16().count() < 6 {
            return Err(failure("访问码至少需要 6 个字符").into());
        }
        Some(secret)
    } else {
        if access_code_stdin {
            return Err(failure("仅当 --access-code-mode set 时可传入 --access-code-stdin").into());
        }
        None
    };
    Ok(json!({
        "label": label.map(str::trim),
        "expiryMode": expiry_mode.as_api(),
        "durationHours": duration_hours,
        "accessCodeMode": access_code_mode.as_api(),
        "accessCode": code,
    }))
}

fn knowledge_endpoint(server: &Url, workspace: Option<&str>, node: Option<&str>) -> Result<Url> {
    match (workspace, node) {
        (Some(ws), Some(node)) => endpoint(
            server,
            &[
                "v1",
                "workspaces",
                id(ws)?,
                "files",
                "nodes",
                id(node)?,
                "shares",
            ],
        ),
        (Some(ws), None) => endpoint(server, &["v1", "workspaces", id(ws)?, "shares"]),
        (None, None) => endpoint(server, &["v1", "shares"]),
        (None, Some(_)) => Err(failure("--node 需要 --workspace").into()),
    }
}

pub(crate) async fn knowledge(
    client: &Client,
    server: &Url,
    action: KnowledgeAction,
) -> Result<()> {
    match action {
        KnowledgeAction::Create {
            workspace,
            node,
            include_subpages,
            label,
            options,
        } => {
            if let Some(label) = label.as_deref() {
                validate_label(label)?;
            }
            let url = knowledge_endpoint(server, Some(&workspace), node.as_deref())?;
            let code = options.code(io::stdin().lock())?;
            create(
                client,
                server,
                Method::POST,
                url,
                json!({
                    "accessCode": code,
                    "durationHours": options.duration_hours,
                    "includeSubpages": node.is_none() || include_subpages,
                    "label": label.as_deref().map(str::trim),
                }),
            )
            .await
        }
        KnowledgeAction::Edit {
            link,
            label,
            expiry_mode,
            duration_hours,
            access_code_mode,
            access_code_stdin,
        } => {
            let payload = build_edit_payload(
                label.as_deref(),
                expiry_mode,
                duration_hours,
                access_code_mode,
                access_code_stdin,
                io::stdin().lock(),
            )?;
            let url = endpoint(server, &["v1", "shares", id(&link)?])?;
            create(client, server, Method::PATCH, url, payload).await
        }
        KnowledgeAction::List { workspace, node } => {
            list(
                client,
                server,
                knowledge_endpoint(server, workspace.as_deref(), node.as_deref())?,
            )
            .await
        }
        action => {
            let (link, state) = match action {
                KnowledgeAction::Pause { link } => (link, "paused"),
                KnowledgeAction::Resume { link } => (link, "active"),
                KnowledgeAction::Disable { link } => (link, "disabled"),
                _ => unreachable!(),
            };
            set_state(
                client,
                server,
                endpoint(server, &["v1", "shares", id(&link)?, "state"])?,
                state,
            )
            .await
        }
    }
}

pub(crate) async fn sites(client: &Client, server: &Url, action: SiteAction) -> Result<()> {
    let SiteAction::Links { site, action } = action else {
        return list(client, server, endpoint(server, &["v1", "sites"])?).await;
    };
    let base = ["v1", "sites", id(&site)?, "public-links"];
    match action {
        SiteLinkAction::Create {
            enable_sharing,
            options,
        } => {
            let code = options.code(io::stdin().lock())?;
            let mut payload = json!({"accessCode": code, "durationHours": options.duration_hours});
            let (method, url) = if enable_sharing {
                payload["enabled"] = json!(true);
                (
                    Method::PUT,
                    endpoint(server, &["v1", "sites", &site, "sharing"])?,
                )
            } else {
                (Method::POST, endpoint(server, &base)?)
            };
            create(client, server, method, url, payload).await
        }
        SiteLinkAction::List => list(client, server, endpoint(server, &base)?).await,
        SiteLinkAction::Disable { link } => {
            let url = endpoint(server, &[&base[..], &[id(&link)?]].concat())?;
            checked(
                send_authed(client, server, |token| {
                    Ok(client.delete(url.clone()).bearer_auth(token))
                })
                .await?,
            )
            .await?;
            Ok(())
        }
        action => {
            let (link, state) = match action {
                SiteLinkAction::Pause { link } => (link, "paused"),
                SiteLinkAction::Resume { link } => (link, "active"),
                _ => unreachable!(),
            };
            let url = endpoint(server, &[&base[..], &[id(&link)?, "state"]].concat())?;
            set_state(client, server, url, state).await
        }
    }
}

async fn list(client: &Client, server: &Url, url: Url) -> Result<()> {
    print_json(
        send_authed(client, server, |token| {
            Ok(client.get(url.clone()).bearer_auth(token))
        })
        .await?,
    )
    .await
}

async fn set_state(client: &Client, server: &Url, url: Url, state: &str) -> Result<()> {
    let response = send_authed(client, server, |token| {
        Ok(client
            .put(url.clone())
            .bearer_auth(token)
            .json(&json!({"state": state})))
    })
    .await?;
    if response.status() == reqwest::StatusCode::NO_CONTENT {
        return Ok(());
    }
    print_json(response).await
}

async fn create(
    client: &Client,
    server: &Url,
    method: Method,
    url: Url,
    payload: Value,
) -> Result<()> {
    let response = send_authed(client, server, |token| {
        Ok(client
            .request(method.clone(), url.clone())
            .bearer_auth(token)
            .json(&payload))
    })
    .await
    .map_err(|error| {
        // Error responses from a secret-bearing request may echo the submitted body.
        if let Some(http) = error.downcast_ref::<crate::ApiHttpError>() {
            failure(format!("创建链接失败（HTTP {}）", http.status)).into()
        } else {
            error
        }
    })?;
    let reply: Value = response
        .json()
        .await
        .map_err(|_| failure("链接创建响应无效"))?;
    let code = payload.get("accessCode").and_then(Value::as_str);
    let reply = public_link_response(reply, code);
    println!("{}", serde_json::to_string_pretty(&reply)?);
    Ok(())
}

fn public_link_response(mut reply: Value, code: Option<&str>) -> Value {
    crate::ApiHttpError::remove_credentials(&mut reply);
    if let Some(code) = code {
        redact_value(&mut reply, code);
    }
    reply
}

fn redact_value(value: &mut Value, code: &str) {
    match value {
        Value::Object(map) => map.retain(|key, value| {
            redact_value(value, code);
            !key.contains(code)
        }),
        Value::Array(items) => items.iter_mut().for_each(|value| redact_value(value, code)),
        Value::String(text) => *text = text.replace(code, "[REDACTED]"),
        _ => {}
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{Args, Command};
    use clap::Parser;

    #[test]
    fn visitor_codes_use_stdin_only_for_both_link_kinds() {
        let id = "00000000-0000-0000-0000-000000000001";
        for prefix in [
            vec!["cairn", "shares", "create", id],
            vec!["cairn", "sites", "links", id, "create"],
        ] {
            let mut args = prefix.clone();
            args.push("--access-code-stdin");
            let options = match Args::try_parse_from(args).unwrap().command {
                Command::Shares {
                    action: KnowledgeAction::Create { options, .. },
                }
                | Command::Sites {
                    action:
                        Some(SiteAction::Links {
                            action: SiteLinkAction::Create { options, .. },
                            ..
                        }),
                } => options,
                _ => panic!("unexpected link command"),
            };
            assert_eq!(
                options.code(" a bcd \r\n".as_bytes()).unwrap().as_deref(),
                Some(" a bcd ")
            );
            assert!(options.code("short\n".as_bytes()).is_err());
            assert!(options.code("x".repeat(65).as_bytes()).is_err());
            for secret_arg in [vec!["--access-code", "placeholder"], vec!["placeholder"]] {
                let mut args = prefix.clone();
                args.extend(secret_arg);
                assert!(Args::try_parse_from(args).is_err());
            }
        }
    }

    #[test]
    fn strips_credentials_from_echoed_create_response() {
        let reply = public_link_response(
            json!({
                "requiresCode": true,
                "access_code": "other",
                "url": "/share/visitor-link",
                "message": "echoed test-secret",
            }),
            Some("test-secret"),
        );
        assert_eq!(reply["url"], "/share/visitor-link");
        assert_eq!(reply["requiresCode"], true);
        assert!(!reply.to_string().contains("test-secret"));
        assert!(reply.get("access_code").is_none());
    }

    #[test]
    fn edit_share_payload_validates_modes_and_uses_stdin_for_codes() {
        let link = "00000000-0000-0000-0000-000000000002";
        let args = Args::try_parse_from([
            "cairn",
            "shares",
            "edit",
            link,
            "--label",
            "对外周报",
            "--expiry-mode",
            "set-duration",
            "--duration-hours",
            "48",
            "--access-code-mode",
            "set",
            "--access-code-stdin",
        ])
        .unwrap();
        match args.command {
            Command::Shares {
                action:
                    KnowledgeAction::Edit {
                        link: parsed_link,
                        label,
                        expiry_mode,
                        duration_hours,
                        access_code_mode,
                        access_code_stdin,
                    },
            } => {
                assert_eq!(parsed_link, link);
                let payload = build_edit_payload(
                    label.as_deref(),
                    expiry_mode,
                    duration_hours,
                    access_code_mode,
                    access_code_stdin,
                    "new-secret\n".as_bytes(),
                )
                .unwrap();
                assert_eq!(payload["label"], "对外周报");
                assert_eq!(payload["expiryMode"], "set_duration");
                assert_eq!(payload["durationHours"], 48);
                assert_eq!(payload["accessCodeMode"], "set");
                assert_eq!(payload["accessCode"], "new-secret");
            }
            _ => panic!("expected shares edit"),
        }
        assert!(
            build_edit_payload(
                None,
                ExpiryMode::SetDuration,
                None,
                AccessCodeMode::Keep,
                false,
                "".as_bytes(),
            )
            .is_err()
        );
        assert!(
            build_edit_payload(
                None,
                ExpiryMode::Keep,
                None,
                AccessCodeMode::Set,
                false,
                "secret1\n".as_bytes(),
            )
            .is_err()
        );
        assert!(
            build_edit_payload(
                Some("bad\nlabel"),
                ExpiryMode::Keep,
                None,
                AccessCodeMode::Keep,
                false,
                "".as_bytes(),
            )
            .is_err()
        );
        let clear = build_edit_payload(
            None,
            ExpiryMode::Never,
            None,
            AccessCodeMode::Clear,
            false,
            "".as_bytes(),
        )
        .unwrap();
        assert_eq!(clear["expiryMode"], "never");
        assert_eq!(clear["accessCodeMode"], "clear");
        assert!(clear["accessCode"].is_null());
    }
}
