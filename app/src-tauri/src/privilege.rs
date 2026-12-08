//! Arquitetura híbrida de privilégios (docs/ARQUITETURA-PRIVILEGIOS.md).
//!
//! - A interface roda sem administrador.
//! - Leitura (sensores, FPS, varreduras) vem do monitor elevado, iniciado pela tarefa agendada
//!   `\Zeno\Monitor-<SID>` e acessado pelo pipe `\\.\pipe\Zeno.Monitor.<SID>`. Ele recusa tudo que
//!   altera o Windows.
//! - Cada operação que altera o Windows (`PRIVILEGED_METHODS`) abre um auxiliar
//!   `zeno-service.exe --mode op` com UAC. O auxiliar mostra uma confirmação nativa e só então
//!   executa; a saída volta por um pipe que ele cria e que só este processo pode abrir.

#[cfg(windows)]
use std::io::{BufRead, BufReader};
use std::path::PathBuf;

use serde_json::{json, Value};
use tauri::{AppHandle, Emitter, Manager};

/// Métodos que só o auxiliar elevado executa. Espelho de `MethodPolicy.Privileged` no serviço
/// (`service/Zeno.Service/Protocol/MethodPolicy.cs`); um teste do serviço confere que batem.
pub const PRIVILEGED_METHODS: &[&str] = &[
    "drivers.install",
    "gpu.installVersion",
    "gpu.ddu.prepare",
    "gpu.ddu.run",
    "system.restart",
    "health.memtest.schedule",
    "gamemode.apply",
    "gamemode.revert",
    "startup.setEnabled",
    "net.dns.set",
    "actions.undo",
    "fix.approve",
    "app.installMonitor",
];

/// Tamanho máximo da requisição codificada na linha de comando do auxiliar (o serviço recusa acima de 24000).
const MAX_REQUEST_B64: usize = 24_000;

pub fn is_privileged(method: &str) -> bool {
    PRIVILEGED_METHODS.contains(&method)
}

/// Método de uma linha JSON-RPC (None se não for um objeto com `method` texto).
pub fn method_of(line: &str) -> Option<String> {
    let v: Value = serde_json::from_str(line).ok()?;
    v.get("method")?.as_str().map(str::to_string)
}

/// Base64 URL-safe sem padding (o serviço aceita os dois alfabetos).
pub fn base64url(bytes: &[u8]) -> String {
    const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    let mut out = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let b = [chunk[0], *chunk.get(1).unwrap_or(&0), *chunk.get(2).unwrap_or(&0)];
        let n = (u32::from(b[0]) << 16) | (u32::from(b[1]) << 8) | u32::from(b[2]);
        let chars = chunk.len() + 1;
        for i in 0..chars {
            out.push(ALPHABET[((n >> (18 - 6 * i)) & 63) as usize] as char);
        }
    }
    out
}

/// Argumentos do auxiliar. Nenhum valor tem espaço ou aspas (base64url, nome fixo, número).
pub fn op_arguments(request_b64: &str, pipe: &str, client_pid: u32) -> String {
    format!("--mode op --request {request_b64} --out-pipe {pipe} --client-pid {client_pid}")
}

pub fn monitor_pipe_path(sid: &str) -> String {
    format!(r"\\.\pipe\Zeno.Monitor.{sid}")
}

pub fn monitor_task_name(sid: &str) -> String {
    format!(r"\Zeno\Monitor-{sid}")
}

/// `zeno-service.exe` na mesma pasta do app (instalado ou `target/<perfil>` no desenvolvimento).
pub fn service_exe() -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    Some(exe.parent()?.join("zeno-service.exe"))
}

/// Compara caminhos de executável sem diferenciar maiúsculas (Windows).
pub fn same_path(a: &std::path::Path, b: &std::path::Path) -> bool {
    let strip = |p: &std::path::Path| {
        let s = p.to_string_lossy().to_string();
        s.strip_prefix(r"\\?\").map(str::to_string).unwrap_or(s).to_lowercase()
    };
    strip(a) == strip(b)
}

/// Resposta de erro no formato do serviço, entregue ao frontend como se viesse dele.
pub fn error_reply(id: &Value, code: &str, message: &str) -> Value {
    json!({ "id": id, "error": { "code": code, "message": message } })
}

fn emit_error(app: &AppHandle, id: &Value, code: &str, message: &str) {
    let _ = app.emit(crate::sidecar::EVENT_MESSAGE, error_reply(id, code, message));
}

#[cfg(windows)]
mod win {
    use std::path::PathBuf;

    use windows::core::{PCWSTR, PWSTR};
    use windows::Win32::Foundation::{CloseHandle, LocalFree, HANDLE, HLOCAL};
    use windows::Win32::Security::Authorization::ConvertSidToStringSidW;
    use windows::Win32::Security::Cryptography::{BCryptGenRandom, BCRYPT_USE_SYSTEM_PREFERRED_RNG};
    use windows::Win32::Security::{GetTokenInformation, TokenElevation, TokenUser, TOKEN_ELEVATION, TOKEN_QUERY, TOKEN_USER};
    use windows::Win32::System::Threading::{
        GetCurrentProcess, OpenProcess, OpenProcessToken, QueryFullProcessImageNameW, PROCESS_NAME_WIN32,
        PROCESS_QUERY_LIMITED_INFORMATION,
    };

    struct Handle(HANDLE);
    impl Drop for Handle {
        fn drop(&mut self) {
            unsafe {
                let _ = CloseHandle(self.0);
            }
        }
    }

    fn token() -> Option<Handle> {
        let mut h = HANDLE::default();
        unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut h).ok()? };
        Some(Handle(h))
    }

    pub fn is_elevated() -> bool {
        let Some(t) = token() else { return false };
        let mut e = TOKEN_ELEVATION::default();
        let mut len = 0u32;
        let ok = unsafe {
            GetTokenInformation(
                t.0,
                TokenElevation,
                Some(&mut e as *mut _ as *mut _),
                std::mem::size_of::<TOKEN_ELEVATION>() as u32,
                &mut len,
            )
        };
        ok.is_ok() && e.TokenIsElevated != 0
    }

    pub fn user_sid() -> Option<String> {
        let t = token()?;
        let mut len = 0u32;
        unsafe {
            let _ = GetTokenInformation(t.0, TokenUser, None, 0, &mut len);
        }
        if len == 0 {
            return None;
        }
        let mut buf = vec![0u64; (len as usize).div_ceil(8)];
        unsafe { GetTokenInformation(t.0, TokenUser, Some(buf.as_mut_ptr() as *mut _), len, &mut len).ok()? };
        let user = unsafe { &*(buf.as_ptr() as *const TOKEN_USER) };
        let mut s = PWSTR::null();
        unsafe { ConvertSidToStringSidW(user.User.Sid, &mut s).ok()? };
        let text = unsafe { s.to_string().ok() };
        unsafe {
            let _ = LocalFree(Some(HLOCAL(s.0 as *mut _)));
        }
        text
    }

    /// 32 dígitos hexadecimais aleatórios (gerador do sistema).
    pub fn random_hex() -> Option<String> {
        let mut b = [0u8; 16];
        let st = unsafe { BCryptGenRandom(None, &mut b, BCRYPT_USE_SYSTEM_PREFERRED_RNG) };
        st.is_ok().then(|| b.iter().map(|x| format!("{x:02x}")).collect())
    }

    pub fn image_path(pid: u32) -> Option<PathBuf> {
        let h = Handle(unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid).ok()? });
        let mut buf = [0u16; 1024];
        let mut len = buf.len() as u32;
        unsafe { QueryFullProcessImageNameW(h.0, PROCESS_NAME_WIN32, PWSTR(buf.as_mut_ptr()), &mut len).ok()? };
        Some(PathBuf::from(String::from_utf16_lossy(&buf[..len as usize])))
    }

    pub fn wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    pub fn pcwstr(v: &[u16]) -> PCWSTR {
        PCWSTR(v.as_ptr())
    }
}

#[cfg(windows)]
pub use win::{image_path, is_elevated, user_sid};

#[cfg(not(windows))]
pub fn is_elevated() -> bool {
    false
}
#[cfg(not(windows))]
pub fn user_sid() -> Option<String> {
    None
}
#[cfg(not(windows))]
pub fn image_path(_pid: u32) -> Option<PathBuf> {
    None
}

/// Processo do servidor de um pipe aberto (para conferir que é o executável esperado).
#[cfg(windows)]
pub fn pipe_server_pid(handle: std::os::windows::io::RawHandle) -> Option<u32> {
    use windows::Win32::Foundation::HANDLE;
    use windows::Win32::System::Pipes::GetNamedPipeServerProcessId;
    let mut pid = 0u32;
    unsafe { GetNamedPipeServerProcessId(HANDLE(handle), &mut pid).ok()? };
    Some(pid)
}

/// Executa uma requisição privilegiada num auxiliar elevado, numa thread própria. A resposta
/// (e os eventos de progresso) chegam ao frontend pelo evento `svc://message`, com o id original.
pub fn run_operation(app: &AppHandle, line: String) {
    let app = app.clone();
    std::thread::Builder::new()
        .name("zeno-op".into())
        .spawn(move || {
            let parsed: Value = serde_json::from_str(&line).unwrap_or(Value::Null);
            let id = parsed.get("id").cloned().unwrap_or(Value::Null);
            let method = parsed.get("method").and_then(Value::as_str).unwrap_or("").to_string();
            match run_operation_blocking(&app, &line, &id) {
                Ok(true) => after_success(&app, &method, &parsed),
                Ok(false) => {}
                Err((code, message)) => {
                    crate::sidecar::log(&app, &format!("auxiliar {method}: {code}: {message}"));
                    emit_error(&app, &id, code, &message);
                }
            }
        })
        .ok();
}

/// Depois de uma operação concluída: a correção com IA continua no monitor; o monitor recém-instalado é conectado.
fn after_success(app: &AppHandle, method: &str, request: &Value) {
    let sidecar = app.state::<crate::sidecar::Sidecar>();
    match method {
        "fix.approve" => {
            if let Some(run_id) = request.pointer("/params/runId").and_then(Value::as_str) {
                let _ = sidecar.send_internal("fix.resume", json!({ "runId": run_id }));
            }
        }
        "app.installMonitor" => crate::sidecar::reconnect(app),
        _ => {}
    }
}

/// Ok(true) = o auxiliar respondeu com sucesso; Ok(false) = respondeu com erro (já repassado).
#[cfg(windows)]
fn run_operation_blocking(app: &AppHandle, line: &str, id: &Value) -> Result<bool, (&'static str, String)> {
    use std::time::{Duration, Instant};
    use windows::Win32::Foundation::{CloseHandle, ERROR_CANCELLED, WAIT_OBJECT_0};
    use windows::Win32::System::Threading::{GetExitCodeProcess, GetProcessId, WaitForSingleObject};
    use windows::Win32::UI::Shell::{ShellExecuteExW, SEE_MASK_NOASYNC, SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW};
    use windows::Win32::UI::WindowsAndMessaging::SW_HIDE;

    let exe = service_exe()
        .filter(|p| p.is_file())
        .ok_or(("op_failed", "zeno-service.exe não foi encontrado na pasta do Zeno.".to_string()))?;
    let request = base64url(line.trim().as_bytes());
    if request.len() > MAX_REQUEST_B64 {
        return Err(("invalid_params", "Requisição grande demais para o auxiliar.".into()));
    }
    let pipe = format!("Zeno.Op.{}", win::random_hex().ok_or(("op_failed", "Falha ao gerar o canal.".to_string()))?);
    let args = op_arguments(&request, &pipe, std::process::id());

    let verb = win::wide("runas");
    let file = win::wide(&exe.to_string_lossy());
    let params = win::wide(&args);
    let mut info = SHELLEXECUTEINFOW {
        cbSize: std::mem::size_of::<SHELLEXECUTEINFOW>() as u32,
        fMask: SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC,
        lpVerb: win::pcwstr(&verb),
        lpFile: win::pcwstr(&file),
        lpParameters: win::pcwstr(&params),
        nShow: SW_HIDE.0,
        ..Default::default()
    };
    if let Err(e) = unsafe { ShellExecuteExW(&mut info) } {
        return Err(if e.code() == ERROR_CANCELLED.to_hresult() {
            ("consent_denied", "Permissão de administrador negada no Windows (UAC). Nada foi alterado.".into())
        } else {
            ("op_failed", format!("Não foi possível abrir o auxiliar de administrador: {e}"))
        });
    }
    let process = info.hProcess;
    struct Close(windows::Win32::Foundation::HANDLE);
    impl Drop for Close {
        fn drop(&mut self) {
            unsafe {
                let _ = CloseHandle(self.0);
            }
        }
    }
    let _guard = Close(process);
    let helper_pid = unsafe { GetProcessId(process) };
    let exited = || unsafe { WaitForSingleObject(process, 0) } == WAIT_OBJECT_0;
    let exit_code = || {
        let mut code = 0u32;
        unsafe {
            let _ = WaitForSingleObject(process, 5_000);
            let _ = GetExitCodeProcess(process, &mut code);
        }
        code
    };

    // O auxiliar cria o pipe logo ao iniciar; a confirmação nativa vem depois da conexão.
    let path = format!(r"\\.\pipe\{pipe}");
    let start = Instant::now();
    let file = loop {
        match std::fs::OpenOptions::new().read(true).open(&path) {
            Ok(f) => break f,
            Err(_) if exited() => {
                return Err(("op_failed", format!("O auxiliar de administrador encerrou sem executar (código {}).", exit_code())));
            }
            Err(_) if start.elapsed() > Duration::from_secs(60) => {
                return Err(("op_failed", "O auxiliar de administrador não respondeu.".into()));
            }
            Err(_) => std::thread::sleep(Duration::from_millis(100)),
        }
    };
    {
        use std::os::windows::io::AsRawHandle;
        if pipe_server_pid(file.as_raw_handle()) != Some(helper_pid) {
            return Err(("op_failed", "O canal do auxiliar não pertence ao processo aberto com UAC; operação ignorada.".into()));
        }
    }

    let mut outcome: Option<bool> = None;
    for raw in BufReader::new(file).lines() {
        let Ok(text) = raw else { break };
        let text = text.trim();
        if text.is_empty() {
            continue;
        }
        if let Ok(msg) = serde_json::from_str::<Value>(text) {
            if msg.get("id") == Some(id) {
                outcome = Some(msg.get("error").is_none());
            }
        }
        crate::sidecar::handle_line(app, text);
    }
    match outcome {
        Some(ok) => Ok(ok),
        None => Err(("op_failed", format!("O auxiliar de administrador terminou sem responder (código {}).", exit_code()))),
    }
}

#[cfg(not(windows))]
fn run_operation_blocking(_app: &AppHandle, _line: &str, _id: &Value) -> Result<bool, (&'static str, String)> {
    Err(("op_failed", "Disponível só no Windows.".into()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn base64url_bate_com_o_padrao() {
        assert_eq!(base64url(b""), "");
        assert_eq!(base64url(b"f"), "Zg");
        assert_eq!(base64url(b"fo"), "Zm8");
        assert_eq!(base64url(b"foo"), "Zm9v");
        assert_eq!(base64url(b"foobar"), "Zm9vYmFy");
        assert_eq!(base64url(&[0xfb, 0xff, 0xfe]), "-__-");
        assert_eq!(base64url("ação".as_bytes()), "YcOnw6Nv");
    }

    #[test]
    fn argumentos_do_auxiliar_nao_tem_espaco_nos_valores() {
        let req = base64url(br#"{"id":1,"method":"net.dns.set","params":{"provider":"a b \" --mode full"}}"#);
        let args = op_arguments(&req, "Zeno.Op.0123456789abcdef0123456789abcdef", 42);
        let parts: Vec<&str> = args.split(' ').collect();
        assert_eq!(
            parts,
            vec!["--mode", "op", "--request", req.as_str(), "--out-pipe", "Zeno.Op.0123456789abcdef0123456789abcdef", "--client-pid", "42"]
        );
    }

    #[test]
    fn classifica_metodos() {
        assert!(is_privileged("gpu.ddu.run"));
        assert!(is_privileged("fix.approve"));
        assert!(!is_privileged("fix.reject"));
        assert!(!is_privileged("sensors.snapshot"));
        assert!(!is_privileged("settings.set"));
        assert_eq!(method_of(r#"{"id":1,"method":"net.dns.set"}"#).as_deref(), Some("net.dns.set"));
        assert_eq!(method_of("lixo"), None);
        assert_eq!(method_of(r#"{"method":5}"#), None);
    }

    #[test]
    fn nomes_do_monitor() {
        let sid = "S-1-5-21-1-2-3-1001";
        assert_eq!(monitor_pipe_path(sid), r"\\.\pipe\Zeno.Monitor.S-1-5-21-1-2-3-1001");
        assert_eq!(monitor_task_name(sid), r"\Zeno\Monitor-S-1-5-21-1-2-3-1001");
    }

    #[test]
    fn compara_caminhos_sem_caixa_e_sem_prefixo() {
        assert!(same_path(
            std::path::Path::new(r"\\?\C:\Program Files\Zeno\zeno-service.exe"),
            std::path::Path::new(r"c:\program files\zeno\ZENO-SERVICE.EXE")
        ));
        assert!(!same_path(
            std::path::Path::new(r"C:\Temp\zeno-service.exe"),
            std::path::Path::new(r"C:\Program Files\Zeno\zeno-service.exe")
        ));
    }

    #[test]
    fn erro_tem_formato_do_servico() {
        let e = error_reply(&json!(7), "consent_denied", "x");
        assert_eq!(e["id"], 7);
        assert_eq!(e["error"]["code"], "consent_denied");
    }

    #[cfg(windows)]
    #[test]
    fn sid_e_elevacao_do_processo_atual() {
        let sid = user_sid().expect("sid");
        assert!(sid.starts_with("S-1-"), "{sid}");
        let _ = is_elevated();
        let hex = win::random_hex().unwrap();
        assert_eq!(hex.len(), 32);
        assert_ne!(hex, win::random_hex().unwrap());
    }
}
