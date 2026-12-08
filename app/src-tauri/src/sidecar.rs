//! Supervisão do serviço `zeno-service` (sidecar .NET).
//!
//! - Lê o stdout em JSON Lines e repassa cada mensagem ao frontend no evento `svc://message`.
//! - `svc_send` escreve uma linha no stdin do serviço.
//! - Se o processo morrer, reinicia com backoff exponencial (1s, 2s, 4s... máx. 30s) e emite
//!   `svc://status` com `{ state: "restarting" | "running" | "failed", attempt, message }`.
//! - Eventos `alert` e `crash.new` também viram notificações do Windows aqui no Rust, para que
//!   funcionem mesmo com a janela principal escondida na bandeja. Vários `crash.new` seguidos
//!   (o serviço reporta na inicialização os crashes de kernel desde a última execução) viram uma
//!   única notificação agrupada.
//! - Requisições internas (ids >= `INTERNAL_ID_BASE`, ex.: `rtss.setEnabled` do overlay) têm a
//!   resposta tratada aqui e não são repassadas ao frontend.
//!
//! Transporte (ver `privilege.rs`):
//! - interface elevada (legado): filho stdio com todos os métodos (`mode: "full"`);
//! - interface comum com o monitor instalado: named pipe do monitor elevado (`mode: "monitor"`);
//! - interface comum sem o monitor: filho stdio sem elevação em `--mode monitor` (`mode: "limited"`;
//!   sensores que exigem administrador ficam indisponíveis até concluir a configuração).
//!
//! Contrato de inicialização do serviço:
//!   `zeno-service.exe --presentmon "<caminho absoluto do PresentMon.exe>"`
//!   e a variável de ambiente `ZENO_PRESENTMON=<mesmo caminho>`.
//!   Ambos só são passados se o arquivo existir no diretório de recursos do app.

use std::collections::HashMap;
use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Mutex;
use std::time::{Duration, Instant};

use serde::Serialize;
use serde_json::Value;
use tauri::async_runtime::Receiver;
use tauri::path::BaseDirectory;
use tauri::{AppHandle, Emitter, Manager};
use tauri_plugin_notification::NotificationExt;
use tauri_plugin_shell::process::{CommandChild, CommandEvent};
use tauri_plugin_shell::ShellExt;

pub const EVENT_MESSAGE: &str = "svc://message";
pub const EVENT_STATUS: &str = "svc://status";
const SIDECAR_NAME: &str = "zeno-service";
const PRESENTMON_RESOURCE: &str = "resources/PresentMon.exe";
/// Após este número de reinícios seguidos sem estabilizar, o estado passa a `failed`
/// (o supervisor continua tentando a cada 30s).
const FAILED_AFTER_ATTEMPTS: u32 = 5;
/// Tempo rodando sem cair para considerar o serviço estável e zerar o backoff.
const STABLE_AFTER: Duration = Duration::from_secs(60);
/// Ids de requisições originadas no próprio Rust (ex.: iniciar captura ao mostrar o overlay).
/// Ficam numa faixa alta para não colidir com os ids incrementais do frontend; as respostas
/// chegam ao frontend, que ignora ids desconhecidos.
const INTERNAL_ID_BASE: u64 = 1_000_000_000;
/// Janela para juntar vários `crash.new` numa notificação só.
const CRASH_BATCH_WINDOW: Duration = Duration::from_secs(3);

#[derive(Clone, Serialize, Debug, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct SvcStatus {
    pub state: &'static str,
    pub attempt: u32,
    pub message: Option<String>,
    /// Cresce a cada mudança: o frontend descarta estados mais antigos que o último visto
    /// (a resposta de `svc_status` pode chegar depois de um evento `svc://status` mais novo).
    pub seq: u64,
    /// "full" | "monitor" | "limited" (ver o topo do arquivo).
    pub mode: &'static str,
}

/// Canal com o serviço: processo filho (stdio) ou pipe do monitor (linhas para a tarefa de escrita).
enum Transport {
    Child(CommandChild),
    Pipe(tokio::sync::mpsc::UnboundedSender<String>),
}

/// Requisição interna aguardando resposta: método e parâmetros enviados.
type InternalRequest = (String, Value);

pub struct Sidecar {
    transport: Mutex<Option<Transport>>,
    status: Mutex<SvcStatus>,
    shutting_down: AtomicBool,
    internal_id: AtomicU64,
    internal_pending: Mutex<HashMap<u64, InternalRequest>>,
    crash_batch: Mutex<Vec<(String, String)>>,
    log: Mutex<Option<File>>,
}

impl Default for Sidecar {
    fn default() -> Self {
        Self {
            transport: Mutex::new(None),
            status: Mutex::new(SvcStatus {
                state: "restarting",
                attempt: 0,
                message: Some("Iniciando o serviço…".into()),
                seq: 0,
                mode: "full",
            }),
            shutting_down: AtomicBool::new(false),
            internal_id: AtomicU64::new(INTERNAL_ID_BASE),
            internal_pending: Mutex::new(HashMap::new()),
            crash_batch: Mutex::new(Vec::new()),
            log: Mutex::new(None),
        }
    }
}

impl Sidecar {
    pub fn status(&self) -> SvcStatus {
        lock(&self.status).clone()
    }

    /// Modo atual do transporte ("full" | "monitor" | "limited").
    pub fn mode(&self) -> &'static str {
        lock(&self.status).mode
    }

    /// Escreve uma linha JSON no serviço (stdin do filho ou pipe do monitor).
    pub fn send_line(&self, json: &str) -> Result<(), String> {
        let mut guard = lock(&self.transport);
        let transport = guard
            .as_mut()
            .ok_or_else(|| "O serviço do Zeno não está em execução no momento.".to_string())?;
        let mut line = json.trim_end().replace(['\r', '\n'], " ");
        line.push('\n');
        match transport {
            Transport::Child(child) => child
                .write(line.as_bytes())
                .map_err(|e| format!("Falha ao enviar comando ao serviço: {e}")),
            Transport::Pipe(tx) => tx
                .send(line)
                .map_err(|_| "A conexão com o monitor do Zeno foi encerrada.".to_string()),
        }
    }

    /// Envia uma requisição originada no Rust; a resposta é tratada em `handle_internal_response`.
    pub fn send_internal(&self, method: &str, params: Value) -> Result<(), String> {
        let id = self.internal_id.fetch_add(1, Ordering::Relaxed);
        let msg = serde_json::json!({ "id": id, "method": method, "params": params });
        lock(&self.internal_pending).insert(id, (method.to_string(), params));
        let result = self.send_line(&msg.to_string());
        if result.is_err() {
            lock(&self.internal_pending).remove(&id);
        }
        result
    }

    fn write_log(&self, text: &str) {
        let profile = std::env::var("USERPROFILE").ok();
        let text = redact_user_profile(text, profile.as_deref());
        let mut guard = lock(&self.log);
        if guard.is_none() {
            *guard = open_log_file();
        }
        if let Some(file) = guard.as_mut() {
            let _ = writeln!(file, "{text}");
        }
        #[cfg(debug_assertions)]
        eprintln!("[zeno-service] {text}");
    }
}

fn lock<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// `%LOCALAPPDATA%\Zeno\logs\service-stderr.log` (truncado ao passar de 5 MB).
fn open_log_file() -> Option<File> {
    let base = std::env::var_os("LOCALAPPDATA")?;
    let dir = PathBuf::from(base).join("Zeno").join("logs");
    fs::create_dir_all(&dir).ok()?;
    let path = dir.join("service-stderr.log");
    sanitize_legacy_log(&path);
    let too_big = fs::metadata(&path).map(|m| m.len() > 5 * 1024 * 1024).unwrap_or(false);
    OpenOptions::new()
        .create(true)
        .append(!too_big)
        .write(true)
        .truncate(too_big)
        .open(path)
        .ok()
}

fn redact_user_profile(text: &str, profile: Option<&str>) -> String {
    match profile.filter(|p| p.len() >= 4) {
        Some(profile) => text.replace(profile, "%USERPROFILE%"),
        None => text.to_string(),
    }
}

/// Rewrites the legacy sidecar log before opening it for append. On failure, leaves the original intact.
fn sanitize_legacy_log(path: &std::path::Path) {
    let profile = match std::env::var("USERPROFILE") {
        Ok(profile) if profile.len() >= 4 => profile,
        _ => return,
    };
    let content = match fs::read_to_string(path) {
        Ok(content) => content,
        Err(_) => return,
    };
    let redacted = redact_user_profile(&content, Some(&profile));
    if redacted == content {
        return;
    }
    let temp = path.with_extension("log.redacting.tmp");
    if fs::write(&temp, redacted).is_ok() && fs::rename(&temp, path).is_err() {
        let _ = fs::remove_file(&temp);
    }
}

/// Atraso antes da tentativa `attempt` (1-based): 1s, 2s, 4s, 8s, 16s, 30s, 30s...
pub fn backoff(attempt: u32) -> Duration {
    let exp = attempt.saturating_sub(1).min(5);
    Duration::from_secs((1u64 << exp).min(30))
}

/// Caminho absoluto do PresentMon empacotado como recurso, se existir.
pub fn presentmon_path(app: &AppHandle) -> Option<PathBuf> {
    let path = app.path().resolve(PRESENTMON_RESOURCE, BaseDirectory::Resource).ok()?;
    path.is_file().then(|| strip_verbatim(path))
}

/// Remove o prefixo `\\?\` que o resolvedor de caminhos pode devolver no Windows.
fn strip_verbatim(path: PathBuf) -> PathBuf {
    let s = path.to_string_lossy();
    match s.strip_prefix(r"\\?\") {
        Some(rest) if !rest.starts_with("UNC\\") => PathBuf::from(rest),
        _ => path,
    }
}

/// Registra uma linha no log do serviço (usado pelo auxiliar de operações).
pub fn log(app: &AppHandle, text: &str) {
    app.state::<Sidecar>().write_log(text);
}

fn set_status(app: &AppHandle, state: &'static str, attempt: u32, message: Option<String>) {
    let sidecar = app.state::<Sidecar>();
    let status = {
        let mut guard = lock(&sidecar.status);
        *guard = SvcStatus { state, attempt, message, seq: guard.seq + 1, mode: guard.mode };
        guard.clone()
    };
    let _ = app.emit(EVENT_STATUS, status);
}

/// Inicia o supervisor numa thread dedicada.
pub fn start(app: AppHandle) {
    std::thread::Builder::new()
        .name("zeno-sidecar".into())
        .spawn(move || supervise(app))
        .expect("falha ao criar a thread do supervisor do serviço");
}

fn supervise(app: AppHandle) {
    let mut attempt: u32 = 0;
    loop {
        let sidecar = app.state::<Sidecar>();
        if sidecar.shutting_down.load(Ordering::SeqCst) {
            return;
        }
        let started = Instant::now();
        match connect(&app) {
            Ok(conn) => {
                set_status(&app, "running", attempt, limited_message(lock(&sidecar.status).mode));
                if attempt > 0 {
                    // Serviço novo não sabe do overlay ativo: reaplica (captura de FPS / RTSS).
                    crate::overlay::reapply(&app);
                }
                let reason = match conn {
                    Connection::Child(rx) => pump(&app, rx),
                    Connection::Pipe(client) => pump_pipe(&app, client),
                };
                // Soltar o filho fecha o Job Object e leva junto processos órfãos (PresentMon...).
                lock(&sidecar.transport).take();
                lock(&sidecar.internal_pending).clear();
                if sidecar.shutting_down.load(Ordering::SeqCst) {
                    return;
                }
                if started.elapsed() >= STABLE_AFTER {
                    attempt = 0;
                }
                attempt += 1;
                let delay = backoff(attempt);
                sidecar.write_log(&format!("serviço encerrou ({reason}); nova tentativa em {}s", delay.as_secs()));
                let state = if attempt >= FAILED_AFTER_ATTEMPTS { "failed" } else { "restarting" };
                let message = format!(
                    "O serviço parou ({reason}). Reiniciando em {}s…",
                    delay.as_secs()
                );
                set_status(&app, state, attempt, Some(message));
                std::thread::sleep(delay);
            }
            Err(err) => {
                attempt += 1;
                let delay = backoff(attempt);
                sidecar.write_log(&format!("falha ao iniciar o serviço: {err}"));
                set_status(
                    &app,
                    "failed",
                    attempt,
                    Some(format!(
                        "Não foi possível iniciar o serviço: {err}. Nova tentativa em {}s.",
                        delay.as_secs()
                    )),
                );
                std::thread::sleep(delay);
            }
        }
    }
}

enum Connection {
    Child(Receiver<CommandEvent>),
    #[cfg(windows)]
    Pipe(tokio::net::windows::named_pipe::NamedPipeClient),
}

fn limited_message(mode: &str) -> Option<String> {
    (mode == "limited").then(|| {
        "Configuração incompleta: sem o monitor do Zeno, temperaturas e alguns sensores ficam indisponíveis.".to_string()
    })
}

fn set_mode(app: &AppHandle, mode: &'static str) {
    lock(&app.state::<Sidecar>().status).mode = mode;
}

/// Escolhe o transporte: legado elevado, monitor pelo pipe, ou filho limitado sem elevação.
fn connect(app: &AppHandle) -> Result<Connection, String> {
    if crate::privilege::is_elevated() {
        set_mode(app, "full");
        return spawn_child(app, None).map(Connection::Child);
    }
    #[cfg(windows)]
    if let Some(client) = connect_monitor(app) {
        set_mode(app, "monitor");
        return Ok(Connection::Pipe(client));
    }
    set_mode(app, "limited");
    spawn_child(app, Some("monitor")).map(Connection::Child)
}

/// Conecta ao pipe do monitor; se ele não estiver rodando, pede ao Agendador para iniciá-lo.
/// Só aceita um servidor que seja o `zeno-service.exe` da pasta do app.
#[cfg(windows)]
fn connect_monitor(app: &AppHandle) -> Option<tokio::net::windows::named_pipe::NamedPipeClient> {
    use std::os::windows::io::AsRawHandle;
    use tokio::net::windows::named_pipe::ClientOptions;

    let sid = crate::privilege::user_sid()?;
    let path = crate::privilege::monitor_pipe_path(&sid);
    let expected = crate::privilege::service_exe()?;
    let sidecar = app.state::<Sidecar>();
    let open = || tauri::async_runtime::block_on(async { ClientOptions::new().open(&path) });
    let mut client = open().ok();
    if client.is_none() {
        let task = crate::privilege::monitor_task_name(&sid);
        let started = std::process::Command::new("schtasks.exe")
            .args(["/Run", "/TN", &task])
            .creation_flags_no_window()
            .output()
            .map(|o| o.status.success())
            .unwrap_or(false);
        if !started {
            return None;
        }
        let deadline = Instant::now() + Duration::from_secs(15);
        while client.is_none() && Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(250));
            client = open().ok();
        }
    }
    let client = client?;
    let server = crate::privilege::pipe_server_pid(client.as_raw_handle()).and_then(crate::privilege::image_path);
    match server {
        Some(image) if crate::privilege::same_path(&image, &expected) => Some(client),
        _ => {
            sidecar.write_log("pipe do monitor recusado: o servidor não é o zeno-service.exe do Zeno");
            None
        }
    }
}

trait NoWindow {
    fn creation_flags_no_window(&mut self) -> &mut Self;
}

impl NoWindow for std::process::Command {
    fn creation_flags_no_window(&mut self) -> &mut Self {
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            self.creation_flags(0x0800_0000);
        }
        self
    }
}

/// Lê linhas do pipe do monitor até ele fechar; escreve as linhas enviadas por `send_line`.
#[cfg(windows)]
fn pump_pipe(app: &AppHandle, client: tokio::net::windows::named_pipe::NamedPipeClient) -> String {
    use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};

    let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel::<String>();
    *lock(&app.state::<Sidecar>().transport) = Some(Transport::Pipe(tx));
    tauri::async_runtime::block_on(async move {
        let (read, mut write) = tokio::io::split(client);
        let writer = tauri::async_runtime::spawn(async move {
            while let Some(line) = rx.recv().await {
                if write.write_all(line.as_bytes()).await.is_err() {
                    break;
                }
            }
        });
        let mut lines = BufReader::new(read).lines();
        let reason = loop {
            match lines.next_line().await {
                Ok(Some(line)) => {
                    let line = line.trim();
                    if !line.is_empty() {
                        handle_line(app, line);
                    }
                }
                Ok(None) => break "o monitor fechou a conexão".to_string(),
                Err(e) => break format!("erro no pipe do monitor: {e}"),
            }
        };
        writer.abort();
        reason
    })
}

/// Derruba a conexão atual para o supervisor reconectar (ex.: monitor recém-instalado).
pub fn reconnect(app: &AppHandle) {
    let transport = lock(&app.state::<Sidecar>().transport).take();
    if let Some(Transport::Child(child)) = transport {
        let _ = child.kill();
    }
}

fn spawn_child(app: &AppHandle, mode: Option<&str>) -> Result<Receiver<CommandEvent>, String> {
    let mut cmd = app
        .shell()
        .sidecar(SIDECAR_NAME)
        .map_err(|e| e.to_string())?
        .set_raw_out(true)
        // Job Object: matar o serviço também mata os filhos dele (PresentMon, winget...).
        .set_process_group(true)
        .kill_on_drop(true);
    if let Some(mode) = mode {
        cmd = cmd.arg("--mode").arg(mode);
    }
    if let Some(pm) = presentmon_path(app) {
        cmd = cmd
            .arg("--presentmon")
            .arg(pm.as_os_str())
            .env("ZENO_PRESENTMON", pm.as_os_str());
    }
    let (rx, child) = cmd.spawn().map_err(|e| e.to_string())?;
    *lock(&app.state::<Sidecar>().transport) = Some(Transport::Child(child));
    Ok(rx)
}

/// Consome os eventos do processo até ele terminar. Retorna uma descrição do motivo.
fn pump(app: &AppHandle, mut rx: Receiver<CommandEvent>) -> String {
    let sidecar = app.state::<Sidecar>();
    let mut out = LineBuffer::default();
    let mut err = LineBuffer::default();
    while let Some(event) = rx.blocking_recv() {
        match event {
            CommandEvent::Stdout(bytes) => {
                for line in out.push(&bytes) {
                    handle_line(app, &line);
                }
            }
            CommandEvent::Stderr(bytes) => {
                for line in err.push(&bytes) {
                    sidecar.write_log(&line);
                }
            }
            CommandEvent::Error(e) => sidecar.write_log(&format!("erro de E/S: {e}")),
            CommandEvent::Terminated(payload) => {
                if let Some(line) = out.flush() {
                    handle_line(app, &line);
                }
                return match payload.code {
                    Some(code) => format!("código de saída {code}"),
                    None => "encerrado pelo sistema".to_string(),
                };
            }
            _ => {}
        }
    }
    "canal de saída fechado".to_string()
}

pub(crate) fn handle_line(app: &AppHandle, line: &str) {
    match serde_json::from_str::<Value>(line) {
        Ok(msg) => {
            if let Some(id) = msg.get("id").and_then(Value::as_u64).filter(|id| *id >= INTERNAL_ID_BASE) {
                handle_internal_response(app, id, &msg);
                return;
            }
            notify_if_needed(app, &msg);
            let _ = app.emit(EVENT_MESSAGE, msg);
        }
        Err(_) => app
            .state::<Sidecar>()
            .write_log(&format!("linha inválida no stdout: {line}")),
    }
}

/// Resposta de uma requisição interna. Hoje só importa a falha de `rtss.setEnabled(true)`
/// (`rtss_not_installed` | `rtss_not_running` | `rtss_unavailable`): o overlay volta para a
/// janela própria em vez de ficar invisível.
fn handle_internal_response(app: &AppHandle, id: u64, msg: &Value) {
    let sidecar = app.state::<Sidecar>();
    let Some((method, params)) = lock(&sidecar.internal_pending).remove(&id) else { return };
    let Some(error) = msg.get("error") else { return };
    let code = error.get("code").and_then(Value::as_str).unwrap_or("error");
    let message = error.get("message").and_then(Value::as_str).unwrap_or("").to_string();
    sidecar.write_log(&format!("requisição interna {method} falhou: {code} {message}"));
    let enabling = params.get("enabled").and_then(Value::as_bool) == Some(true);
    if method == "rtss.setEnabled" && enabling {
        crate::overlay::rtss_failed(app, &message);
    }
}

/// Divide um fluxo de bytes em linhas UTF-8 (separadas por `\n`, com `\r` opcional).
#[derive(Default)]
pub struct LineBuffer {
    buf: Vec<u8>,
}

impl LineBuffer {
    pub fn push(&mut self, bytes: &[u8]) -> Vec<String> {
        self.buf.extend_from_slice(bytes);
        let mut lines = Vec::new();
        while let Some(pos) = self.buf.iter().position(|b| *b == b'\n') {
            let raw: Vec<u8> = self.buf.drain(..=pos).collect();
            let text = String::from_utf8_lossy(&raw).trim().to_string();
            if !text.is_empty() {
                lines.push(text);
            }
        }
        lines
    }

    pub fn flush(&mut self) -> Option<String> {
        let text = String::from_utf8_lossy(&self.buf).trim().to_string();
        self.buf.clear();
        (!text.is_empty()).then_some(text)
    }
}

/// Texto da notificação para eventos `alert` e `crash.new`; `None` para os demais.
pub fn notification_for(msg: &Value) -> Option<(String, String)> {
    let event = msg.get("event")?.as_str()?;
    let data = msg.get("data")?;
    match event {
        "alert" => {
            let kind = data.get("kind")?.as_str()?;
            let value = data.get("value")?.as_f64()?;
            let limit = data.get("limit")?.as_f64()?;
            let part = match kind {
                "cpuTemp" => "CPU",
                "gpuTemp" => "GPU",
                _ => return None,
            };
            Some((
                format!("Temperatura alta na {part}"),
                format!("A {part} chegou a {value:.0} °C (limite configurado: {limit:.0} °C)."),
            ))
        }
        "crash.new" => {
            let title = data.get("title").and_then(Value::as_str).unwrap_or("Novo problema detectado");
            let summary = data.get("summary").and_then(Value::as_str).unwrap_or("");
            let body = if summary.is_empty() {
                "Abra o Zeno para ver detalhes e como resolver.".to_string()
            } else {
                summary.chars().take(180).collect()
            };
            Some((format!("Zeno: {title}"), body))
        }
        _ => None,
    }
}

/// Junta vários crashes numa notificação: "3 novos problemas detectados" + os primeiros títulos.
pub fn crash_batch_notification(items: &[(String, String)]) -> Option<(String, String)> {
    match items {
        [] => None,
        [single] => Some(single.clone()),
        many => {
            let titles: Vec<&str> = many
                .iter()
                .map(|(t, _)| t.strip_prefix("Zeno: ").unwrap_or(t))
                .take(3)
                .collect();
            let rest = many.len().saturating_sub(titles.len());
            let mut body = titles.join(" · ");
            if rest > 0 {
                body.push_str(&format!(" e mais {rest}"));
            }
            body.push_str(". Abra o Zeno para ver detalhes e como resolver.");
            Some((format!("Zeno: {} novos problemas detectados", many.len()), body))
        }
    }
}

fn show_notification(app: &AppHandle, title: String, body: String) {
    if let Err(e) = app.notification().builder().title(title).body(body).show() {
        app.state::<Sidecar>().write_log(&format!("falha ao mostrar notificação: {e}"));
    }
}

fn notify_if_needed(app: &AppHandle, msg: &Value) {
    let Some((title, body)) = notification_for(msg) else { return };
    if msg.get("event").and_then(Value::as_str) != Some("crash.new") {
        show_notification(app, title, body);
        return;
    }
    // crash.new: o primeiro da rajada agenda a notificação; os seguintes só entram no lote.
    let sidecar = app.state::<Sidecar>();
    let first = {
        let mut batch = lock(&sidecar.crash_batch);
        batch.push((title, body));
        batch.len() == 1
    };
    if first {
        let app = app.clone();
        std::thread::spawn(move || {
            std::thread::sleep(CRASH_BATCH_WINDOW);
            let sidecar = app.state::<Sidecar>();
            let items = std::mem::take(&mut *lock(&sidecar.crash_batch));
            if let Some((title, body)) = crash_batch_notification(&items) {
                show_notification(&app, title, body);
            }
        });
    }
}

/// Encerra o serviço ao sair do app (o Job Object leva junto os processos filhos).
pub fn shutdown(app: &AppHandle) {
    let sidecar = app.state::<Sidecar>();
    sidecar.shutting_down.store(true, Ordering::SeqCst);
    // Libera o slot de OSD do RTSS antes de matar o serviço (senão o texto fica congelado no jogo).
    if crate::overlay::release_rtss(app) {
        std::thread::sleep(Duration::from_millis(400));
    }
    let transport = lock(&sidecar.transport).take();
    if let Some(Transport::Child(child)) = transport {
        let _ = child.kill();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn backoff_dobra_ate_30s() {
        let secs: Vec<u64> = (1..=8).map(|a| backoff(a).as_secs()).collect();
        assert_eq!(secs, vec![1, 2, 4, 8, 16, 30, 30, 30]);
    }

    #[test]
    fn line_buffer_junta_pedacos_e_ignora_cr() {
        let mut lb = LineBuffer::default();
        assert!(lb.push(b"{\"a\":").is_empty());
        assert_eq!(lb.push(b"1}\r\n{\"b\":2}\n\n{\"c\""), vec!["{\"a\":1}", "{\"b\":2}"]);
        assert_eq!(lb.flush(), Some("{\"c\"".to_string()));
        assert_eq!(lb.flush(), None);
    }

    #[test]
    fn mascara_caminho_do_perfil_nos_logs_atuais_e_legados() {
        assert_eq!(
            redact_user_profile("falha em C:\\Users\\Fulano\\Zeno", Some("C:\\Users\\Fulano")),
            "falha em %USERPROFILE%\\Zeno"
        );
    }

    #[test]
    fn notificacoes() {
        let alert = serde_json::json!({"event":"alert","data":{"kind":"gpuTemp","value":88.4,"limit":85}});
        let (t, b) = notification_for(&alert).unwrap();
        assert_eq!(t, "Temperatura alta na GPU");
        assert!(b.contains("88 °C") && b.contains("85 °C"));
        let crash = serde_json::json!({"event":"crash.new","data":{"title":"Tela azul","summary":"x"}});
        assert_eq!(notification_for(&crash).unwrap().0, "Zeno: Tela azul");
        let sensors = serde_json::json!({"event":"sensors","data":{}});
        assert!(notification_for(&sensors).is_none());
        let response = serde_json::json!({"id":1,"result":{}});
        assert!(notification_for(&response).is_none());
    }

    #[test]
    fn crashes_em_rajada_viram_uma_notificacao() {
        let item = |t: &str| (format!("Zeno: {t}"), "resumo".to_string());
        assert_eq!(crash_batch_notification(&[]), None);
        assert_eq!(crash_batch_notification(&[item("A")]), Some(item("A")));
        let (title, body) = crash_batch_notification(&[item("A"), item("B"), item("C"), item("D"), item("E")]).unwrap();
        assert_eq!(title, "Zeno: 5 novos problemas detectados");
        assert!(body.starts_with("A · B · C e mais 2."), "{body}");
    }

    #[test]
    fn remove_prefixo_verbatim() {
        assert_eq!(
            strip_verbatim(PathBuf::from(r"\\?\C:\Program Files\Zeno\resources\PresentMon.exe")),
            PathBuf::from(r"C:\Program Files\Zeno\resources\PresentMon.exe")
        );
    }
}
