//! Shell Tauri do Zeno: janelas, bandeja, overlay, autostart e ponte com o serviço.

mod autostart;
mod overlay;
mod sidecar;
mod tray;

use tauri::{AppHandle, Manager, RunEvent, WindowEvent};

use overlay::OverlayState;
use sidecar::{Sidecar, SvcStatus};

pub const MAIN_LABEL: &str = "main";

/// Mostra e foca a janela principal (bandeja, segunda instância).
pub fn show_main(app: &AppHandle) {
    if let Some(win) = app.get_webview_window(MAIN_LABEL) {
        let _ = win.unminimize();
        let _ = win.show();
        let _ = win.set_focus();
    }
}

/// Escreve uma mensagem JSON (uma linha) no stdin do serviço.
#[tauri::command]
fn svc_send(sidecar: tauri::State<'_, Sidecar>, json: String) -> Result<(), String> {
    sidecar.send_line(&json)
}

/// Estado atual do serviço (o frontend chama ao carregar; depois acompanha `svc://status`).
#[tauri::command]
fn svc_status(sidecar: tauri::State<'_, Sidecar>) -> SvcStatus {
    sidecar.status()
}

pub fn run() {
    let minimized = std::env::args().any(|a| a == "--minimized");

    let app = tauri::Builder::default()
        .plugin(tauri_plugin_single_instance::init(|app, _args, _cwd| show_main(app)))
        .plugin(tauri_plugin_shell::init())
        .plugin(tauri_plugin_notification::init())
        .plugin(tauri_plugin_global_shortcut::Builder::new().build())
        .manage(Sidecar::default())
        .manage(OverlayState::default())
        .invoke_handler(tauri::generate_handler![
            svc_send,
            svc_status,
            overlay::overlay_configure,
            overlay::overlay_get_config,
            overlay::overlay_set_active,
            overlay::overlay_is_active,
            autostart::set_autostart,
            autostart::get_autostart,
        ])
        .setup(move |app| {
            let handle = app.handle().clone();
            tray::create(&handle)?;
            overlay::init(&handle);
            sidecar::start(handle.clone());
            if !minimized {
                show_main(&handle);
            }
            Ok(())
        })
        .on_window_event(|window, event| {
            // Fechar a janela principal só esconde: o monitoramento continua na bandeja.
            if window.label() == MAIN_LABEL {
                if let WindowEvent::CloseRequested { api, .. } = event {
                    api.prevent_close();
                    let _ = window.hide();
                }
            }
        })
        .build(tauri::generate_context!())
        .expect("erro ao iniciar o Zeno");

    app.run(|handle, event| {
        if let RunEvent::Exit = event {
            sidecar::shutdown(handle);
        }
    });
}
