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
        #[command(flatten)]
        options: LinkOptions,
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
            options,
        } => {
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
                }),
            )
            .await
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
}
