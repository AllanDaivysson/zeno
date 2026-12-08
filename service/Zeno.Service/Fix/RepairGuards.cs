using System.Diagnostics;
using System.Management;
using Zeno.Service.Hardware;
using Zeno.Service.Protocol;

namespace Zeno.Service.Fix;

/// <summary>
/// Um reparo do Windows por vez (SFC, DISM, CHKDSK): dois ao mesmo tempo disputam o repositório de componentes
/// e o disco, e um pode invalidar o resultado do outro. Também recusa se o Windows já está rodando um deles.
/// </summary>
public static class RepairSlot
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly string[] RepairProcesses = ["sfc", "dism", "chkdsk"];

    /// <summary>Permite trocar a detecção nos testes.</summary>
    internal static Func<IReadOnlyList<string>> RunningRepairs { get; set; } = () =>
        RepairProcesses.Where(n => Process.GetProcessesByName(n).Length > 0).ToList();

    public static async Task<IDisposable> EnterAsync(string what, CancellationToken ct)
    {
        if (!await Gate.WaitAsync(0, ct).ConfigureAwait(false))
            throw new ServiceException("busy", $"Já há um reparo do Windows em andamento pelo Zeno. {what} não foi iniciado; espere terminar.");
        var running = RunningRepairs();
        if (running.Count > 0)
        {
            Gate.Release();
            throw new ServiceException("busy", $"O Windows já está rodando {string.Join(", ", running).ToUpperInvariant()}. {what} não foi iniciado para não interferir; espere terminar.");
        }
        return new Releaser();
    }

    private sealed class Releaser : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) Gate.Release();
        }
    }
}

/// <summary>Configuração de IP/DNS fixa de um adaptador (o reset da pilha TCP/IP volta tudo para DHCP).</summary>
public sealed record StaticNetConfig(string Adapter, string[] Addresses, string[] Masks, string[] Gateways, string[] Dns, bool DhcpEnabled);

public static class NetConfigSnapshot
{
    /// <summary>Adaptadores ativos com IP fixo ou DNS fixo. Falha na leitura → lista vazia (e log), nunca exceção.</summary>
    public static List<StaticNetConfig> CaptureStatic()
    {
        var list = new List<StaticNetConfig>();
        try
        {
            foreach (var o in SystemInfoProvider.Query("SELECT Description, DHCPEnabled, IPAddress, IPSubnet, DefaultIPGateway, DNSServerSearchOrder FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE"))
            {
                using (o)
                {
                    static string[] A(object? v) => v as string[] ?? [];
                    var cfg = new StaticNetConfig(o["Description"] as string ?? "?", A(o["IPAddress"]), A(o["IPSubnet"]), A(o["DefaultIPGateway"]),
                        A(o["DNSServerSearchOrder"]), o["DHCPEnabled"] is true);
                    list.Add(cfg);
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Log.Warn("Não foi possível ler a configuração de rede antes do reset: " + ex.GetType().Name);
        }
        return list.Where(IsStatic).ToList();
    }

    /// <summary>IP fixo, ou DNS escolhido à mão com DHCP (DNS diferente do gateway não é prova; só IP fixo conta como certo).</summary>
    internal static bool IsStatic(StaticNetConfig c) => !c.DhcpEnabled;

    /// <summary>Texto para a pessoa refazer a configuração depois do reset.</summary>
    public static string Describe(IReadOnlyList<StaticNetConfig> cfgs)
    {
        if (cfgs.Count == 0) return "";
        var lines = cfgs.Select(c =>
            $"- {c.Adapter}: IP {string.Join(", ", c.Addresses)} / máscara {string.Join(", ", c.Masks)}; gateway {(c.Gateways.Length > 0 ? string.Join(", ", c.Gateways) : "nenhum")}; DNS {(c.Dns.Length > 0 ? string.Join(", ", c.Dns) : "automático")}");
        return "ATENÇÃO: este PC usava IP fixo, que o reset volta para automático (DHCP). Se a rede não voltar depois de reiniciar, configure de novo:\n"
               + string.Join("\n", lines);
    }
}
