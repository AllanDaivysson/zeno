//! Shell Tauri do Zeno: janelas, bandeja, overlay, autostart e ponte com o serviço.

mod autostart;
mod overlay;
mod privilege;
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

/// Envia uma mensagem JSON (uma linha) ao serviço. Sem a interface elevada, o que altera o
/// Windows vai para um auxiliar aberto com UAC (o monitor recusaria).
#[tauri::command]
fn svc_send(app: AppHandle, sidecar: tauri::State<'_, Sidecar>, json: String) -> Result<(), String> {
    if sidecar.mode() != "full" && privilege::method_of(&json).is_some_and(|m| privilege::is_privileged(&m)) {
        privilege::run_operation(&app, json);
        return Ok(());
    }
    sidecar.send_line(&json)
}

/// Estado atual do serviço (o frontend chama ao carregar; depois acompanha `svc://status`).
#[tauri::command]
fn svc_status(sidecar: tauri::State<'_, Sidecar>) -> SvcStatus {
    sidecar.status()
}

/// Domínios oficiais que o app pode abrir no navegador (páginas de driver e notas de versão).
const ALLOWED_URL_HOSTS: &[&str] = &["nvidia.com", "amd.com", "intel.com", "wagnardsoft.com", "microsoft.com"];

/// Valida um link https de um domínio permitido (ou subdomínio), sem caracteres de controle ou aspas.
fn validate_url(url: &str) -> Result<(), String> {
    let rest = url.strip_prefix("https://").ok_or("Só links https podem ser abertos.")?;
    if url.len() > 2048 || url.chars().any(|c| c.is_control() || c == '"' || c == ' ') {
        return Err("Link inválido.".into());
    }
    let host = rest.split(['/', '?', '#']).next().unwrap_or("").to_ascii_lowercase();
    if host.contains('@') || host.contains(':') {
        return Err("Link inválido.".into());
    }
    if ALLOWED_URL_HOSTS.iter().any(|d| host == *d || host.ends_with(&format!(".{d}"))) {
        Ok(())
    } else {
        Err(format!("O Zeno só abre sites oficiais dos fabricantes (recusado: {host})."))
    }
}

/// Abre um link oficial no navegador padrão.
#[tauri::command]
fn open_url(url: String) -> Result<(), String> {
    validate_url(&url)?;
    std::process::Command::new("explorer.exe")
        .arg(&url)
        .spawn()
        .map(|_| ())
        .map_err(|e| format!("Não foi possível abrir o navegador: {e}"))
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
            open_url,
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

#[cfg(test)]
mod tests {
    use super::validate_url;

    #[test]
    fn urls() {
        assert!(validate_url("https://www.nvidia.com/en-us/drivers/details/288950/").is_ok());
        assert!(validate_url("https://www.amd.com/en/support").is_ok());
        assert!(validate_url("http://www.amd.com/").is_err());
        assert!(validate_url("https://evil.com/?x=amd.com").is_err());
        assert!(validate_url("https://notamd.com/").is_err());
        assert!(validate_url("https://amd.com@evil.com/").is_err());
        assert!(validate_url("https://www.intel.com/a\" b").is_err());
    }
}
