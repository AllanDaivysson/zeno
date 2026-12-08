using Zeno.Service.Gpu;

namespace Zeno.Service.Tests;

public class DduRecoveryTests
{
    private static string Script() => DduScript.Build(new DduScript.Options(
        @"C:\Zeno\DDU\Display Driver Uninstaller.exe", new[] { "-silent", "-cleanamd" },
        @"C:\Zeno\ddu\ran.txt", @"C:\Zeno\ddu\ddu-run.log", @"C:\Windows\System32"));

    [Fact]
    public void Script_aborta_se_nao_conseguir_preparar_boot_normal_e_registrar_inicio()
    {
        var s = Script();
        int clear = s.IndexOf("/deletevalue {current} safeboot", StringComparison.Ordinal);
        int clearGuard = s.IndexOf("if errorlevel 1", clear, StringComparison.Ordinal);
        int started = s.IndexOf("echo started", StringComparison.Ordinal);
        int markerGuard = s.IndexOf("if not exist", started, StringComparison.Ordinal);
        int ddu = s.IndexOf("Display Driver Uninstaller.exe", StringComparison.Ordinal);
        int exitCode = s.IndexOf("set ZENO_RC=%errorlevel%", StringComparison.Ordinal);
        int reboot = s.LastIndexOf("shutdown.exe", StringComparison.Ordinal);
        Assert.True(clear >= 0 && clear < clearGuard && clearGuard < started && started < markerGuard
                    && markerGuard < ddu && ddu < exitCode && exitCode < reboot);
    }

    [Fact]
    public void Marcador_started_nao_e_confundido_com_sucesso()
    {
        Assert.True(DduScript.IsStartedMarker("started\r\n"));
        Assert.Null(DduScript.ParseRanMarker("started"));
        Assert.False(DduScript.IsStartedMarker("rc=0"));
        Assert.Equal(0, DduScript.ParseRanMarker("rc=0"));
    }

    [Fact]
    public void Safeboot_e_detectado_com_cabecalhos_localizados()
    {
        Assert.True(GpuDriverService.SafeBootListed("Windows Boot Loader\nidentifier {current}\nsafeboot Minimal"));
        Assert.True(GpuDriverService.SafeBootListed("Windows-Startladeprogramm\nBezeichner {current}\nsafeboot Minimal"));
        Assert.False(GpuDriverService.SafeBootListed("Carregador de Inicialização do Windows\nidentificador {current}\nsafebootalternateshell No"));
    }
}
