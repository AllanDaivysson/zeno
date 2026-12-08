//! "Iniciar com o Windows".
//!
//! A interface roda sem administrador (o monitor elevado tem tarefa própria, criada pelo
//! instalador), então o início automático é a entrada `Zeno` em `HKCU\...\Run`.
//!
//! Legado: versões que exigiam administrador usavam uma tarefa agendada `Zeno` com "executar com
//! privilégios mais altos". O instalador migra essa tarefa para a chave `Run`; se ela ainda
//! existir, continua valendo como "ligado" e desligar tenta removê-la.
//!
//! Formato da tarefa legada:
//! A tarefa é criada com `schtasks /Create /XML` para poder desligar o limite de 72h de execução
//! e as restrições de bateria que o `/SC ONLOGON` simples manteria; equivale a
//! `schtasks /Create /TN "Zeno" /TR "\"<exe>\" --minimized" /SC ONLOGON /RL HIGHEST /F`.

use std::path::Path;
use std::process::{Command, Output};

const TASK_NAME: &str = "Zeno";

fn schtasks(args: &[&str]) -> std::io::Result<Output> {
    let mut cmd = Command::new("schtasks.exe");
    cmd.args(args);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        cmd.creation_flags(CREATE_NO_WINDOW);
    }
    cmd.output()
}

fn xml_escape(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&apos;")
}

/// XML da tarefa: dispara no logon do usuário atual, nível mais alto, sem limite de tempo.
pub fn task_xml(exe: &Path, user: &str) -> String {
    format!(
        r#"<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Inicia o Zeno minimizado na bandeja ao entrar no Windows.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{user}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{user}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>"{exe}"</Command>
      <Arguments>--minimized</Arguments>
    </Exec>
  </Actions>
</Task>
"#,
        user = xml_escape(user),
        exe = xml_escape(&exe.to_string_lossy()),
    )
}

fn current_user() -> String {
    let user = std::env::var("USERNAME").unwrap_or_default();
    match std::env::var("USERDOMAIN") {
        Ok(domain) if !domain.is_empty() => format!("{domain}\\{user}"),
        _ => user,
    }
}

fn output_message(out: &Output) -> String {
    let text = String::from_utf8_lossy(&out.stderr).trim().to_string();
    if text.is_empty() {
        String::from_utf8_lossy(&out.stdout).trim().to_string()
    } else {
        text
    }
}

fn create_task() -> Result<(), String> {
    let exe = std::env::current_exe().map_err(|e| format!("Não foi possível localizar o executável: {e}"))?;
    let xml = task_xml(&exe, &current_user());
    let path = std::env::temp_dir().join(format!("zeno-task-{}.xml", std::process::id()));
    // schtasks espera o XML em UTF-16 LE com BOM.
    let mut bytes = vec![0xFF, 0xFE];
    for unit in xml.encode_utf16() {
        bytes.extend_from_slice(&unit.to_le_bytes());
    }
    std::fs::write(&path, bytes).map_err(|e| format!("Falha ao preparar a tarefa agendada: {e}"))?;
    let path_str = path.to_string_lossy().to_string();
    let result = schtasks(&["/Create", "/TN", TASK_NAME, "/XML", &path_str, "/F"]);
    let _ = std::fs::remove_file(&path);
    let out = result.map_err(|e| format!("Falha ao executar o schtasks: {e}"))?;
    if out.status.success() {
        Ok(())
    } else {
        Err(format!("O Windows recusou criar a tarefa agendada: {}", output_message(&out)))
    }
}

fn delete_task() -> Result<(), String> {
    if !task_exists() {
        return Ok(());
    }
    let out = schtasks(&["/Delete", "/TN", TASK_NAME, "/F"]).map_err(|e| format!("Falha ao executar o schtasks: {e}"))?;
    if out.status.success() {
        Ok(())
    } else {
        Err(format!("O Windows recusou remover a tarefa agendada: {}", output_message(&out)))
    }
}

fn task_exists() -> bool {
    schtasks(&["/Query", "/TN", TASK_NAME])
        .map(|o| o.status.success())
        .unwrap_or(false)
}

const RUN_KEY: &str = r"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
const RUN_VALUE: &str = "Zeno";

fn reg(args: &[&str]) -> std::io::Result<Output> {
    let mut cmd = Command::new("reg.exe");
    cmd.args(args);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(0x0800_0000);
    }
    cmd.output()
}

/// Valor gravado em `Run`: o executável entre aspas e `--minimized`.
pub fn run_command(exe: &Path) -> String {
    format!("\"{}\" --minimized", exe.to_string_lossy())
}

fn run_value_exists() -> bool {
    reg(&["query", RUN_KEY, "/v", RUN_VALUE]).map(|o| o.status.success()).unwrap_or(false)
}

fn set_run_value() -> Result<(), String> {
    let exe = std::env::current_exe().map_err(|e| format!("Não foi possível localizar o executável: {e}"))?;
    let out = reg(&["add", RUN_KEY, "/v", RUN_VALUE, "/t", "REG_SZ", "/d", &run_command(&exe), "/f"])
        .map_err(|e| format!("Falha ao executar o reg: {e}"))?;
    if out.status.success() {
        Ok(())
    } else {
        Err(format!("O Windows recusou gravar o início automático: {}", output_message(&out)))
    }
}

fn delete_run_value() -> Result<(), String> {
    if !run_value_exists() {
        return Ok(());
    }
    let out = reg(&["delete", RUN_KEY, "/v", RUN_VALUE, "/f"]).map_err(|e| format!("Falha ao executar o reg: {e}"))?;
    if out.status.success() {
        Ok(())
    } else {
        Err(format!("O Windows recusou remover o início automático: {}", output_message(&out)))
    }
}

fn autostart_enabled() -> bool {
    run_value_exists() || task_exists()
}

#[tauri::command]
pub async fn set_autostart(enabled: bool) -> Result<bool, String> {
    tauri::async_runtime::spawn_blocking(move || {
        if enabled {
            if crate::privilege::is_elevated() {
                // Interface aberta como administrador (legado): a tarefa evita o UAC a cada logon.
                create_task()?;
            } else if !task_exists() {
                set_run_value()?;
            }
        } else {
            delete_run_value()?;
            if task_exists() {
                delete_task().map_err(|e| {
                    format!("{e} A tarefa antiga \"Zeno\" foi criada como administrador; reinstalar o Zeno a converte automaticamente.")
                })?;
            }
        }
        Ok(autostart_enabled())
    })
    .await
    .map_err(|e| e.to_string())?
}

#[tauri::command]
pub async fn get_autostart() -> Result<bool, String> {
    tauri::async_runtime::spawn_blocking(autostart_enabled)
        .await
        .map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn comando_do_run_tem_aspas_e_minimized() {
        assert_eq!(
            run_command(Path::new(r"C:\Program Files\Zeno\zeno.exe")),
            r#""C:\Program Files\Zeno\zeno.exe" --minimized"#
        );
    }

    #[test]
    fn xml_escapa_e_inclui_minimized() {
        let xml = task_xml(Path::new(r"C:\Program Files\Zeno & Cia\zeno.exe"), r"PC\Allan");
        assert!(xml.contains(r#"<Command>"C:\Program Files\Zeno &amp; Cia\zeno.exe"</Command>"#));
        assert!(xml.contains("<Arguments>--minimized</Arguments>"));
        assert!(xml.contains("<RunLevel>HighestAvailable</RunLevel>"));
        assert!(xml.contains(r"<UserId>PC\Allan</UserId>"));
        assert!(xml.contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>"));
    }
}
