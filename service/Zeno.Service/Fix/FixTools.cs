using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Zeno.Service.Crashes;
using Zeno.Service.Data;
using Zeno.Service.Gpu;
using Zeno.Service.Hardware;
using Zeno.Service.Health;
using Zeno.Service.Optimize;
using Zeno.Service.Protocol;
using Zeno.Service.Util;

namespace Zeno.Service.Fix;

/// <summary>Tipo de ferramenta: info (só lê), safe (altera pouco/reversível), risky (precisa de aprovação), manual, finish.</summary>
public enum ToolKind
{
    Info,
    Safe,
    Risky,
    Manual,
    Finish,
}

public sealed record ToolDef(string Name, ToolKind Kind, string Description, string TitlePt, Dictionary<string, object> Properties, bool RequiresReboot = false);

/// <summary>
/// Lista FECHADA de ferramentas que a IA pode pedir. A IA nunca tem shell: cada ferramenta é código do serviço
/// com parâmetros validados. Todas têm o campo "explanation" (uma linha em pt-BR para leigo).
/// </summary>
public sealed class FixTools
{
    public const string ExplanationProp = "explanation";

    private static Dictionary<string, object> P(params (string Name, object Schema)[] props)
    {
        var d = new Dictionary<string, object>();
        foreach (var (n, s) in props) d[n] = s;
        d[ExplanationProp] = new { type = "string", description = "Uma linha em português do Brasil, para leigo, dizendo por que esta ação ajuda." };
        return d;
    }

    private static object Str(string desc) => new { type = "string", description = desc };
    private static object Int(string desc) => new { type = "integer", description = desc };
    private static object Enum(string desc, params string[] values) => new { type = "string", description = desc, @enum = values };
    private static object StrArray(string desc) => new { type = "array", description = desc, items = new { type = "string" } };
    private static object IntArray(string desc) => new { type = "array", description = desc, items = new { type = "integer" } };

    public static readonly IReadOnlyList<ToolDef> All = new List<ToolDef>
    {
        // ---- só leitura
        new("get_system_info", ToolKind.Info, "Hardware e Windows do PC (CPU, GPU e driver, RAM, placa-mãe, discos, plano de energia).", "Ler informações do sistema", P()),
        new("get_crash_details", ToolKind.Info, "Detalhes completos de um evento de crash registrado pelo Zeno.", "Ler detalhes do crash", P(("crash_id", Str("Id do crash.")))),
        new("get_recent_crashes", ToolKind.Info, "Lista resumida dos crashes dos últimos N dias (1 a 90), para ver se o problema se repete.", "Listar crashes recentes", P(("days", Int("Dias (1 a 90)")))),
        new("get_sensor_history", ToolKind.Info, "Histórico de sensores gravado pelo Zeno (mínimo, média, máximo e últimos valores).", "Ler histórico de temperaturas e uso",
            P(("metric", Enum("Métrica", "cpuTemp", "gpuTemp", "cpuLoad", "gpuLoad", "ramLoad")), ("hours", Enum("Período em horas", "1", "6", "24", "168")))),
        new("read_event_log", ToolKind.Info, "Lê eventos do log do Windows (System ou Application), filtrando por ids e janela de tempo. Máximo de 50 eventos.", "Ler o log de eventos do Windows",
            P(("log", Enum("Log", "System", "Application")), ("event_ids", IntArray("Ids de evento (até 20). Lista vazia = todos os níveis Erro/Crítico.")), ("hours_back", Int("Janela em horas (1 a 720)")), ("max_events", Int("Máximo de eventos (1 a 50)")))),
        new("get_disk_health", ToolKind.Info, "Saúde dos discos: status do Windows, desgaste, temperatura, horas ligadas e erros.", "Ler saúde dos discos", P()),
        new("get_driver_list", ToolKind.Info, "Drivers de vídeo, rede, áudio e armazenamento instalados, com versão e data.", "Listar drivers instalados", P()),
        new("list_gpu_driver_versions", ToolKind.Info, "Versões do driver de vídeo disponíveis (guardadas no PC e do fabricante), com ids para instalar.", "Listar versões do driver de vídeo", P()),
        new("list_startup_items", ToolKind.Info, "Programas que abrem com o Windows, com id, local e se estão ativados.", "Listar programas da inicialização", P()),
        new("get_action_history", ToolKind.Info, "Histórico de alterações feitas pelo Zeno (usuário e IA), com ids para desfazer.", "Ler histórico de ações", P()),
        new("get_memory_test_results", ToolKind.Info, "Último resultado do Diagnóstico de Memória do Windows.", "Ler resultado do teste de memória", P()),

        // ---- seguras (rodam sozinhas se o usuário permitir)
        new("run_sfc", ToolKind.Safe, "Executa sfc /scannow (verifica e repara arquivos do Windows; leva até ~15 min).", "Verificar arquivos do Windows (SFC)", P()),
        new("run_dism_restorehealth", ToolKind.Safe, "Executa DISM /Online /Cleanup-Image /RestoreHealth (repara a imagem do Windows; usa a internet; leva até ~20 min).", "Reparar a imagem do Windows (DISM)", P()),
        new("run_chkdsk_scan", ToolKind.Safe, "Executa chkdsk C: /scan (verificação online, sem reiniciar).", "Verificar o disco C: (CHKDSK online)", P()),
        new("clear_temp_files", ToolKind.Safe, "Apaga arquivos temporários com mais de 1 dia (pasta TEMP do usuário e do Windows). Arquivos em uso são pulados.", "Limpar arquivos temporários", P()),
        new("set_power_plan", ToolKind.Safe, "Troca o plano de energia (o anterior fica guardado para desfazer).", "Trocar o plano de energia", P(("plan", Enum("Plano", "balanced", "high", "ultimate")))),

        // ---- arriscadas (sempre pedem aprovação)
        new("rollback_gpu_driver", ToolKind.Risky, "Volta o driver de vídeo para a versão anterior guardada neste PC.", "Voltar o driver de vídeo para a versão anterior", P()),
        new("install_gpu_driver_version", ToolKind.Risky, "Instala uma versão específica do driver de vídeo (id vindo de list_gpu_driver_versions; só ids instaláveis).", "Instalar outra versão do driver de vídeo", P(("version_id", Str("Id da versão.")))),
        new("remove_gpu_driver_ddu", ToolKind.Risky, "Remoção completa do driver de vídeo com DDU: reinicia no Modo Seguro, limpa e volta ao Windows normal. O PC reinicia.", "Remover o driver de vídeo por completo (DDU)",
            P(("afterwards", Enum("O que instalar depois", "none", "installLatest"))), RequiresReboot: true),
        new("schedule_memory_test", ToolKind.Risky, "Agenda o Diagnóstico de Memória do Windows e reinicia o PC (o teste leva 10–30 min). O resultado volta para você depois do boot.", "Testar a memória RAM (reinicia o PC)", P(), RequiresReboot: true),
        new("schedule_chkdsk_repair", ToolKind.Risky, "Marca o disco C: para reparo (chkdsk /f) no próximo boot. Não reinicia sozinho.", "Agendar reparo do disco C: no próximo boot", P()),
        new("disable_startup_item", ToolKind.Risky, "Desativa um programa da inicialização (id vindo de list_startup_items). Não apaga nada.", "Desativar um programa da inicialização", P(("item_id", Str("Id do item.")))),
        new("reset_network_stack", ToolKind.Risky, "Redefine o Winsock e a pilha TCP/IP (netsh winsock reset / netsh int ip reset). Exige reiniciar; sem desfazer.", "Redefinir a pilha de rede", P()),
        new("restart_computer", ToolKind.Risky, "Reinicia o PC em 60 segundos. Depois do boot, você recebe um relatório (teste de memória, chkdsk, limpeza de driver).", "Reiniciar o PC", P(("reason", Str("Motivo do reinício."))), RequiresReboot: true),
        new("undo_action", ToolKind.Risky, "Desfaz uma ação registrada no histórico (id vindo de get_action_history).", "Desfazer uma ação anterior", P(("action_id", Str("Id da ação.")))),

        // ---- pessoa
        new("request_manual_action", ToolKind.Manual,
            "Pede ao usuário uma ação física ou manual (ex.: testar um pente de RAM por vez, reencaixar a placa de vídeo, limpar a poeira, atualizar a BIOS). Pausa até a pessoa responder: done, cant ou skipped + observação.",
            "Ação manual", P(("title", Str("Título curto.")), ("steps", StrArray("Passos numerados, simples.")), ("reason", Str("Por que isso é necessário.")), ("safety", Str("Aviso de segurança (ex.: desligue da tomada antes de abrir o gabinete).")))),
        new("finish", ToolKind.Finish, "Encerra a correção com o resumo final. Chame sempre ao terminar.", "Resumo final",
            P(("summary_markdown", Str("Resumo em Markdown pt-BR: o que foi feito, o que foi encontrado e o resultado.")), ("fixed", new { type = "boolean", description = "true se o problema provavelmente foi resolvido." }), ("next_steps", StrArray("Próximos passos recomendados.")))),
    };

    public static ToolDef? Find(string name) => All.FirstOrDefault(t => t.Name == name);

    /// <summary>JSON Schema estrito (todas as propriedades obrigatórias, sem extras).</summary>
    public static Dictionary<string, JsonElement> Schema(ToolDef t) => new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(t.Properties),
        ["required"] = JsonSerializer.SerializeToElement(t.Properties.Keys.ToArray()),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    // ================================================================== execução

    private readonly CrashService _crashes;
    private readonly SystemInfoProvider _sys;
    private readonly Database _db;
    private readonly HealthService _health;
    private readonly GpuDriverService _gpu;
    private readonly StartupService _startup;
    private readonly ActionLog _actions;

    public FixTools(CrashService crashes, SystemInfoProvider sys, Database db, HealthService health, GpuDriverService gpu, StartupService startup, ActionLog actions)
    {
        _crashes = crashes;
        _sys = sys;
        _db = db;
        _health = health;
        _gpu = gpu;
        _startup = startup;
        _actions = actions;
        _actions.RegisterUndo("fix.set_power_plan", (data, ct) =>
        {
            PowerPlans.SetActive(Guid.Parse(data.GetProperty("previous").GetString()!));
            return Task.FromResult("Plano de energia anterior restaurado.");
        });
    }

    private static string S(JsonElement input, string name) =>
        input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : throw new ToolInputException($"Parâmetro \"{name}\" ausente.");

    private static int I(JsonElement input, string name, int min, int max) =>
        input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? Math.Clamp(i, min, max) : throw new ToolInputException($"Parâmetro \"{name}\" ausente.");

    private static string J(object o) => JsonSerializer.Serialize(o, o.GetType(), new JsonSerializerOptions(Json.Options) { WriteIndented = true });

    private static Encoding Oem => Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);

    /// <summary>Executa a ferramenta. Retorna o texto do tool_result; exceções viram is_error.</summary>
    public async Task<string> ExecuteAsync(string name, JsonElement input, CancellationToken ct)
    {
        switch (name)
        {
            case "get_system_info":
                return J(await _sys.GetAsync().ConfigureAwait(false));

            case "get_crash_details":
            {
                var c = await Task.Run(() => _crashes.Find(S(input, "crash_id")), ct).ConfigureAwait(false) ?? throw new ToolInputException("Crash não encontrado.");
                return J(new { c.Id, c.Time, c.Kind, c.Title, c.Severity, c.Code, c.Module, c.Source, c.Summary, c.Causes, c.Solutions, Raw = Proc.Truncate(c.Raw, 6000) });
            }

            case "get_recent_crashes":
            {
                var list = await Task.Run(() => _crashes.List(I(input, "days", 1, 90)), ct).ConfigureAwait(false);
                return J(list.Take(40).Select(c => new { c.Id, c.Time, c.Kind, c.Title, c.Code, c.Module }));
            }

            case "get_sensor_history":
            {
                var metric = S(input, "metric");
                var hours = int.Parse(S(input, "hours"), CultureInfo.InvariantCulture);
                var pts = _db.History(metric, hours, 60);
                if (pts.Count == 0) return "Sem dados gravados nesse período (o histórico pode estar desligado ou o Zeno não estava aberto).";
                var vals = pts.Select(p => p.V).ToList();
                return J(new { metric, hours, min = vals.Min(), avg = Math.Round(vals.Average(), 1), max = vals.Max(), points = pts.TakeLast(30) });
            }

            case "read_event_log":
                return ReadEventLog(S(input, "log"), input.TryGetProperty("event_ids", out var ids) && ids.ValueKind == JsonValueKind.Array
                    ? ids.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Number).Select(e => e.GetInt32()).Take(20).ToList() : new List<int>(),
                    I(input, "hours_back", 1, 720), I(input, "max_events", 1, 50));

            case "get_disk_health":
                return J(await Task.Run(_health.Disks, ct).ConfigureAwait(false));

            case "get_driver_list":
                return await Task.Run(DriverList, ct).ConfigureAwait(false);

            case "list_gpu_driver_versions":
                return J(await _gpu.VersionsAsync(ct).ConfigureAwait(false));

            case "list_startup_items":
                return J((await Task.Run(_startup.List, ct).ConfigureAwait(false)).Select(i => new { i.Id, i.Name, i.Publisher, i.Location, i.Enabled, i.Impact }));

            case "get_action_history":
                return J(_actions.List(40).Select(a => new { a.Id, a.Time, a.Origin, a.Title, a.Result, a.Undoable }));

            case "get_memory_test_results":
                return J(_health.MemtestResults());

            case "run_sfc":
            {
                RequireAdmin();
                // sfc escreve em UTF-16 quando a saída é redirecionada.
                var r = await Proc.RunAsync(Proc.SystemExe("sfc.exe"), ["/scannow"], TimeSpan.FromMinutes(45), ct, Encoding.Unicode).ConfigureAwait(false);
                return $"Código de saída: {r.ExitCode}{(r.TimedOut ? " (tempo limite)" : "")}\n" + Proc.Tail(CleanProgress(r.Output), 6000);
            }

            case "run_dism_restorehealth":
            {
                RequireAdmin();
                var r = await Proc.RunAsync(Proc.SystemExe("dism.exe"), ["/Online", "/Cleanup-Image", "/RestoreHealth"], TimeSpan.FromMinutes(60), ct, Oem).ConfigureAwait(false);
                return $"Código de saída: {r.ExitCode}{(r.TimedOut ? " (tempo limite)" : "")}\n" + Proc.Tail(CleanProgress(r.Output), 6000);
            }

            case "run_chkdsk_scan":
            {
                RequireAdmin();
                var r = await Proc.RunAsync(Proc.SystemExe("chkdsk.exe"), ["C:", "/scan"], TimeSpan.FromMinutes(60), ct, Oem).ConfigureAwait(false);
                return $"Código de saída: {r.ExitCode} (0 = sem erros; 1 = erros corrigidos; 2 = limpeza recomendada; 3 = erros não corrigidos)\n" + Proc.Tail(CleanProgress(r.Output), 6000);
            }

            case "clear_temp_files":
                return await Task.Run(ClearTemp, ct).ConfigureAwait(false);

            case "set_power_plan":
            {
                var plan = S(input, "plan");
                var prev = PowerPlans.Active();
                Guid target = plan switch
                {
                    "balanced" => PowerPlans.Balanced,
                    "high" => PowerPlans.HighPerformance,
                    "ultimate" => PowerPlans.List().Contains(PowerPlans.UltimateTemplate) ? PowerPlans.UltimateTemplate
                        : Guid.TryParse(_db.GetValue("power.ultimateGuid"), out var g) && PowerPlans.List().Contains(g) ? g
                        : PowerPlans.Duplicate(PowerPlans.UltimateTemplate),
                    _ => throw new ToolInputException("Plano inválido."),
                };
                if (plan == "ultimate") _db.SetValue("power.ultimateGuid", target.ToString());
                var id = _actions.Begin("ai", "fix.set_power_plan", "IA: trocar plano de energia para " + plan, new { plan }, new { previous = prev.ToString() });
                PowerPlans.SetActive(target);
                _actions.Complete(id, "Plano ativo: " + (PowerPlans.Name(target) ?? plan));
                return $"Plano de energia ativo: {PowerPlans.Name(target) ?? plan} (anterior: {PowerPlans.Name(prev) ?? prev.ToString()}).";
            }

            case "rollback_gpu_driver":
            {
                var v = await _gpu.VersionsAsync(ct).ConfigureAwait(false);
                var prev = v.Versions.Where(x => x.Source == "local" && x.Installable && x.WddmVersion != null)
                    .Where(x => CompareVer(x.WddmVersion!, v.Gpu.InstalledVersion) < 0)
                    .OrderByDescending(x => x.WddmVersion, Comparer<string?>.Create((a, b) => CompareVer(a!, b!)))
                    .FirstOrDefault() ?? throw new ToolInputException("Não há versão anterior guardada neste PC. Use list_gpu_driver_versions e install_gpu_driver_version.");
                var r = await _gpu.InstallVersionAsync(prev.Id, createRestorePoint: false, "ai", ct).ConfigureAwait(false);
                return J(r);
            }

            case "install_gpu_driver_version":
                return J(await _gpu.InstallVersionAsync(S(input, "version_id"), createRestorePoint: false, "ai", ct).ConfigureAwait(false));

            case "remove_gpu_driver_ddu":
            {
                var v = await _gpu.VersionsAsync(ct).ConfigureAwait(false);
                if (v.Gpu.Vendor is not ("nvidia" or "amd" or "intel")) throw new ToolInputException("Fabricante da GPU não suportado pelo DDU.");
                if (!_gpu.DduStatus().Downloaded) await _gpu.DduPrepareAsync(ct).ConfigureAwait(false);
                var r = await _gpu.DduRunAsync(v.Gpu.Vendor, S(input, "afterwards"), null, createRestorePoint: false, restartNow: true, "ai", ct).ConfigureAwait(false);
                return J(r);
            }

            case "schedule_memory_test":
                return J(await _health.ScheduleMemtestAsync(restartNow: true, "ai", ct).ConfigureAwait(false));

            case "schedule_chkdsk_repair":
            {
                RequireAdmin();
                var id = _actions.Begin("ai", "fix.schedule_chkdsk_repair", "IA: agendar reparo do disco C:", null, null);
                // Marca o volume como "sujo": o autochk roda chkdsk /f no próximo boot (equivale a chkdsk C: /f agendado).
                var o = await Proc.RunCheckedAsync(Proc.SystemExe("fsutil.exe"), ["dirty", "set", "C:"], TimeSpan.FromSeconds(30), ct, "Agendar o reparo do disco").ConfigureAwait(false);
                _actions.Complete(id, "Agendado para o próximo boot.");
                return "Reparo do disco C: agendado para o próximo boot. " + o.Trim();
            }

            case "disable_startup_item":
                return J(_startup.SetEnabled(S(input, "item_id"), false, "ai"));

            case "reset_network_stack":
            {
                RequireAdmin();
                var id = _actions.Begin("ai", "fix.reset_network_stack", "IA: redefinir a pilha de rede", null, null);
                var netsh = Proc.SystemExe("netsh.exe");
                var a = await Proc.RunAsync(netsh, ["winsock", "reset"], TimeSpan.FromMinutes(2), ct, Oem).ConfigureAwait(false);
                var b = await Proc.RunAsync(netsh, ["int", "ip", "reset"], TimeSpan.FromMinutes(2), ct, Oem).ConfigureAwait(false);
                var msg = $"winsock reset: código {a.ExitCode}; int ip reset: código {b.ExitCode}. Reinicie o PC para concluir.";
                _actions.Complete(id, msg);
                return msg + "\n" + Proc.Tail(a.Output + b.Output, 2000);
            }

            case "restart_computer":
            {
                var id = _actions.Begin("ai", "fix.restart_computer", "IA: reiniciar o PC", new { reason = S(input, "reason") }, null);
                await GpuDriverService.RestartAsync(60, ct).ConfigureAwait(false);
                _actions.Complete(id, "Reinício em 60 s.");
                return "O PC vai reiniciar em 60 segundos.";
            }

            case "undo_action":
                return J(await _actions.UndoAsync(S(input, "action_id"), "ai", ct).ConfigureAwait(false));

            default:
                throw new ToolInputException("Ferramenta desconhecida: " + name);
        }
    }

    /// <summary>Ferramentas que alteram o sistema (para o ponto de restauração antes da primeira).</summary>
    public static bool ChangesSystem(ToolDef t) => t.Kind is ToolKind.Safe or ToolKind.Risky && t.Name is not ("run_chkdsk_scan" or "restart_computer");

    private static void RequireAdmin()
    {
        if (!Native.IsAdministrator()) throw new ToolInputException("Esta ação exige o Zeno rodando como administrador.");
    }

    private static int CompareVer(string a, string b)
    {
        var pa = a.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
        var pb = b.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
        for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            int c = (i < pa.Length ? pa[i] : 0).CompareTo(i < pb.Length ? pb[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    /// <summary>Remove linhas de progresso repetidas ("Verificação 23% concluída") que só ocupam espaço.</summary>
    internal static string CleanProgress(string s)
    {
        var lines = s.Replace("\r", "\n").Split('\n').Select(l => l.Trim('\0', ' ')).Where(l => l.Length > 0).ToList();
        var outLines = new List<string>();
        foreach (var l in lines)
        {
            bool progress = System.Text.RegularExpressions.Regex.IsMatch(l, @"\d+(\.\d+)?\s*%");
            if (progress && outLines.Count > 0 && System.Text.RegularExpressions.Regex.IsMatch(outLines[^1], @"\d+(\.\d+)?\s*%")) outLines[^1] = l;
            else outLines.Add(l);
        }
        return string.Join("\n", outLines);
    }

    private static string ReadEventLog(string log, List<int> ids, int hours, int max)
    {
        if (log is not ("System" or "Application")) throw new ToolInputException("Log inválido.");
        long ms = hours * 3600_000L;
        var filter = ids.Count > 0
            ? "(" + string.Join(" or ", ids.Select(i => $"EventID={i}")) + ")"
            : "(Level=1 or Level=2)";
        var q = new EventLogQuery(log, PathType.LogName, $"*[System[{filter} and TimeCreated[timediff(@SystemTime) <= {ms}]]]") { ReverseDirection = true };
        var sb = new StringBuilder();
        int n = 0;
        using var reader = new EventLogReader(q);
        EventRecord? e;
        while (n < max && (e = reader.ReadEvent()) != null)
        {
            using (e)
            {
                string desc;
                try
                {
                    desc = e.FormatDescription() ?? "";
                }
                catch (EventLogException)
                {
                    desc = "";
                }
                sb.AppendLine($"[{e.TimeCreated:yyyy-MM-dd HH:mm:ss}] id {e.Id} · {e.ProviderName} · nível {e.Level}: {Proc.Truncate(desc.Replace("\r", " ").Replace("\n", " "), 500)}");
                n++;
            }
        }
        return n == 0 ? "Nenhum evento encontrado com esses filtros." : sb.ToString();
    }

    private static string DriverList()
    {
        var sb = new StringBuilder();
        foreach (var o in SystemInfoProvider.Query("SELECT DeviceName, DeviceClass, DriverVersion, DriverDate, Manufacturer FROM Win32_PnPSignedDriver WHERE DeviceClass='DISPLAY' OR DeviceClass='NET' OR DeviceClass='MEDIA' OR DeviceClass='HDC' OR DeviceClass='SCSIADAPTER'"))
        {
            var date = SystemInfoProvider.Str(o, "DriverDate");
            sb.AppendLine($"{SystemInfoProvider.Str(o, "DeviceClass")} · {SystemInfoProvider.Str(o, "DeviceName")} · {SystemInfoProvider.Str(o, "Manufacturer")} · versão {SystemInfoProvider.Str(o, "DriverVersion")} · {(date.Length >= 8 ? date[..4] + "-" + date[4..6] + "-" + date[6..8] : "data ?")}");
        }
        return Proc.Truncate(sb.ToString(), 8000);
    }

    private static string ClearTemp()
    {
        long freed = 0;
        int files = 0, skipped = 0;
        var cutoff = DateTime.UtcNow.AddDays(-1);
        foreach (var dir in new[] { Path.GetTempPath(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp") }.Distinct())
        {
            if (!Directory.Exists(dir)) continue;
            IEnumerable<string> list;
            try
            {
                list = Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var f in list)
            {
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.LastWriteTimeUtc > cutoff) continue;
                    var len = fi.Length;
                    fi.Delete();
                    freed += len;
                    files++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped++;
                }
            }
        }
        return $"{files} arquivo(s) apagado(s), {freed / 1048576.0:0} MB liberados; {skipped} em uso ou protegidos foram pulados.";
    }
}

/// <summary>Erro de entrada/condição de uma ferramenta: volta para a IA como tool_result com is_error.</summary>
public sealed class ToolInputException : Exception
{
    public ToolInputException(string message) : base(message)
    {
    }
}
