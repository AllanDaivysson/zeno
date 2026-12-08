using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Management;
using Zeno.Service.Data;
using Zeno.Service.Protocol;
using Zeno.Service.Util;

namespace Zeno.Service.Health;

public sealed record DiskHealth(
    string Model, string Type, string? HealthStatus, double? TempC, double? WearPct, double? PowerOnHours,
    long? ReadErrors, long? WriteErrors, long? MediaErrors, long? UnsafeShutdowns, double? AvailableSparePct,
    string? Source, string Assessment, double? SizeGb);

public sealed record MemtestResults(string? LastRun, bool? Passed, string Message);

/// <summary>Saúde dos discos (Storage WMI: MSFT_PhysicalDisk + MSFT_StorageReliabilityCounter) e teste de memória do Windows.</summary>
public sealed class HealthService
{
    private const string StorageNs = @"root\Microsoft\Windows\Storage";
    private readonly ActionLog _actions;

    public HealthService(ActionLog actions)
    {
        _actions = actions;
        // Desfazer = tirar o agendamento único do Gerenciador de Inicialização (antes do reinício).
        _actions.RegisterUndo("health.memtest.schedule", async (_, ct) =>
        {
            await UnscheduleMemtestAsync(ct).ConfigureAwait(false);
            return "Teste de memória desagendado.";
        });
    }

    private static T? Get<T>(ManagementBaseObject o, string prop) where T : struct
    {
        try
        {
            var v = o[prop];
            if (v == null) return null;
            return (T)Convert.ChangeType(v, typeof(T), CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is ManagementException or InvalidCastException or FormatException or OverflowException)
        {
            return null;
        }
    }

    private static string Str(ManagementBaseObject o, string prop)
    {
        try
        {
            return o[prop]?.ToString()?.Trim() ?? "";
        }
        catch (ManagementException)
        {
            return "";
        }
    }

    public List<DiskHealth> Disks()
    {
        var list = new List<DiskHealth>();
        var scope = new ManagementScope(@"\\.\" + StorageNs);
        try
        {
            scope.Connect();
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException)
        {
            throw new ServiceException("wmi_unavailable", "Não foi possível ler a saúde dos discos (WMI de armazenamento indisponível): " + ex.Message);
        }
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_PhysicalDisk"));
        foreach (ManagementObject disk in searcher.Get())
        {
            using (disk)
            {
                var model = Str(disk, "FriendlyName");
                if (model.Length == 0) model = Str(disk, "Model");
                var bus = Get<ushort>(disk, "BusType");
                var media = Get<ushort>(disk, "MediaType");
                string type = bus == 17 ? "NVMe" : media switch { 4 => "SSD", 3 => "HDD", _ => "Desconhecido" };
                string? status = Get<ushort>(disk, "HealthStatus") switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => null };
                double? sizeGb = Get<ulong>(disk, "Size") is { } sz ? Math.Round(sz / 1e9, 0) : null;

                double? temp = null, wear = null, hours = null;
                long? rErr = null, wErr = null;
                ManagementObject? rc = null;
                try
                {
                    // Associação MSFT_PhysicalDisk → MSFT_StorageReliabilityCounter (pode exigir administrador).
                    foreach (ManagementObject r in disk.GetRelated("MSFT_StorageReliabilityCounter"))
                    {
                        rc = r;
                        break;
                    }
                }
                catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException)
                {
                    Log.Warn("ReliabilityCounter: " + ex.Message);
                }
                if (rc != null)
                {
                    using (rc)
                    {
                        temp = Get<ushort>(rc, "Temperature") is { } t and > 0 ? t : null;
                        wear = Get<ushort>(rc, "Wear") is { } w ? w : null;
                        hours = Get<uint>(rc, "PowerOnHours") is { } h ? h : null;
                        rErr = Get<ulong>(rc, "ReadErrorsUncorrected") is { } re ? (long)re : null;
                        wErr = Get<ulong>(rc, "WriteErrorsUncorrected") is { } we ? (long)we : null;
                    }
                }
                // MSFT_StorageReliabilityCounter não expõe erros de mídia, desligamentos inseguros nem reserva NVMe:
                // esses ficam null (sem dados inventados).
                var d = new DiskHealth(model, type, status, temp, wear, hours, rErr, wErr, null, null, null,
                    rc != null ? "Windows (MSFT_StorageReliabilityCounter)" : "Windows (MSFT_PhysicalDisk)", "", sizeGb);
                list.Add(d with { Assessment = Assess(d) });
            }
        }
        return list;
    }

    internal static string Assess(DiskHealth d)
    {
        var parts = new List<string>();
        if (d.WearPct is { } w) parts.Add($"desgaste {w:0}%");
        long errs = (d.ReadErrors ?? 0) + (d.WriteErrors ?? 0) + (d.MediaErrors ?? 0);
        bool anyCounter = d.ReadErrors != null || d.WriteErrors != null || d.MediaErrors != null;
        if (anyCounter) parts.Add(errs == 0 ? "sem erros de leitura/escrita" : $"{errs} erro(s) não corrigido(s)");
        if (d.TempC is { } t) parts.Add($"{t:0} °C");
        string verdict = d.HealthStatus switch
        {
            "Unhealthy" => "o Windows marcou este disco como com defeito: faça backup já e planeje a troca",
            "Warning" => "o Windows emitiu um alerta para este disco: faça backup e acompanhe",
            _ when errs > 0 => "há erros registrados: faça backup e acompanhe",
            _ when d.WearPct >= 90 => "vida útil quase no fim: faça backup e planeje a troca",
            _ when d.WearPct >= 70 => "desgaste alto: acompanhe",
            "Healthy" => "saudável",
            _ => "sem dados suficientes para avaliar",
        };
        var head = parts.Count > 0 ? char.ToUpper(parts[0][0]) + string.Join(", ", parts)[1..] : "Sem contadores de confiabilidade";
        return $"{head}: {verdict}.";
    }

    // ------------------------------------------------------------------ teste de memória

    /// <summary>Agenda o Diagnóstico de Memória do Windows só para o próximo boot (bcdedit /bootsequence {memdiag}).</summary>
    public async Task<object> ScheduleMemtestAsync(bool restartNow, string origin, CancellationToken ct)
    {
        if (!Native.IsAdministrator()) throw new ServiceException("not_admin", "Agendar o teste de memória exige o Zeno rodando como administrador.");
        var bcd = Proc.SystemExe("bcdedit.exe");
        return await _actions.RunAsync<object>(origin, "health.memtest.schedule", "Agendar teste de memória no próximo boot", new { restartNow }, new { bootsequence = "{memdiag}" }, async () =>
        {
            await Proc.RunCheckedAsync(bcd, ["/bootsequence", "{memdiag}"], TimeSpan.FromSeconds(30), ct, "Agendar o teste de memória").ConfigureAwait(false);
            if (restartNow) await Gpu.GpuDriverService.RestartAsync(10, ct).ConfigureAwait(false);
            return new
            {
                ok = true,
                message = restartNow
                    ? "O PC vai reiniciar em 10 segundos e o teste de memória começa sozinho (leva de 10 a 30 minutos)."
                    : "Teste de memória agendado para a próxima vez que o PC reiniciar (leva de 10 a 30 minutos).",
            };
        }, _ => restartNow ? "Agendado; reiniciando." : "Agendado para o próximo reinício.").ConfigureAwait(false);
    }

    /// <summary>Remove o boot único no teste de memória (bcdedit /deletevalue {bootmgr} bootsequence). Sem agendamento, não faz nada.</summary>
    public async Task UnscheduleMemtestAsync(CancellationToken ct)
    {
        if (!Native.IsAdministrator()) throw new ServiceException("not_admin", "Desagendar o teste de memória exige o Zeno rodando como administrador.");
        // Código != 0 quando não havia agendamento: não é erro.
        await Proc.RunAsync(Proc.SystemExe("bcdedit.exe"), ["/deletevalue", "{bootmgr}", "bootsequence"], TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Último resultado no log System, provedor Microsoft-Windows-MemoryDiagnostics-Results:
    /// 1201 = nenhum erro; 1202 = erros de hardware detectados; 1101/1102 = registros da execução (texto detalhado).
    /// </summary>
    public MemtestResults MemtestResults()
    {
        try
        {
            var q = new EventLogQuery("System", PathType.LogName,
                "*[System[Provider[@Name='Microsoft-Windows-MemoryDiagnostics-Results']]]") { ReverseDirection = true };
            using var reader = new EventLogReader(q);
            EventRecord? rec;
            while ((rec = reader.ReadEvent()) != null)
            {
                using (rec)
                {
                    var when = rec.TimeCreated is { } t ? Iso.Utc(t.ToUniversalTime()) : null;
                    string? desc = null;
                    try
                    {
                        desc = rec.FormatDescription();
                    }
                    catch (EventLogException)
                    {
                    }
                    switch (rec.Id)
                    {
                        case 1201:
                            return new MemtestResults(when, true, "O Diagnóstico de Memória do Windows não encontrou erros.");
                        case 1202:
                            return new MemtestResults(when, false, "O Diagnóstico de Memória do Windows encontrou erros de hardware na RAM. Teste um pente por vez para achar o defeituoso.");
                        case 1101 or 1102:
                            if (desc != null && desc.Contains("erro", StringComparison.OrdinalIgnoreCase) && !desc.Contains("nenhum erro", StringComparison.OrdinalIgnoreCase)
                                && !desc.Contains("no errors", StringComparison.OrdinalIgnoreCase))
                                return new MemtestResults(when, false, desc.Trim());
                            if (desc != null) return new MemtestResults(when, rec.Id == 1101 ? true : null, desc.Trim());
                            break;
                    }
                }
            }
            return new MemtestResults(null, null, "O teste de memória do Windows ainda não foi executado neste PC.");
        }
        catch (EventLogException ex)
        {
            throw new ServiceException("eventlog_unavailable", "Não foi possível ler o log do Windows: " + ex.Message);
        }
    }
}
