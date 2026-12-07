using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Zeno.Service.Drivers;

/// <summary>Pacote de fabricante oferecido via winget (IDs verificados com "winget search"/"winget show").</summary>
public sealed record VendorPackage(string Vendor, string PackageId, string Name, string? Source);

/// <summary>Execução do winget (CLI) e interpretação dos códigos de retorno documentados (returnCodes.md).</summary>
public static class Winget
{
    /// <summary>
    /// Pacotes por fabricante de GPU. Verificados em 12/2026:
    /// - NVIDIA App: só existe na fonte msstore (ID XP8CLZL93F5Z4P).
    /// - Intel Driver &amp; Support Assistant: Intel.IntelDriverAndSupportAssistant (fonte winget).
    /// - AMD Software: Adrenalin Edition NÃO está no winget (só existe "AMD Software: Cloud Edition", para VMs Azure).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, VendorPackage> GpuVendorPackages = new Dictionary<string, VendorPackage>
    {
        ["nvidia"] = new("nvidia", "XP8CLZL93F5Z4P", "NVIDIA App", "msstore"),
        ["intel"] = new("intel", "Intel.IntelDriverAndSupportAssistant", "Intel Driver & Support Assistant", "winget"),
    };

    public const int NoApplicationsFound = unchecked((int)0x8A150014);
    public const int UpdateNotApplicable = unchecked((int)0x8A15002B);
    public const int PackageAlreadyInstalled = unchecked((int)0x8A150061);
    public const int RebootRequiredToFinish = unchecked((int)0x8A150109);
    public const int RebootRequiredForInstall = unchecked((int)0x8A15010A);
    public const int RebootInitiated = unchecked((int)0x8A15010B);
    public const int PackageInUse = unchecked((int)0x8A150101);
    public const int InstallInProgress = unchecked((int)0x8A150102);
    public const int CancelledByUser = unchecked((int)0x8A15010C);
    public const int DownloadFailed = unchecked((int)0x8A150008);
    public const int NoNetwork = unchecked((int)0x8A150107);
    public const int AlreadyInstalled = unchecked((int)0x8A15010D);
    public const int Downgrade = unchecked((int)0x8A15010E);
    public const int MsStoreBlocked = unchecked((int)0x8A15001B);
    public const int MsStoreAppBlocked = unchecked((int)0x8A15001C);
    public const int MsStoreInstallFailed = unchecked((int)0x8A15001E);
    public const int BlockedByPolicy = unchecked((int)0x8A15010F);

    /// <summary>Código sintético para tempo limite (fora do intervalo 0x8A15xxxx do winget e do -1 que um instalador pode devolver).</summary>
    public const int TimedOut = int.MinValue;

    public sealed record Result(int ExitCode, string Output);

    public static async Task<Result?> RunAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("winget.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new Win32Exception("winget não iniciou");
        }
        catch (Win32Exception ex)
        {
            Log.Warn("winget indisponível: " + ex.Message);
            return null;
        }

        using (proc)
        {
            var stdout = proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    Log.Warn("Não foi possível encerrar o winget: " + ex.Message);
                }
                // As leituras do stdout/stderr terminam com o processo; observa-as para não gerar exceções não observadas.
                _ = stdout.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                _ = stderr.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                if (ct.IsCancellationRequested) throw;
                return new Result(TimedOut, "Tempo limite excedido.");
            }
            string output = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false));
            return new Result(proc.ExitCode, output);
        }
    }

    public static async Task<bool?> IsInstalledAsync(VendorPackage pkg, CancellationToken ct)
    {
        var args = new List<string> { "list", "--id", pkg.PackageId, "-e", "--accept-source-agreements", "--disable-interactivity" };
        var r = await RunAsync(args, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (r == null) return null;
        if (r.ExitCode == 0) return true;
        if (r.ExitCode == NoApplicationsFound) return false;
        return null;
    }

    public static List<string> InstallArgs(VendorPackage pkg)
    {
        var args = new List<string> { "install", "--id", pkg.PackageId, "-e", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity" };
        if (pkg.Source != null)
        {
            args.Add("--source");
            args.Add(pkg.Source);
        }
        return args;
    }

    /// <summary>Converte o código de saída do winget em (ok, reinício necessário, mensagem pt-BR).</summary>
    public static (bool Ok, bool Reboot, string Message) Interpret(int exitCode, string name) => exitCode switch
    {
        0 => (true, false, $"{name} instalado com sucesso."),
        RebootRequiredToFinish => (true, true, $"{name} instalado. Reinicie o computador para concluir."),
        RebootInitiated => (true, true, $"{name} instalado; o instalador está reiniciando o computador."),
        RebootRequiredForInstall => (false, true, $"Reinicie o computador e tente instalar {name} novamente."),
        PackageAlreadyInstalled or AlreadyInstalled or UpdateNotApplicable => (true, false, $"{name} já está instalado e atualizado."),
        Downgrade => (true, false, $"Uma versão mais nova de {name} já está instalada."),
        PackageInUse => (false, false, $"Feche {name} e tente novamente."),
        InstallInProgress => (false, false, "Outra instalação está em andamento. Aguarde e tente novamente."),
        CancelledByUser => (false, false, "Instalação cancelada."),
        DownloadFailed => (false, false, $"Falha ao baixar {name}. Verifique sua conexão com a internet."),
        NoNetwork => (false, false, "Sem conexão com a internet."),
        MsStoreBlocked or MsStoreAppBlocked => (false, false, "A Microsoft Store está bloqueada por política neste PC."),
        MsStoreInstallFailed => (false, false, $"A Microsoft Store não conseguiu instalar {name}. Tente pela própria Store."),
        BlockedByPolicy => (false, false, "A instalação foi bloqueada por política da organização."),
        TimedOut => (false, false, $"A instalação de {name} excedeu o tempo limite."),
        _ => (false, false, $"Falha ao instalar {name} (winget retornou 0x{exitCode:X8})."),
    };
}
