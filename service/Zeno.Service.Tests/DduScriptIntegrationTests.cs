using System.Diagnostics;
using Zeno.Service.Gpu;

namespace Zeno.Service.Tests;

/// <summary>
/// Executa o script REAL do DDU no cmd.exe. bcdedit, shutdown e o DDU são substitutos que só registram a chamada
/// (a pasta "System32" do script aponta para uma pasta temporária): nada no Windows é alterado.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DduScriptIntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zeno-ddu-it-" + Guid.NewGuid().ToString("N"));
    private readonly string _sys;
    private readonly string _ddu;
    private readonly string _work;
    private readonly string _calls;

    public DduScriptIntegrationTests()
    {
        _sys = Directory.CreateDirectory(Path.Combine(_dir, "sys")).FullName;
        _ddu = Directory.CreateDirectory(Path.Combine(_dir, "DDU tool")).FullName;
        _work = Directory.CreateDirectory(Path.Combine(_dir, "work")).FullName;
        _calls = Path.Combine(_dir, "calls.txt");
        File.Copy(StubExe.Path, Path.Combine(_sys, "bcdedit.exe"));
        File.Copy(StubExe.Path, Path.Combine(_sys, "shutdown.exe"));
        File.Copy(StubExe.Path, Path.Combine(_ddu, "Display Driver Uninstaller.exe"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Marker => Path.Combine(_work, "ran.txt");

    private (int Exit, string[] Calls, string? Marker) Run(Dictionary<string, string>? rc = null, string? markerPath = null)
    {
        var script = Path.Combine(_work, "zeno-ddu.cmd");
        File.WriteAllText(script, DduScript.Build(new DduScript.Options(Path.Combine(_ddu, "Display Driver Uninstaller.exe"),
            new[] { "-silent", "-cleanamd" }, markerPath ?? Marker, Path.Combine(_work, "ddu-run.log"), _sys)));
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true,
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add(script);
        psi.Environment["ZENO_STUB_LOG"] = _calls;
        foreach (var (k, v) in rc ?? new()) psi.Environment["ZENO_STUB_RC_" + k] = v;
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();   // "pause" lê EOF e segue
        p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(60_000), "o script não terminou");
        var calls = File.Exists(_calls) ? File.ReadAllLines(_calls) : Array.Empty<string>();
        var m = File.Exists(markerPath ?? Marker) ? File.ReadAllText(markerPath ?? Marker) : null;
        return (p.ExitCode, calls, m);
    }

    [Fact]
    public void Sucesso_sai_do_modo_seguro_antes_roda_o_DDU_e_reinicia_normal()
    {
        var r = Run();
        Assert.Equal(new[]
        {
            "bcdedit /deletevalue {current} safeboot",
            $"shutdown /r /t {DduScript.WatchdogSeconds} /c Zeno: reinicio de seguranca caso a limpeza trave",
            "Display_Driver_Uninstaller -silent -cleanamd",
            "shutdown /a",
            "shutdown /r /t 5 /c Zeno: limpeza do driver concluida, reiniciando",
        }, r.Calls);
        Assert.Equal(0, DduScript.ParseRanMarker(r.Marker!));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(255)]
    public void Codigo_de_saida_do_DDU_chega_intacto_ao_marcador(int code)
    {
        // Regressão: "echo rc=1> x" virava redirecionamento do handle 1 e o código se perdia.
        var r = Run(new() { ["Display_Driver_Uninstaller"] = code.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        Assert.Equal(code, DduScript.ParseRanMarker(r.Marker!));
        Assert.Contains("shutdown /a", r.Calls);
    }

    [Fact]
    public void Falha_ao_tirar_o_safeboot_nao_roda_DDU_nem_reinicia_e_deixa_marcador()
    {
        var r = Run(new() { ["bcdedit"] = "1" });
        Assert.Equal(20, r.Exit);
        Assert.Equal(new[] { "bcdedit /deletevalue {current} safeboot" }, r.Calls);
        Assert.True(DduScript.IsSafeBootFailedMarker(r.Marker!));
    }

    [Fact]
    public void Sem_conseguir_gravar_o_marcador_nao_roda_DDU_e_volta_ao_Windows_normal()
    {
        var r = Run(markerPath: Path.Combine(_dir, "nao-existe", "ran.txt"));
        Assert.Equal(21, r.Exit);
        Assert.DoesNotContain(r.Calls, c => c.StartsWith("Display_Driver_Uninstaller", StringComparison.Ordinal));
        Assert.Equal("shutdown /r /t 5 /c Zeno: limpeza cancelada, voltando ao Windows normal", r.Calls[^1]);
    }

    [Fact]
    public void Log_do_script_registra_inicio_e_codigo()
    {
        Run(new() { ["Display_Driver_Uninstaller"] = "4" });
        var log = File.ReadAllText(Path.Combine(_work, "ddu-run.log"));
        Assert.Contains("inicio da limpeza", log);
        Assert.Contains("DDU terminou com codigo 4", log);
    }
}
