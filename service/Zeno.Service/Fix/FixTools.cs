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

/// <summary>Tipo de ferramenta: ação executada pelo serviço, ação manual (pessoa) ou encerramento.</summary>
public enum ToolKind
{
    Action,
    Manual,
    Finish,
}

/// <summary>
/// Ferramenta do catálogo. <see cref="Risk"/> e <see cref="Effects"/> são fixos aqui no código: a IA não tem como alterá-los.
/// <see cref="ChangesSystem"/>: exige ponto de restauração antes (regras em <see cref="RiskPolicy.Gate"/>).
/// <see cref="Reversible"/>: há desfazer registrado no <see cref="ActionLog"/>.
/// </summary>
public sealed record ToolDef(string Name, ToolKind Kind, RiskLevel Risk, ToolEffects Effects, string Description, string TitlePt,
    Dictionary<string, ToolProp> Properties, bool RequiresReboot = false, bool ChangesSystem = false, bool Reversible = false);

/// <summary>
/// Lista FECHADA de ferramentas que a IA pode pedir. A IA nunca tem shell: cada ferramenta é código do serviço
/// com parâmetros validados por <see cref="ToolArgs.Validate"/>. Todas têm o campo "explanation" (uma linha em pt-BR para leigo).
/// </summary>
public sealed class FixTools
{
    public const string ExplanationProp = "explanation";

    private static readonly IReadOnlyDictionary<string, (string Title, string Reason, string[] Steps, string Safety)> ManualActions =
        new Dictionary<string, (string, string, string[], string)>(StringComparer.Ordinal)
        {
            ["test_ram_sticks"] = ("Testar os módulos de memória", "Ajuda a identificar se um módulo de RAM está causando as falhas.",
                ["Desligue o computador e desconecte-o da tomada.", "Se souber abrir o gabinete com segurança, teste um módulo por vez; caso contrário, peça ajuda técnica.", "Anote se o erro acontece com algum módulo específico."],
                "Não abra o gabinete se não tiver experiência. Nunca remova peças com o PC ligado ou conectado à tomada."),
            ["check_gpu_seating"] = ("Conferir a conexão da placa de vídeo", "Uma conexão física instável pode causar travamentos e falhas gráficas.",
                ["Desligue o computador e desconecte-o da tomada.", "Se souber fazer isso com segurança, confira se a placa está bem encaixada e se os cabos de alimentação estão firmes.", "Se não tiver experiência, procure assistência técnica."],
                "Não abra o gabinete com o PC ligado ou conectado à tomada."),
            ["clean_pc"] = ("Verificar poeira e ventilação", "Poeira ou ventilação obstruída pode elevar as temperaturas.",
                ["Desligue o computador e desconecte-o da tomada.", "Verifique se as entradas e saídas de ar estão desobstruídas.", "Se for limpar o interior, use assistência técnica ou siga as orientações do fabricante."],
                "Não use líquidos nem toque nos componentes com o computador ligado."),
            ["check_cables"] = ("Conferir cabos externos", "Um cabo frouxo pode causar desconexões ou falhas intermitentes.",
                ["Desligue o computador.", "Confira visualmente os cabos de energia, vídeo e rede e reconecte apenas os que estiverem frouxos."],
                "Não force conectores. Desconecte o cabo de energia antes de mexer em cabos internos."),
            ["seek_hardware_service"] = ("Procurar avaliação técnica", "Os dados sugerem uma possível falha física que precisa de inspeção especializada.",
                ["Guarde o resumo desta correção.", "Entre em contato com um técnico ou com o fabricante do componente."],
                "Não abra o equipamento se isso puder afetar sua segurança ou garantia."),
        };

    public static IReadOnlyCollection<string> ManualActionIds => ManualActions.Keys.ToArray();
    public static (string Title, string Reason, string[] Steps, string Safety) GetManualAction(string id) =>
        ManualActions.TryGetValue(id, out var action) ? action : throw new ToolInputException("Ação manual não permitida.");

    private static Dictionary<string, ToolProp> P(params (string Name, ToolProp Spec)[] props)
    {
        var d = new Dictionary<string, ToolProp>();
        foreach (var (n, s) in props) d[n] = s;
        d[ExplanationProp] = ToolProp.Str("Uma linha em português do Brasil, para leigo, dizendo por que esta ação ajuda.", 400);
        return d;
    }

    private static ToolProp Str(string desc, int max = 500, System.Text.RegularExpressions.Regex? pattern = null) => ToolProp.Str(desc, max, pattern);
    private static ToolProp Int(string desc, int min, int max) => ToolProp.Int(desc, min, max);
    private static ToolProp Enum(string desc, params string[] values) => ToolProp.OneOf(desc, values);

    private static ToolDef Info(string name, string desc, string title, Dictionary<string, ToolProp> props) =>
        new(name, ToolKind.Action, RiskLevel.Info, ToolEffects.None, desc, title, props);

    public static readonly IReadOnlyList<ToolDef> All = new List<ToolDef>
    {
        // ---- informativas (só leem; rodam sem perguntar)
        Info("get_system_info", "Hardware e Windows do PC (CPU, GPU e driver, RAM, placa-mãe, discos, plano de energia).", "Ler informações do sistema", P()),
        Info("get_crash_details", "Detalhes completos de um evento de crash registrado pelo Zeno.", "Ler detalhes do crash", P(("crash_id", Str("Id do crash.", 120, ToolArgs.SafeId())))),
        Info("get_recent_crashes", "Lista resumida dos crashes dos últimos N dias (1 a 90), para ver se o problema se repete.", "Listar crashes recentes", P(("days", Int("Dias (1 a 90)", 1, 90)))),
        Info("get_sensor_history", "Histórico de sensores gravado pelo Zeno (mínimo, média, máximo e últimos valores).", "Ler histórico de temperaturas e uso",
            P(("metric", Enum("Métrica", "cpuTemp", "gpuTemp", "cpuLoad", "gpuLoad", "ramLoad")), ("hours", Enum("Período em horas", "1", "6", "24", "168")))),
        Info("read_event_log", "Lê eventos do log do Windows (System ou Application), filtrando por ids e janela de tempo. Máximo de 50 eventos.", "Ler o log de eventos do Windows",
            P(("log", Enum("Log", "System", "Application")), ("event_ids", ToolProp.IntArray("Ids de evento (até 20). Lista vazia = todos os níveis Erro/Crítico.", 20, 1, 65535)),
              ("hours_back", Int("Janela em horas (1 a 720)", 1, 720)), ("max_events", Int("Máximo de eventos (1 a 50)", 1, 50)))),
        Info("get_disk_health", "Saúde dos discos: status do Windows, desgaste, temperatura, horas ligadas e erros.", "Ler saúde dos discos", P()),
        Info("get_driver_list", "Drivers de vídeo, rede, áudio e armazenamento instalados, com versão e data.", "Listar drivers instalados", P()),
        Info("list_gpu_driver_versions", "Versões do driver de vídeo disponíveis (guardadas no PC e do fabricante), com ids para instalar.", "Listar versões do driver de vídeo", P()),
        Info("list_startup_items", "Programas que abrem com o Windows, com id, local e se estão ativados.", "Listar programas da inicialização", P()),
        Info("get_action_history", "Histórico de alterações feitas pelo Zeno (usuário e IA), com ids para desfazer.", "Ler histórico de ações", P()),
        Info("get_memory_test_results", "Último resultado do Diagnóstico de Memória do Windows.", "Ler resultado do teste de memória", P()),

        // ---- seguras (só verificam, ou têm desfazer; rodam sozinhas apenas se o usuário permitir em Ajustes)
        new("run_chkdsk_scan", ToolKind.Action, RiskLevel.Safe, ToolEffects.None, "Executa chkdsk C: /scan (verificação online, sem reiniciar).", "Verificar o disco C: (CHKDSK online)", P()),
        new("set_power_plan", ToolKind.Action, RiskLevel.Safe, ToolEffects.None, "Troca o plano de energia (o anterior fica guardado para desfazer).", "Trocar o plano de energia",
            P(("plan", Enum("Plano", "balanced", "high", "ultimate"))), ChangesSystem: true, Reversible: true),

        // ---- moderadas (sempre pedem aprovação)
        new("run_sfc", ToolKind.Action, RiskLevel.Moderate, ToolEffects.SystemChange, "Executa sfc /scannow (verifica e repara arquivos do Windows; leva até ~15 min). Sem desfazer.", "Verificar e reparar arquivos do Windows (SFC)", P(), ChangesSystem: true),
        new("run_dism_restorehealth", ToolKind.Action, RiskLevel.Moderate, ToolEffects.SystemChange, "Executa DISM /Online /Cleanup-Image /RestoreHealth (repara a imagem do Windows; usa a internet; leva até ~20 min). Sem desfazer.", "Reparar a imagem do Windows (DISM)", P(), ChangesSystem: true),
        new("clear_temp_files", ToolKind.Action, RiskLevel.Moderate, ToolEffects.DataLoss, "Apaga arquivos temporários com mais de 1 dia (pasta TEMP do usuário e do Windows). Arquivos em uso são pulados. Não dá para desfazer.", "Apagar arquivos temporários", P(), ChangesSystem: true),
        new("disable_startup_item", ToolKind.Action, RiskLevel.Moderate, ToolEffects.None, "Desativa um programa da inicialização (id vindo de list_startup_items). Não apaga nada; dá para desfazer.", "Desativar um programa da inicialização",
            P(("item_id", Str("Id do item.", 400, ToolArgs.Base64UrlId()))), ChangesSystem: true, Reversible: true),
        new("undo_action", ToolKind.Action, RiskLevel.Moderate, ToolEffects.None, "Desfaz uma ação registrada no histórico (id vindo de get_action_history). Desfazer troca de driver ou DNS é crítico.", "Desfazer uma ação anterior",
            P(("action_id", Str("Id da ação.", 12, ToolArgs.ActionId()))), ChangesSystem: true),

        // ---- críticas (aprovação + ponto de restauração; sem ponto, só com consentimento explícito)
        new("rollback_gpu_driver", ToolKind.Action, RiskLevel.Critical, ToolEffects.DriverChange, "Volta o driver de vídeo para a versão anterior guardada neste PC.", "Voltar o driver de vídeo para a versão anterior", P(), ChangesSystem: true, Reversible: true),
        new("install_gpu_driver_version", ToolKind.Action, RiskLevel.Critical, ToolEffects.DriverChange, "Instala uma versão específica do driver de vídeo (id vindo de list_gpu_driver_versions; só ids instaláveis).", "Instalar outra versão do driver de vídeo",
            P(("version_id", Str("Id da versão.", 120, ToolArgs.DriverVersionId()))), ChangesSystem: true, Reversible: true),
        new("remove_gpu_driver_ddu", ToolKind.Action, RiskLevel.Critical, ToolEffects.DriverChange | ToolEffects.Reboot, "Remoção completa do driver de vídeo com DDU: reinicia no Modo Seguro, limpa e volta ao Windows normal. O PC reinicia.", "Remover o driver de vídeo por completo (DDU)",
            P(("afterwards", Enum("O que instalar depois", "none", "installLatest"))), RequiresReboot: true, ChangesSystem: true),
        new("schedule_memory_test", ToolKind.Action, RiskLevel.Critical, ToolEffects.Reboot, "Agenda o Diagnóstico de Memória do Windows e reinicia o PC (o teste leva 10–30 min). O resultado volta para você depois do boot.", "Testar a memória RAM (reinicia o PC)", P(), RequiresReboot: true),
        new("schedule_chkdsk_repair", ToolKind.Action, RiskLevel.Critical, ToolEffects.SystemChange | ToolEffects.Reboot, "Marca o disco C: para reparo (chkdsk /f) no próximo boot. Não reinicia sozinho. Não dá para desmarcar.", "Agendar reparo do disco C: no próximo boot", P(), ChangesSystem: true),
        new("reset_network_stack", ToolKind.Action, RiskLevel.Critical, ToolEffects.NetworkOutage | ToolEffects.SystemChange, "Redefine o Winsock e a pilha TCP/IP (netsh winsock reset / netsh int ip reset). Pode deixar o PC sem rede até reiniciar; sem desfazer.", "Redefinir a pilha de rede", P(), ChangesSystem: true),
        new("restart_computer", ToolKind.Action, RiskLevel.Critical, ToolEffects.Reboot, "Reinicia o PC em 60 segundos. Depois do boot, você recebe um relatório (teste de memória, chkdsk, limpeza de driver).", "Reiniciar o PC", P(("reason", Str("Motivo do reinício.", 300))), RequiresReboot: true),

        // ---- pessoa
        new("request_manual_action", ToolKind.Manual, RiskLevel.Info, ToolEffects.None,
            "Pede uma ação manual de um catálogo fechado. Escolha apenas action_id; as instruções são locais e revisadas pelo Zeno.",
            "Ação manual", P(("action_id", Enum("Ação permitida", ManualActions.Keys.ToArray())))),
        new("finish", ToolKind.Finish, RiskLevel.Info, ToolEffects.None, "Encerra a correção com o resumo final. Chame sempre ao terminar.", "Resumo final",
            P(("summary_markdown", Str("Resumo em Markdown pt-BR: o que foi feito, o que foi encontrado e o resultado.", 8000)), ("fixed", ToolProp.Bool("true se o problema provavelmente foi resolvido.")), ("next_steps", ToolProp.StrArray("Próximos passos recomendados.", 10, 300)))),
    };

    public static ToolDef? Find(string name) => All.FirstOrDefault(t => t.Name == name);

    /// <summary>JSON Schema estrito (todas as propriedades obrigatórias, sem extras).</summary>
    public static Dictionary<string, JsonElement> Schema(ToolDef t) => new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(t.Properties.ToDictionary(kv => kv.Key, kv => kv.Value.ToSchema())),
        ["required"] = JsonSerializer.SerializeToElement(t.Properties.Keys.ToArray()),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    /// <summary>Ações cujo desfazer troca driver ou rede: desfazer também é crítico.</summary>
    internal static bool IsCriticalUndoTarget(string action) =>
        action.StartsWith("gpu.", StringComparison.Ordinal) || action.StartsWith("net.", StringComparison.Ordinal);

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

    // Faixas já conferidas por ToolArgs.Validate; aqui só lê.
    private static int I(JsonElement input, string name) =>
        input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : throw new ToolInputException($"Parâmetro \"{name}\" ausente.");

    private static string J(object o) => JsonSerializer.Serialize(o, o.GetType(), new JsonSerializerOptions(Json.Options) { WriteIndented = true });

    private static Encoding Oem => Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);

    /// <summary>Executa a ferramenta. Retorna o texto do tool_result; exceções viram is_error.</summary>
    public async Task<string> ExecuteAsync(string name, JsonElement input, CancellationToken ct)
    {
        // Defesa em profundidade: o FixService já validou, mas nenhuma ferramenta roda com entrada fora da spec.
        var def = Find(name) ?? throw new ToolInputException("Ferramenta desconhecida: " + name);
        if (def.Kind != ToolKind.Action) throw new ToolInputException("Esta ferramenta não é executada pelo serviço.");
        ToolArgs.Validate(def, input);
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
                var list = await Task.Run(() => _crashes.List(I(input, "days")), ct).ConfigureAwait(false);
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
                    ? ids.EnumerateArray().Select(e => e.GetInt32()).ToList() : new List<int>(),
                    I(input, "hours_back"), I(input, "max_events"));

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
                using var _ = await RepairSlot.EnterAsync("SFC", ct).ConfigureAwait(false);
                // sfc escreve em UTF-16 quando a saída é redirecionada.
                var r = await Proc.RunAsync(Proc.SystemExe("sfc.exe"), ["/scannow"], TimeSpan.FromMinutes(45), ct, Encoding.Unicode).ConfigureAwait(false);
                return RepairResult("SFC", r);
            }

            case "run_dism_restorehealth":
            {
                RequireAdmin();
                using var _ = await RepairSlot.EnterAsync("DISM", ct).ConfigureAwait(false);
                var r = await Proc.RunAsync(Proc.SystemExe("dism.exe"), ["/Online", "/Cleanup-Image", "/RestoreHealth"], TimeSpan.FromMinutes(60), ct, Oem).ConfigureAwait(false);
                return RepairResult("DISM", r);
            }

            case "run_chkdsk_scan":
            {
                RequireAdmin();
                using var _ = await RepairSlot.EnterAsync("CHKDSK", ct).ConfigureAwait(false);
                var r = await Proc.RunAsync(Proc.SystemExe("chkdsk.exe"), ["C:", "/scan"], TimeSpan.FromMinutes(60), ct, Oem).ConfigureAwait(false);
                if (r.TimedOut) throw new ServiceException("timeout", "CHKDSK excedeu o limite de tempo. Resultado inconclusivo; não inicie outro reparo até verificar o estado do disco.\n" + Proc.Tail(CleanProgress(r.Output), 4000));
                if (r.ExitCode is < 0 or > 3) throw new ServiceException("command_failed", $"CHKDSK terminou com código inesperado {r.ExitCode}.\n" + Proc.Tail(CleanProgress(r.Output), 4000));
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
                // Marca o volume como "sujo": o autochk roda chkdsk /f no próximo boot (equivale a chkdsk C: /f agendado).
                return await _actions.RunAsync("ai", "fix.schedule_chkdsk_repair", "IA: agendar reparo do disco C:", null, null,
                    async () => await Proc.RunCheckedAsync(Proc.SystemExe("fsutil.exe"), ["dirty", "set", "C:"], TimeSpan.FromSeconds(30), ct, "Agendar o reparo do disco").ConfigureAwait(false),
                    o => "Reparo do disco C: agendado para o próximo boot. " + o.Trim()).ConfigureAwait(false);
            }

            case "disable_startup_item":
                return J(_startup.SetEnabled(S(input, "item_id"), false, "ai"));

            case "reset_network_stack":
            {
                RequireAdmin();
                var netsh = Proc.SystemExe("netsh.exe");
                // "int ip reset" apaga IP/DNS fixos. Guarda a configuração antes (no histórico e no resultado) para a pessoa refazer.
                var staticCfg = NetConfigSnapshot.CaptureStatic();
                var staticNote = NetConfigSnapshot.Describe(staticCfg);
                // Para a IA: só o fato (sem IPs/DNS). Os endereços ficam apenas no Histórico de ações local.
                string ForAi(string r) => r + "\nReinicie o PC para concluir."
                    + (staticCfg.Count > 0 ? $"\nHavia IP fixo em {staticCfg.Count} adaptador(es); o reset volta para DHCP. Os endereços anteriores ficaram só no Histórico de ações do Zeno (não foram enviados)." : "");
                return ForAi(await _actions.RunAsync("ai", "fix.reset_network_stack", "IA: redefinir a pilha de rede", new { staticConfig = staticCfg }, null, async () =>
                {
                    if (staticNote.Length > 0) Log.Info("Reset de rede: havia configuração fixa (guardada no histórico da ação).");
                    var a = await Proc.RunAsync(netsh, ["winsock", "reset"], TimeSpan.FromMinutes(2), ct, Oem).ConfigureAwait(false);
                    string first;
                    try { first = RepairResult("Winsock reset", a); }
                    catch (ServiceException ex) { throw new ServiceException(ex.Code, "O reset Winsock não foi confirmado; a redefinição TCP/IP não foi executada. Verifique a rede antes de repetir. " + ex.Message, ex); }
                    var b = await Proc.RunAsync(netsh, ["int", "ip", "reset"], TimeSpan.FromMinutes(2), ct, Oem).ConfigureAwait(false);
                    string second;
                    try { second = RepairResult("Redefinição TCP/IP", b); }
                    catch (ServiceException ex) { throw new ServiceException(ex.Code, "Winsock foi redefinido, mas o reset TCP/IP não foi confirmado. A rede pode estar parcialmente alterada; reinicie e verifique a conectividade antes de repetir. " + ex.Message, ex); }
                    return first + "\n" + second;
                }, x => x + "\nReinicie o PC para concluir." + (staticNote.Length > 0 ? "\n" + staticNote : "")).ConfigureAwait(false));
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

    /// <summary>
    /// Risco efetivo desta chamada. Igual ao do catálogo, exceto undo_action, que herda o risco do que vai desfazer
    /// (desfazer troca de driver ou DNS é crítico). Nunca é MENOR que o do catálogo.
    /// </summary>
    public RiskLevel EffectiveRisk(ToolDef def, JsonElement input)
    {
        if (def.Name != "undo_action") return def.Risk;
        var id = input.TryGetProperty("action_id", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var target = id == null ? null : _actions.Find(id);
        // Sem achar a ação, trata como crítica (pior caso).
        return target == null || IsCriticalUndoTarget(target.Action) ? RiskLevel.Critical : def.Risk;
    }

    /// <summary>
    /// Cancela o que uma ferramenta deixou agendado para o próximo boot (correção cancelada antes do reinício):
    /// reinício pendente, teste de memória e limpeza com DDU. Retorna o que foi desfeito.
    /// </summary>
    public async Task<string?> CancelScheduledAsync(string toolName, CancellationToken ct)
    {
        switch (toolName)
        {
            case "restart_computer":
                return await GpuDriverService.AbortRestartAsync(ct).ConfigureAwait(false)
                    ? "Reinício agendado cancelado." : "Não havia reinício pendente para cancelar (o PC pode já estar reiniciando).";
            case "schedule_memory_test":
            {
                var aborted = await GpuDriverService.AbortRestartAsync(ct).ConfigureAwait(false);
                await _health.UnscheduleMemtestAsync(ct).ConfigureAwait(false);
                return "Teste de memória desagendado" + (aborted ? " e reinício cancelado." : ".");
            }
            case "remove_gpu_driver_ddu":
            {
                var r = await _gpu.DduCancelAsync("ai", ct).ConfigureAwait(false);
                return r.Message;
            }
            default:
                return null;
        }
    }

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

    internal static string RepairResult(string operation, Proc.Result r)
    {
        var output = Proc.Tail(CleanProgress(r.Output), 6000);
        if (r.TimedOut)
            throw new ServiceException("timeout", $"{operation} excedeu o limite de tempo. O resultado é inconclusivo e pode haver alterações parciais; "
                + (r.ProcessStopped == true ? "o processo foi encerrado. " : "o Windows não confirmou que o processo encerrou; verifique se ainda está em execução. ")
                + "Verifique o estado antes de tentar novamente.\n" + output);
        if (r.ExitCode != 0)
            throw new ServiceException("command_failed", $"{operation} terminou com código {r.ExitCode}; o Zeno não confirmou sucesso.\n{output}");
        return $"{operation} terminou com código 0.\n{output}";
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
