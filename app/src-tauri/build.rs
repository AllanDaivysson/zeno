//! Build script: embute o manifest do Windows.
//!
//! Em builds de release o executável pede elevação (`requireAdministrator`), pois os sensores de
//! baixo nível, o Windows Update Agent e o PresentMon (ETW) exigem privilégios de administrador.
//! Em builds de debug (`tauri dev`) o manifest usa `asInvoker`: assim o `cargo run` não falha com
//! ERROR_ELEVATION_REQUIRED (740); para testar com sensores completos em dev, abra o terminal
//! como administrador. Os dois manifests mantêm a dependência do Common-Controls v6 que o Tauri usa.

fn main() {
    let profile = std::env::var("PROFILE").unwrap_or_default();
    let manifest = if profile == "release" {
        include_str!("windows-app-manifest.xml")
    } else {
        include_str!("windows-app-manifest.dev.xml")
    };
    println!("cargo:rerun-if-changed=windows-app-manifest.xml");
    println!("cargo:rerun-if-changed=windows-app-manifest.dev.xml");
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
