#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use cairn_desktop::{bootstrap::PairingQueue, commands, pairing, protocol, state::DesktopState};
use tauri::{
    webview::{NewWindowResponse, WebviewWindowBuilder},
    AppHandle, Emitter, Manager, WebviewUrl,
};
use tauri_plugin_opener::OpenerExt;
use url::Url;

/// 本地壳只允许导航到自身 Origin（§9.6）。服务器地址也不行：一旦内置页面被导航到
/// 远端页面，该页面就继承了 IPC 能力。
pub fn is_local_navigation(target: &Url, allowed_origins: &[String]) -> bool {
    // WebKitGTK also runs the navigation callback for an iframe's inline document.
    // This exact internal URL carries no external content. The frame still enforces
    // the preview's sandbox and CSP. Do not allow other about: URLs or blob: URLs.
    #[cfg(target_os = "linux")]
    if target.as_str() == "about:srcdoc" {
        return true;
    }
    if target.scheme() == "tauri" {
        // 仅放行精确的 tauri://localhost 本地壳；任意 tauri://* 宿主或端口一律拒绝。
        return target
            .host_str()
            .is_some_and(|host| host.eq_ignore_ascii_case("localhost"))
            && target.port().is_none()
            && target.username().is_empty()
            && target.password().is_none();
    }
    if !target.username().is_empty() || target.password().is_some() {
        return false;
    }
    let origin = target.origin().ascii_serialization();
    allowed_origins.iter().any(|value| value == &origin)
}

fn local_origins(app: &AppHandle) -> Vec<String> {
    let mut origins = vec!["tauri://localhost".to_string()];
    #[cfg(target_os = "windows")]
    origins.push("http://tauri.localhost".to_string());
    if cfg!(debug_assertions) && tauri::is_dev() {
        if let Some(dev) = &app.config().build.dev_url {
            origins.push(dev.origin().ascii_serialization());
        }
    }
    origins
}

fn open_in_browser(app: &AppHandle, url: &Url) {
    if matches!(url.scheme(), "http" | "https")
        && url.username().is_empty()
        && url.password().is_none()
    {
        let _ = app.opener().open_url(url.as_str(), None::<&str>);
    }
}

fn create_shell(app: &AppHandle) -> tauri::Result<()> {
    let allowed = local_origins(app);
    let guard = allowed.clone();
    let navigation_app = app.clone();
    let window_app = app.clone();
    WebviewWindowBuilder::new(app, "workbench", WebviewUrl::App("index.html".into()))
        .title("Cairn")
        .inner_size(1280.0, 820.0)
        .min_inner_size(760.0, 520.0)
        .initialization_script("window.__CAIRN_DESKTOP__ = true;")
        .on_navigation(move |url| {
            if is_local_navigation(url, &guard) {
                return true;
            }
            open_in_browser(&navigation_app, url);
            false
        })
        .on_new_window(move |url, _| {
            open_in_browser(&window_app, &url);
            NewWindowResponse::Deny
        })
        .build()?;
    Ok(())
}

fn present_pairing(app: &AppHandle, preview: Option<pairing::PairingPreview>) {
    let handle = app.clone();
    let _ = app.run_on_main_thread(move || {
        if let Some(window) = handle.get_webview_window("workbench") {
            if let Some(preview) = preview {
                let _ = window.emit("desktop:pairing", preview);
            }
            let _ = window.unminimize();
            let _ = window.show();
            let _ = window.set_focus();
        }
    });
}

fn finish_launch(app: AppHandle) {
    tauri::async_runtime::spawn(async move {
        // Finder delivers its initial open-URL events on the main event loop.
        #[cfg(target_os = "macos")]
        tokio::time::sleep(std::time::Duration::from_millis(750)).await;
        let state = app.state::<DesktopState>();
        if let Some(directory) = cairn_desktop::bootstrap::LocalServer::data_dir() {
            if let Err(error) = state.bootstrap_local(&directory).await {
                tracing::warn!("local Cairn bootstrap unavailable: {error}");
            }
        }

        let handle = app.clone();
        let _ = app.run_on_main_thread(move || {
            if let Err(error) = create_shell(&handle) {
                tracing::error!("could not create Cairn window: {error}");
                handle.exit(1);
                return;
            }
            commands::spawn_sync_loop(handle);
        });
    });
}

fn main() {
    let (pending, server) = pairing::launch_arguments(std::env::args().skip(1));
    let startup_pairing = PairingQueue::default();
    if let Some(request) = pending {
        startup_pairing.set(request);
    }
    let instance_pairing = startup_pairing.clone();
    #[cfg(target_os = "macos")]
    let open_urls = startup_pairing.clone();
    let desktop = tauri::Builder::default()
        .plugin(tauri_plugin_single_instance::init(
            move |app, args, _cwd| {
                let preview = instance_pairing.capture_launch(args.into_iter().skip(1));
                present_pairing(app, preview);
            },
        ))
        .plugin(tauri_plugin_opener::init())
        .plugin(tauri_plugin_dialog::init())
        .register_asynchronous_uri_scheme_protocol("cairn-asset", |ctx, request, responder| {
            let app = ctx.app_handle().clone();
            let uri = request.uri().to_string();
            let method = request.method().clone();
            let range = request
                .headers()
                .get("range")
                .and_then(|value| value.to_str().ok())
                .map(str::to_owned);
            tauri::async_runtime::spawn(async move {
                let state = app.state::<DesktopState>();
                let asset = protocol::serve_request(&state, &uri, method, range.as_deref()).await;
                responder.respond(asset.into_http());
            });
        })
        .invoke_handler(tauri::generate_handler![
            commands::app_info,
            commands::configure_server,
            commands::session_status,
            commands::session_access_status,
            commands::pending_pairing,
            commands::prepare_pairing,
            commands::bootstrap_local_server,
            commands::cancel_pairing,
            commands::confirm_pairing,
            commands::fetch_server_auth_providers,
            commands::start_external_login,
            commands::cancel_external_login,
            commands::reconnect_desktop,
            commands::session_logout,
            commands::unsynced_summary,
            commands::store_editor_buffer,
            commands::read_editor_buffer,
            commands::export_all_unsynced_drafts,
            commands::api_request,
            commands::sync_status,
            commands::sync_now,
            commands::sync_set_mode,
            commands::sync_set_offline_workspaces,
            commands::list_conflicts,
            commands::list_cached_revisions,
            commands::read_cached_revision_text,
            commands::read_conflict_contents,
            commands::resolve_conflict,
            commands::resolve_save_conflict,
            commands::local_search,
            commands::download_desktop_update,
            commands::open_external,
            commands::save_export,
            commands::export_drafts,
        ])
        .setup(move |app| {
            let config_root = app.path().app_config_dir()?;
            let data_root = app.path().app_data_dir()?;
            let state = DesktopState::new(config_root, data_root)
                .map_err(|error| std::io::Error::other(error.to_string()))?;
            let state = tauri::async_runtime::block_on(
                state.initialize_launch(server.as_deref(), startup_pairing),
            );
            app.manage(state);
            Ok(())
        })
        .build(tauri::generate_context!())
        .expect("无法启动 Cairn");
    desktop.run(move |app, event| match event {
        tauri::RunEvent::Ready => finish_launch(app.clone()),
        #[cfg(target_os = "macos")]
        tauri::RunEvent::Opened { urls, .. } => {
            let preview = open_urls.capture_launch(urls.into_iter().map(Into::into));
            present_pairing(app, preview);
        }
        _ => {}
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn origins() -> Vec<String> {
        vec![
            "tauri://localhost".to_string(),
            "http://tauri.localhost".to_string(),
            "http://127.0.0.1:5173".to_string(),
        ]
    }

    #[test]
    fn inline_preview_only_accepts_the_webkit_srcdoc_marker() {
        let allowed = origins();
        assert_eq!(
            is_local_navigation(&Url::parse("about:srcdoc").unwrap(), &allowed),
            cfg!(target_os = "linux")
        );
        for blocked in [
            "about:blank",
            "about:srcdoc?path=/",
            "about:srcdoc#section",
            "about:srcdoc/extra",
            "data:text/html,example",
            "blob:https://example.net/document",
            "cairn-asset://localhost/ws/example",
        ] {
            assert!(
                !is_local_navigation(&Url::parse(blocked).unwrap(), &allowed),
                "{blocked}"
            );
        }
    }

    #[test]
    fn shell_can_only_navigate_to_its_own_origin() {
        let allowed = origins();
        assert!(is_local_navigation(
            &Url::parse("tauri://localhost/index.html").unwrap(),
            &allowed
        ));
        assert!(is_local_navigation(
            &Url::parse("http://tauri.localhost/index.html").unwrap(),
            &allowed
        ));
        assert!(is_local_navigation(
            &Url::parse("http://127.0.0.1:5173/workbench").unwrap(),
            &allowed
        ));
        // 远程页面都不再允许在窗口内导航。
        for blocked in [
            "https://cairn.example/",
            "https://example.net/login",
            "http://127.0.0.1:5174/",
            "file:///C:/Windows/win.ini",
            "tauri://evil.test/index.html",
            "tauri://localhost.evil.test/",
            "tauri://localhost:18761/",
        ] {
            assert!(
                !is_local_navigation(&Url::parse(blocked).unwrap(), &allowed),
                "{blocked}"
            );
        }
    }
}
