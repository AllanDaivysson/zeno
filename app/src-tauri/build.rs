//! Build script: embute o manifest do Windows.
//!
//! A interface roda sem administrador (`asInvoker`) em debug e release. Sensores, PresentMon e
//! diagnósticos vêm do monitor elevado (tarefa agendada criada pelo instalador); operações que
//! alteram o Windows abrem o auxiliar com UAC. Ver docs/ARQUITETURA-PRIVILEGIOS.md.
//! O manifest mantém a dependência do Common-Controls v6 que o Tauri usa.

fn main() {
    let manifest = include_str!("windows-app-manifest.xml");
    println!("cargo:rerun-if-changed=windows-app-manifest.xml");
    let windows = tauri_build::WindowsAttributes::new().app_manifest(manifest);
    // Gera permissões `allow-<comando>` para os comandos do app; cada janela só recebe as suas
    // (ver capabilities/main.json e capabilities/overlay.json).
    let commands = tauri_build::AppManifest::new().commands(&[
        "svc_send",
        "svc_status",
        "open_url",
        "overlay_configure",
        "overlay_get_config",
        "overlay_set_active",
        "overlay_is_active",
        "set_autostart",
        "get_autostart",
    ]);
    tauri_build::try_build(
        tauri_build::Attributes::new()
            .windows_attributes(windows)
            .app_manifest(commands),
    )
    .expect("falha ao executar o build script do Tauri");
}
