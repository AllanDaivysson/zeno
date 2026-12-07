//! Janela de overlay (label `overlay`) + atalho global para mostrar/ocultar.
//!
//! A configuração (atalho, posição, itens, RTSS) vem do frontend principal, que a lê das
//! Settings do serviço, via `overlay_configure`. Quando o overlay é ativado, o Rust pede ao
//! serviço `games.start`; se `useRtss` e o RTSS estiver rodando, usa o OSD do RTSS
//! (`rtss.setEnabled`) em vez da janela própria.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Mutex;

use serde::{Deserialize, Serialize};
use serde_json::json;
use tauri::menu::MenuItem;
use tauri::{AppHandle, Emitter, Manager, PhysicalPosition, Runtime, WebviewWindow, Wry};
use tauri_plugin_global_shortcut::{GlobalShortcutExt, Shortcut, ShortcutState};

use crate::sidecar::Sidecar;

pub const LABEL: &str = "overlay";
pub const EVENT_CONFIG: &str = "overlay://config";
pub const EVENT_STATE: &str = "overlay://state";
/// Aviso para a janela principal (ex.: RTSS falhou e o overlay voltou para a janela própria).
pub const EVENT_NOTICE: &str = "overlay://notice";
/// Margem (px lógicos) entre o overlay e a borda da área de trabalho.
const MARGIN: f64 = 16.0;

#[derive(Clone, Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct OverlayConfig {
    pub hotkey: String,
    pub position: String,
    pub items: Vec<String>,
    pub use_rtss: bool,
    pub rtss_running: bool,
}

impl Default for OverlayConfig {
    fn default() -> Self {
        Self {
            hotkey: "Shift+F10".into(),
            position: "top-left".into(),
            items: vec!["fps".into(), "frametime".into(), "cpu".into(), "gpu".into(), "temps".into()],
            use_rtss: false,
            rtss_running: false,
        }
    }
}

#[derive(Default)]
pub struct OverlayState {
    config: Mutex<Option<OverlayConfig>>,
    /// Atalho registrado, já interpretado: "shift+f10" e "Shift+F10" são o mesmo atalho e não
    /// podem ser registrados duas vezes.
    registered: Mutex<Option<Shortcut>>,
    active: AtomicBool,
    rtss_in_use: AtomicBool,
    tray_item: Mutex<Option<MenuItem<Wry>>>,
}

fn lock<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

impl OverlayState {
    pub fn config(&self) -> OverlayConfig {
        lock(&self.config).clone().unwrap_or_default()
    }
    pub fn is_active(&self) -> bool {
        self.active.load(Ordering::SeqCst)
    }
    pub fn set_tray_item(&self, item: MenuItem<Wry>) {
        *lock(&self.tray_item) = Some(item);
    }
}

/// Prepara a janela (cliques atravessam o overlay) e registra o atalho padrão.
pub fn init(app: &AppHandle) {
    if let Some(win) = app.get_webview_window(LABEL) {
        let _ = win.set_ignore_cursor_events(true);
    }
    let default = OverlayConfig::default();
    let _ = register_hotkey(app, &default.hotkey);
}

fn register_hotkey(app: &AppHandle, hotkey: &str) -> Result<(), String> {
    let shortcut: Shortcut = hotkey
        .parse()
        .map_err(|e| format!("O atalho \"{hotkey}\" é inválido ({e})."))?;
    let state = app.state::<OverlayState>();
    let mut registered = lock(&state.registered);
    if registered.as_ref() == Some(&shortcut) {
        return Ok(());
    }
    let gs = app.global_shortcut();
    let result = gs.on_shortcut(shortcut, |app, _shortcut, event| {
        if event.state() == ShortcutState::Pressed {
            toggle(app);
        }
    });
    match result {
        Ok(()) => {
            if let Some(old) = registered.take() {
                let _ = gs.unregister(old);
            }
            *registered = Some(shortcut);
            Ok(())
        }
        // O atalho anterior continua valendo.
        Err(e) => Err(format!(
            "Não foi possível registrar o atalho \"{hotkey}\": ele já está em uso por outro programa ({e})."
        )),
    }
}

/// Alterna o overlay (atalho global e menu da bandeja).
pub fn toggle(app: &AppHandle) {
    let active = app.state::<OverlayState>().is_active();
    set_active(app, !active);
}

pub fn set_active(app: &AppHandle, active: bool) {
    let state = app.state::<OverlayState>();
    state.active.store(active, Ordering::SeqCst);
    let cfg = state.config();
    let sidecar = app.state::<Sidecar>();
    let window = app.get_webview_window(LABEL);

    if active {
        let _ = sidecar.send_internal("games.start", json!({}));
        let use_rtss = cfg.use_rtss && cfg.rtss_running;
        state.rtss_in_use.store(use_rtss, Ordering::SeqCst);
        if use_rtss {
            let _ = sidecar.send_internal("rtss.setEnabled", json!({ "enabled": true }));
            if let Some(w) = &window {
                hide_window(w);
            }
        } else if let Some(w) = &window {
            position_window(w, &cfg.position);
            show_without_focus(w);
        }
    } else {
        if let Some(w) = &window {
            hide_window(w);
        }
        if state.rtss_in_use.swap(false, Ordering::SeqCst) {
            let _ = sidecar.send_internal("rtss.setEnabled", json!({ "enabled": false }));
        }
    }

    if let Some(item) = lock(&state.tray_item).as_ref() {
        let _ = item.set_text(if active { "Ocultar overlay" } else { "Mostrar overlay" });
    }
    let _ = app.emit(EVENT_STATE, json!({ "active": active }));
}

/// Reaplica o overlay ativo depois que o serviço reiniciou (a captura e o OSD do RTSS se perdem).
pub fn reapply(app: &AppHandle) {
    if app.state::<OverlayState>().is_active() {
        set_active(app, true);
    }
}

/// `rtss.setEnabled(true)` falhou (RTSS fechou, não instalado ou sem slot): usa a janela própria.
pub fn rtss_failed(app: &AppHandle, message: &str) {
    let state = app.state::<OverlayState>();
    if !state.rtss_in_use.swap(false, Ordering::SeqCst) || !state.is_active() {
        return;
    }
    if let Some(w) = app.get_webview_window(LABEL) {
        position_window(&w, &state.config().position);
        show_without_focus(&w);
    }
    let text = if message.is_empty() {
        "O RTSS não respondeu; o Zeno está usando a própria janela de overlay.".to_string()
    } else {
        format!("{message} O Zeno está usando a própria janela de overlay.")
    };
    let _ = app.emit_to(crate::MAIN_LABEL, EVENT_NOTICE, json!({ "message": text }));
}

/// Desliga o OSD do RTSS se estiver em uso (ao sair). Retorna se pediu ao serviço.
pub fn release_rtss(app: &AppHandle) -> bool {
    let state = app.state::<OverlayState>();
    state.rtss_in_use.swap(false, Ordering::SeqCst)
        && app
            .state::<Sidecar>()
            .send_internal("rtss.setEnabled", json!({ "enabled": false }))
            .is_ok()
}

/// Posiciona a janela no canto configurado da área de trabalho do monitor principal.
fn position_window<R: Runtime>(win: &WebviewWindow<R>, position: &str) {
    let Ok(Some(monitor)) = win.primary_monitor() else { return };
    let Ok(size) = win.outer_size() else { return };
    let area = monitor.work_area();
    let margin = (MARGIN * monitor.scale_factor()).round() as i32;
    let (w, h) = (size.width as i32, size.height as i32);
    let (ax, ay) = (area.position.x, area.position.y);
    let (aw, ah) = (area.size.width as i32, area.size.height as i32);
    let x = if position.ends_with("right") { ax + aw - w - margin } else { ax + margin };
    let y = if position.starts_with("bottom") { ay + ah - h - margin } else { ay + margin };
    let _ = win.set_position(PhysicalPosition::new(x, y));
}

/// Mostra o overlay sem roubar o foco do jogo (SW_SHOWNOACTIVATE + topmost).
#[cfg(windows)]
fn show_without_focus<R: Runtime>(win: &WebviewWindow<R>) {
    use windows::Win32::UI::WindowsAndMessaging::{
        SetWindowPos, ShowWindow, HWND_TOPMOST, SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOSIZE, SW_SHOWNOACTIVATE,
    };
    let _ = win.set_ignore_cursor_events(true);
    match win.hwnd() {
        Ok(hwnd) => unsafe {
            let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            let _ = SetWindowPos(hwnd, Some(HWND_TOPMOST), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        },
        Err(_) => {
            let _ = win.show();
        }
    }
}

#[cfg(not(windows))]
fn show_without_focus<R: Runtime>(win: &WebviewWindow<R>) {
    let _ = win.set_ignore_cursor_events(true);
    let _ = win.show();
}

/// Esconde o overlay. No Windows usa `ShowWindow(SW_HIDE)` direto: a janela foi mostrada por
/// `ShowWindow` (sem passar pelo tao), então o `hide()` do Tauri achava que ela já estava oculta
/// e não fazia nada — o overlay ficava na tela.
#[cfg(windows)]
fn hide_window<R: Runtime>(win: &WebviewWindow<R>) {
    use windows::Win32::UI::WindowsAndMessaging::{ShowWindow, SW_HIDE};
    match win.hwnd() {
        Ok(hwnd) => unsafe {
            let _ = ShowWindow(hwnd, SW_HIDE);
        },
        Err(_) => {
            let _ = win.hide();
        }
    }
}

#[cfg(not(windows))]
fn hide_window<R: Runtime>(win: &WebviewWindow<R>) {
    let _ = win.hide();
}

#[tauri::command]
pub fn overlay_configure(app: AppHandle, config: OverlayConfig) -> Result<(), String> {
    let hotkey_result = register_hotkey(&app, config.hotkey.trim());
    let state = app.state::<OverlayState>();
    let previous = lock(&state.config).replace(config.clone());
    let _ = app.emit_to(LABEL, EVENT_CONFIG, &config);
    if state.is_active() && previous.as_ref() != Some(&config) {
        // Reaplica (posição, RTSS x janela própria) com a nova configuração.
        set_active(&app, true);
    }
    hotkey_result
}

#[tauri::command]
pub fn overlay_get_config(app: AppHandle) -> OverlayConfig {
    app.state::<OverlayState>().config()
}

#[tauri::command]
pub fn overlay_set_active(app: AppHandle, active: bool) {
    set_active(&app, active);
}

#[tauri::command]
pub fn overlay_is_active(app: AppHandle) -> bool {
    app.state::<OverlayState>().is_active()
}
