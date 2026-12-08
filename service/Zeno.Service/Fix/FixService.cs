using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Microsoft.Data.Sqlite;
using Zeno.Service.Crashes;
using Zeno.Service.Data;
using Zeno.Service.Hardware;
using Zeno.Service.Protocol;
using Zeno.Service.SystemOps;
using Zeno.Service.Util;

namespace Zeno.Service.Fix;

public sealed class FixStep
{
    public required string ActionId { get; set; }
    public required string Time { get; set; }
    public required string Kind { get; set; } // thought | action | manual | result

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tool { get; set; }

    public required string Title { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; set; }

    /// <summary>info | safe | moderate | critical (do catálogo do serviço; "risky" em execuções antigas).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Risk { get; set; }

    /// <summary>Preenchido quando uma ação crítica está parada porque não há ponto de restauração: o app pede consentimento explícito.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecoveryWarning { get; set; }

    /// <summary>Indica que a confirmação é para reutilizar um ponto antigo, e não para prosseguir sem ponto.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReusedRestorePoint { get; set; }

    public required string State { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Output { get; set; }
}

public sealed class FixRun
{
    public required string RunId { get; set; }
    public required string CrashId { get; set; }
    public string Status { get; set; } = "running";
    public required string StartedAt { get; set; }
    public string? EndedAt { get; set; }
    public string? Summary { get; set; }
    public List<FixStep> Steps { get; set; } = new();
}

/// <summary>Estado completo persistido (o app só vê <see cref="FixRun"/>).</summary>
internal sealed class FixState
{
    public required FixRun Run { get; set; }

    /// <summary>Histórico enviado à API: cada bloco é guardado como JSON cru e reenviado sem edição (inclusive thinking).</summary>
    public List<StoredMessage> Messages { get; set; } = new();

    /// <summary>tool_use do último turno do assistente ainda sem tool_result.</summary>
    public List<PendingTool> Pending { get; set; } = new();

    public int ToolCalls { get; set; }
    public long ActiveMs { get; set; }

    /// <summary>Ponto de restauração desta execução (só "Created"/"RecentExists" contam como recuperação).</summary>
    public RecoveryStatus Recovery { get; set; }

    public string? RecoveryMessage { get; set; }
    public int CallsAfterLimit { get; set; }
}

internal sealed record StoredMessage(string Role, List<JsonElement> Content);

internal sealed class PendingTool
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public required JsonElement Input { get; set; }

    /// <summary>null = ainda não decidido; true/false = aprovação; para manual, o resultado vem em Result.</summary>
    public bool? Approved { get; set; }

    public string? Result { get; set; }
    public bool IsError { get; set; }

    /// <summary>Agendado e aguardando o PC reiniciar (hora do boot no momento do agendamento, UTC).</summary>
    public DateTime? AwaitBootAfter { get; set; }

    /// <summary>Risco efetivo, calculado pelo serviço quando a IA pediu a ação (nunca vem da IA).</summary>
    public RiskLevel Risk { get; set; } = RiskLevel.Critical;

    /// <summary>Hora em que a execução começou. Gravado ANTES de executar: se o serviço cair no meio, a ação não é repetida.</summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>Já tentou (de novo) criar o ponto de restauração para esta ação.</summary>
    public bool RecoveryRetried { get; set; }

    /// <summary>Ação crítica parada por falta de ponto de restauração, aguardando consentimento explícito.</summary>
    public bool NeedsRecoveryConsent { get; set; }

    /// <summary>Consentimento específico para reutilizar um ponto anterior às alterações atuais.</summary>
    public bool NeedsRecentRestoreConsent { get; set; }
    public bool AcceptRecentRestorePoint { get; set; }

    /// <summary>A pessoa consentiu explicitamente em executar SEM ponto de restauração.</summary>
    public bool ConsentWithoutRecovery { get; set; }

    /// <summary>
    /// Assinatura do processo elevado que registrou o pedido da IA (ferramenta, parâmetros e risco calculado).
    /// O banco fica numa pasta que qualquer programa da conta altera; sem assinatura válida a ação não executa.
    /// </summary>
    public string? Sig { get; set; }

    private const string Purpose = "fix.action";

    private string?[] Parts(string runId) => [runId, Id, Name, JsonSerializer.Serialize(Input), Risk.ToString()];

    public void SignFor(string runId) => Sig = Integrity.Sign(Purpose, Parts(runId));

    public bool IsAuthentic(string runId) => Integrity.Verify(Sig, Purpose, Parts(runId));
}

/// <summary>
/// Correção automática por IA: loop MANUAL de tool use (aprovação humana entre chamadas), com o estado salvo no SQLite
/// a cada passo. Sobrevive a reinícios do app e do PC: na inicialização, execuções pendentes continuam sozinhas.
/// </summary>
public sealed class FixService
{
    public const int MaxToolCalls = 30;
    public static readonly TimeSpan MaxActive = TimeSpan.FromMinutes(60);

    private readonly IMessageSink _sink;
    private readonly SettingsStore _settings;
    private readonly CrashService _crashes;
    private readonly SystemInfoProvider _sys;
    private readonly FixTools _tools;
    private readonly Health.HealthService _health;
    private readonly string _connString;
    private readonly Dictionary<string, SemaphoreSlim> _locks = new();
    private readonly Dictionary<string, CancellationTokenSource> _cts = new();
    private readonly CancellationToken _shutdown;

    /// <summary>
    /// false no monitor (pipe acessível a qualquer programa da conta): só ferramentas de leitura rodam; ações que
    /// alteram o sistema esperam a aprovação feita pelo auxiliar elevado (UAC + confirmação nativa).
    /// </summary>
    private readonly bool _allowMutations;

    /// <summary>Auxiliar elevado: a única ação que pode alterar o sistema neste processo (a que foi confirmada).</summary>
    private string? _onlyActionId;

    /// <summary>Auxiliar elevado: não chama a IA; o monitor retoma o laço (<see cref="Resume"/>).</summary>
    public bool SingleActionMode { get; init; }

    public FixService(IMessageSink sink, SettingsStore settings, CrashService crashes, SystemInfoProvider sys, FixTools tools, Health.HealthService health, string dbPath, CancellationToken shutdown, bool allowMutations = true)
    {
        _allowMutations = allowMutations;
        _sink = sink;
        _settings = settings;
        _crashes = crashes;
        _sys = sys;
        _tools = tools;
        _health = health;
        _shutdown = shutdown;
        _connString = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"CREATE TABLE IF NOT EXISTS fix_runs (runId TEXT PRIMARY KEY, crashId TEXT NOT NULL, startedAt INTEGER NOT NULL, status TEXT NOT NULL, json TEXT NOT NULL);
                            CREATE INDEX IF NOT EXISTS ix_fix_crash ON fix_runs(crashId);";
        cmd.ExecuteNonQuery();
    }

    // ================================================================== persistência

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    private void Save(FixState s, bool emit = true)
    {
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT OR REPLACE INTO fix_runs(runId,crashId,startedAt,status,json) VALUES ($id,$c,$t,$s,$j)";
            cmd.Parameters.AddWithValue("$id", s.Run.RunId);
            cmd.Parameters.AddWithValue("$c", s.Run.CrashId);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.Parse(s.Run.StartedAt).ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$s", s.Run.Status);
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(s, Json.Options));
            cmd.ExecuteNonQuery();
        }
        if (emit) _sink.Emit("fix.update", s.Run);
    }

    private FixState? Load(string runId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT json FROM fix_runs WHERE runId=$id";
        cmd.Parameters.AddWithValue("$id", runId);
        return cmd.ExecuteScalar() is string j ? JsonSerializer.Deserialize<FixState>(j, Json.Options) : null;
    }

    private List<FixState> LoadWhere(string where, Action<SqliteCommand>? bind = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT json FROM fix_runs " + where + " ORDER BY startedAt DESC LIMIT 100";
        bind?.Invoke(cmd);
        var list = new List<FixState>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            try
            {
                if (JsonSerializer.Deserialize<FixState>(r.GetString(0), Json.Options) is { } s) list.Add(s);
            }
            catch (JsonException ex)
            {
                Log.Warn("fix_runs inválido: " + ex.Message);
            }
        }
        return list;
    }

    public FixRun Get(string runId) => Load(runId)?.Run ?? throw new ServiceException("not_found", "Execução não encontrada.");

    public List<FixRun> List(string? crashId) =>
        (crashId == null ? LoadWhere("") : LoadWhere("WHERE crashId=$c", c => c.Parameters.AddWithValue("$c", crashId))).Select(s => s.Run).ToList();

    private SemaphoreSlim LockFor(string runId)
    {
        lock (_locks)
        {
            if (!_locks.TryGetValue(runId, out var l)) _locks[runId] = l = new SemaphoreSlim(1, 1);
            return l;
        }
    }

    private CancellationToken TokenFor(string runId)
    {
        lock (_cts)
        {
            if (!_cts.TryGetValue(runId, out var c)) _cts[runId] = c = CancellationTokenSource.CreateLinkedTokenSource(_shutdown);
            return c.Token;
        }
    }

    // ================================================================== API pública

    public async Task<object> StartAsync(string crashId, CancellationToken ct)
    {
        if (_settings.GetAiKey() == null)
            throw new ServiceException("ai_not_configured", "Configure sua chave da API Claude em Ajustes para usar a correção com IA.");
        if (LoadWhere("WHERE status IN ('running','waiting_approval','waiting_manual')").Count > 0)
            throw new ServiceException("busy", "Já há uma correção com IA em andamento. Termine ou pare a atual primeiro.");
        var crash = await Task.Run(() => _crashes.Find(crashId), ct).ConfigureAwait(false) ?? throw new ServiceException("not_found", "Evento de crash não encontrado.");
        SystemInfo? sys = null;
        try
        {
            sys = await _sys.GetAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn("system.info para a correção: " + ex.Message);
        }

        var runId = Guid.NewGuid().ToString("N")[..12];
        var state = new FixState
        {
            Run = new FixRun { RunId = runId, CrashId = crash.Id, StartedAt = Iso.Now() },
        };
        state.Messages.Add(new StoredMessage("user", new List<JsonElement> { TextBlock(FixPrompt.UserPrompt(crash, sys)) }));
        Save(state);
        Kick(runId);
        return new { runId };
    }

    /// <param name="withoutRestorePoint">
    /// Consentimento explícito para executar uma ação crítica SEM ponto de restauração. Só vale quando o serviço pediu
    /// esse consentimento (a criação falhou); aprovar sem ele nesse estado é recusado.
    /// </param>
    public object Approve(string runId, string actionId, bool approved, bool withoutRestorePoint = false, bool acceptRecentRestorePoint = false)
    {
        var s = Load(runId) ?? throw new ServiceException("not_found", "Execução não encontrada.");
        if (IsFinal(s.Run.Status)) throw new ServiceException("already_decided", "Esta correção já terminou.");
        var p = s.Pending.FirstOrDefault(x => x.Id == actionId) ?? throw new ServiceException("not_found", "Ação não encontrada ou já decidida.");
        var def = FixTools.Find(p.Name);
        if (def?.Kind == ToolKind.Manual) throw new ServiceException("invalid_params", "Use fix.manualDone para ações manuais.");
        ApplyDecision(p, approved, withoutRestorePoint, acceptRecentRestorePoint);
        Save(s, emit: false);
        Kick(runId);
        return new { ok = true };
    }

    /// <summary>Regras da decisão (testáveis sem banco).</summary>
    internal static void ApplyDecision(PendingTool p, bool approved, bool withoutRestorePoint, bool acceptRecentRestorePoint = false)
    {
        if (p.Result != null || p.StartedAt != null) throw new ServiceException("already_decided", "Essa ação já foi executada ou respondida.");
        if (p.NeedsRecoveryConsent)
        {
            if (approved && !withoutRestorePoint)
                throw new ServiceException("consent_required",
                    "Não há ponto de restauração. Para continuar mesmo assim, confirme explicitamente que aceita executar sem recuperação.");
            p.NeedsRecoveryConsent = false;
            if (approved) p.ConsentWithoutRecovery = true;
            else p.Approved = false;
            return;
        }
        if (p.NeedsRecentRestoreConsent)
        {
            if (approved && !acceptRecentRestorePoint)
                throw new ServiceException("consent_required", "Confirme que aceita reutilizar o ponto de restauração anterior.");
            p.NeedsRecentRestoreConsent = false;
            if (approved) p.AcceptRecentRestorePoint = true;
            else p.Approved = false;
            return;
        }
        if (p.Approved != null) throw new ServiceException("already_decided", "Essa ação já foi decidida.");
        if (withoutRestorePoint) throw new ServiceException("invalid_params", "Esta ação não está aguardando consentimento sem ponto de restauração.");
        if (acceptRecentRestorePoint) throw new ServiceException("invalid_params", "Esta ação não está aguardando confirmação de ponto reaproveitado.");
        p.Approved = approved;
    }

    public object ManualDone(string runId, string actionId, string result, string? note)
    {
        if (result is not ("done" or "cant" or "skipped")) throw new ServiceException("invalid_params", "Resultado inválido (done, cant ou skipped).");
        var s = Load(runId) ?? throw new ServiceException("not_found", "Execução não encontrada.");
        var p = s.Pending.FirstOrDefault(x => x.Id == actionId && FixTools.Find(x.Name)?.Kind == ToolKind.Manual)
                ?? throw new ServiceException("not_found", "Ação manual não encontrada ou já respondida.");
        if (p.Result != null) throw new ServiceException("already_decided", "Essa ação já foi respondida.");
        // Vai para a IA: redige segredos/caminho do perfil caso a pessoa cole algo por engano.
        var n = string.IsNullOrWhiteSpace(note) ? null : Secrets.Redact(AiExplainer.Redact(Proc.Truncate(note.Trim(), 1000)));
        p.Result = JsonSerializer.Serialize(new { result, note = n });
        var step = s.Run.Steps.FirstOrDefault(x => x.ActionId == actionId);
        if (step != null)
        {
            step.State = result;
            step.Output = n;
        }
        Save(s, emit: false);
        Kick(runId);
        return new { ok = true };
    }

    public object Cancel(string runId)
    {
        var lk = LockFor(runId);
        lock (_cts)
        {
            if (_cts.TryGetValue(runId, out var c)) c.Cancel();
        }
        // Se o laço está rodando, ele grava "cancelled" ao sair; senão grava aqui.
        _ = Task.Run(async () =>
        {
            await lk.WaitAsync().ConfigureAwait(false);
            try
            {
                var s = Load(runId);
                if (s == null || IsFinal(s.Run.Status)) return;
                // Ações que deixaram algo para o próximo boot (reinício, teste de memória, DDU): desfaz o agendamento.
                var notes = new List<string>();
                foreach (var p in s.Pending.Where(x => x.AwaitBootAfter != null && BootTimeUtc() - x.AwaitBootAfter < TimeSpan.FromMinutes(1)))
                {
                    try
                    {
                        if (await _tools.CancelScheduledAsync(p.Name, CancellationToken.None).ConfigureAwait(false) is { } m) notes.Add(m);
                    }
                    catch (Exception ex) when (ex is ServiceException or IOException or UnauthorizedAccessException)
                    {
                        Log.Warn($"Cancelar agendamento de {p.Name}: {ex.Message}");
                        notes.Add($"ATENÇÃO: não foi possível cancelar o que \"{FixTools.Find(p.Name)?.TitlePt ?? p.Name}\" agendou: {ex.Message}");
                    }
                }
                var msg = "Correção interrompida pelo usuário." + (notes.Count > 0 ? "\n\n" + string.Join("\n", notes) : "");
                Finish(s, "cancelled", msg);
            }
            finally
            {
                lk.Release();
                lock (_cts) _cts.Remove(runId);
            }
        });
        return new { ok = true };
    }

    /// <summary>Na inicialização: retoma execuções interrompidas (inclusive as que esperavam o PC reiniciar).</summary>
    public void ResumeAll()
    {
        foreach (var s in LoadWhere("WHERE status IN ('running','waiting_approval','waiting_manual')"))
        {
            bool scrubbed = false;
            foreach (var p in s.Pending.Where(p => p.Name == "request_manual_action" && !p.Input.TryGetProperty("action_id", out _)))
            {
                p.Result = "Instrução manual antiga bloqueada após atualização. Inicie uma nova correção para obter uma ação do catálogo local.";
                p.IsError = true;
                var step = s.Run.Steps.FirstOrDefault(x => x.ActionId == p.Id);
                if (step != null)
                {
                    step.Title = "Ação manual antiga bloqueada";
                    step.Detail = "O conteúdo manual de uma versão anterior foi removido por segurança.";
                    step.State = "failed";
                    step.Output = p.Result;
                }
                scrubbed = true;
            }
            if (scrubbed) Save(s);
            Kick(s.Run.RunId);
        }
    }

    private static bool IsFinal(string status) => status is "done" or "failed" or "cancelled";

    private void Kick(string runId) => _ = Task.Run(() => PumpAsync(runId));

    /// <summary>
    /// Auxiliar elevado: aplica a aprovação e roda o laço NESTE processo até a próxima espera (ou o fim).
    /// O processo encerra em seguida; o monitor só mostra o estado gravado.
    /// </summary>
    public async Task<object> ApproveAndRunAsync(string runId, string actionId, bool withoutRestorePoint, bool acceptRecentRestorePoint)
    {
        var s = Load(runId) ?? throw new ServiceException("not_found", "Execução não encontrada.");
        if (IsFinal(s.Run.Status)) throw new ServiceException("already_decided", "Esta correção já terminou.");
        var p = s.Pending.FirstOrDefault(x => x.Id == actionId) ?? throw new ServiceException("not_found", "Ação não encontrada ou já decidida.");
        if (FixTools.Find(p.Name)?.Kind == ToolKind.Manual) throw new ServiceException("invalid_params", "Use fix.manualDone para ações manuais.");
        if (!SingleActionMode) throw new InvalidOperationException("ApproveAndRunAsync só no auxiliar.");
        if (!p.IsAuthentic(runId))
            throw new ServiceException("integrity_failed", p.Sig == null
                ? "Esta ação foi registrada sem a proteção do monitor do Zeno (configuração incompleta ou versão anterior) e não será executada. Conclua a configuração e inicie uma nova correção."
                : "O registro desta ação foi alterado fora do Zeno e não será executado. Inicie uma nova correção.");
        _onlyActionId = actionId;
        ApplyDecision(p, true, withoutRestorePoint, acceptRecentRestorePoint);
        Save(s, emit: false);
        await PumpAsync(runId).ConfigureAwait(false);
        return new { ok = true };
    }

    /// <summary>Monitor: continua o laço depois que o auxiliar executou uma ação (estado vem do banco).</summary>
    public object Resume(string runId)
    {
        var s = Load(runId) ?? throw new ServiceException("not_found", "Execução não encontrada.");
        if (!IsFinal(s.Run.Status)) Kick(runId);
        return new { ok = true };
    }

    /// <summary>Recusa (não altera nada; pode rodar no monitor, sem UAC).</summary>
    public object Reject(string runId, string actionId) => Approve(runId, actionId, approved: false);

    /// <summary>Título e explicação da ação, para a confirmação nativa do auxiliar.</summary>
    /// <summary>
    /// Para a confirmação nativa: título do catálogo, risco e motivo tirados do registro ASSINADO (não do passo
    /// exibido, que não é assinado). Registro alterado = null (a confirmação avisa e a execução é recusada).
    /// </summary>
    public (string Title, string? Detail, string? Risk)? Describe(string runId, string actionId)
    {
        var p = Load(runId)?.Pending.FirstOrDefault(x => x.Id == actionId);
        if (p == null || !p.IsAuthentic(runId) || FixTools.Find(p.Name) is not { } def) return null;
        string? why = p.Input.TryGetProperty(FixTools.ExplanationProp, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var args = p.Input.ValueKind == JsonValueKind.Object
            ? string.Join(", ", p.Input.EnumerateObject().Where(x => x.Name != FixTools.ExplanationProp).Select(x => $"{x.Name}={Proc.Truncate(x.Value.ToString(), 80)}"))
            : "";
        return (args.Length > 0 ? $"{def.TitlePt} ({args})" : def.TitlePt, why, RiskPolicy.Wire(p.Risk));
    }

    // ================================================================== laço

    private async Task PumpAsync(string runId)
    {
        var lk = LockFor(runId);
        await lk.WaitAsync().ConfigureAwait(false);
        FixState? s = null;
        var ct = TokenFor(runId);
        try
        {
            s = Load(runId);
            if (s == null || IsFinal(s.Run.Status)) return;
            while (!ct.IsCancellationRequested)
            {
                if (TimeSpan.FromMilliseconds(s.ActiveMs) > MaxActive)
                {
                    Finish(s, "failed", "A correção passou do tempo máximo de 60 minutos e foi encerrada. Veja os passos acima.");
                    return;
                }
                if (s.Pending.Count > 0)
                {
                    bool blocked = await ProcessPendingAsync(s, ct).ConfigureAwait(false);
                    if (blocked || IsFinal(s.Run.Status)) return;
                    continue;
                }
                if (SingleActionMode)
                {
                    // Auxiliar: ação confirmada feita; a conversa com a IA continua no monitor, sem privilégio.
                    s.Run.Status = "running";
                    Save(s);
                    return;
                }
                await CallModelAsync(s, ct).ConfigureAwait(false);
                if (IsFinal(s.Run.Status)) return;
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Encerramento do serviço: estado já salvo; retoma na próxima inicialização.
        }
        catch (OperationCanceledException)
        {
            if (s != null && !IsFinal(s.Run.Status))
            {
                bool uncertain = s.Pending.Any(p => p.StartedAt != null && p.Result == null);
                Finish(s, "cancelled", uncertain
                    ? "Correção cancelada. Uma ação do Windows pode ter sido parcialmente aplicada; verifique o estado antes de tentar novamente."
                    : "Correção interrompida pelo usuário.");
            }
        }
        catch (ServiceException ex)
        {
            if (s != null) Finish(s, "failed", ex.Message);
        }
        catch (Exception ex)
        {
            Log.Error("Correção com IA " + runId, ex);
            if (s != null) Finish(s, "failed", "Erro interno na correção: " + ex.Message);
        }
        finally
        {
            lk.Release();
        }
    }

    private void Finish(FixState s, string status, string summary)
    {
        s.Run.Status = status;
        s.Run.EndedAt = Iso.Now();
        s.Run.Summary ??= summary;
        if (status != "done" && s.Run.Summary != summary) s.Run.Summary += "\n\n" + summary;
        foreach (var st in s.Run.Steps.Where(x => x.State is "running" or "pending_approval" or "waiting_user"))
            st.State = status == "cancelled" ? "skipped" : "failed";
        s.Pending.Clear();
        Save(s);
    }

    private static DateTime BootTimeUtc() => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    internal const string InterruptedResult =
        "A execução desta ação foi INTERROMPIDA (o Zeno foi fechado ou reiniciado no meio). O resultado é desconhecido e ela NÃO foi repetida. " +
        "Verifique o estado com as ferramentas de leitura antes de decidir; não repita sem necessidade.";

    /// <summary>Processa os tool_use pendentes em ordem. Retorna true se precisa esperar o usuário (ou o reinício).</summary>
    private async Task<bool> ProcessPendingAsync(FixState s, CancellationToken ct)
    {
        foreach (var p in s.Pending.Where(x => x.Result == null))
        {
            var def = FixTools.Find(p.Name);
            var step = s.Run.Steps.FirstOrDefault(x => x.ActionId == p.Id);
            if (def == null)
            {
                p.Result = "Ferramenta inexistente. Use só as ferramentas listadas.";
                p.IsError = true;
                continue;
            }

            // Aguardando reinício
            if (p.AwaitBootAfter is { } bootBefore)
            {
                if (BootTimeUtc() - bootBefore < TimeSpan.FromMinutes(1))
                {
                    if (step != null) step.Output = "Aguardando o PC reiniciar...";
                    s.Run.Status = "running";
                    Save(s);
                    return true;
                }
                p.Result = await AfterBootReportAsync(p, bootBefore, ct).ConfigureAwait(false);
                if (step != null)
                {
                    step.State = "ok";
                    step.Output = Proc.Truncate(p.Result, 4096);
                }
                Save(s);
                continue;
            }

            // Começou e não terminou: o serviço caiu ou o PC desligou no meio. NUNCA repete sozinho.
            if (p.StartedAt != null)
            {
                p.Result = InterruptedResult;
                p.IsError = true;
                if (step != null)
                {
                    step.State = "failed";
                    step.Output = "Interrompida: o Zeno foi fechado ou reiniciado durante a execução. Ela NÃO foi repetida automaticamente; o resultado é desconhecido.";
                }
                Save(s);
                continue;
            }

            if (def.Kind == ToolKind.Finish)
            {
                var summary = p.Input.TryGetProperty("summary_markdown", out var sm) && sm.ValueKind == JsonValueKind.String ? sm.GetString()! : "";
                var next = p.Input.TryGetProperty("next_steps", out var ns) && ns.ValueKind == JsonValueKind.Array
                    ? ns.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList() : new List<string>();
                bool fixedOk = p.Input.TryGetProperty("fixed", out var fx) && fx.ValueKind == JsonValueKind.True;
                var md = summary.Trim();
                if (next.Count > 0) md += "\n\n**Próximos passos**\n" + string.Join("\n", next.Select((x, i) => $"{i + 1}. {x}"));
                s.Run.Summary = md;
                s.Run.Steps.Add(new FixStep
                {
                    ActionId = p.Id, Time = Iso.Now(), Kind = "result", Tool = "finish", Title = fixedOk ? "Problema provavelmente resolvido" : "Correção encerrada",
                    State = "done",
                });
                Finish(s, "done", md);
                return true;
            }

            if (def.Kind == ToolKind.Manual)
            {
                // Resposta chega por ManualDone (p.Result preenchido).
                if (step != null) step.State = "waiting_user";
                s.Run.Status = "waiting_manual";
                Save(s);
                return true;
            }

            // Processo elevado: só executa o que um processo elevado do Zeno registrou (banco alterável pela conta).
            if (Integrity.Available && !p.IsAuthentic(s.Run.RunId))
            {
                p.Result = "Ação recusada: o registro foi alterado fora do Zeno ou é de uma versão anterior. Não foi executada.";
                p.IsError = true;
                if (step != null)
                {
                    step.State = "failed";
                    step.Output = "Recusada por segurança: o registro desta ação foi alterado fora do Zeno (ou é de uma versão anterior). Inicie uma nova correção.";
                }
                Save(s);
                continue;
            }

            // O risco vem do catálogo (p.Risk calculado pelo serviço), nunca do que a IA escreveu.
            bool needsApproval = RiskPolicy.RequiresApproval(p.Risk, _settings.Get().AiAutoSafeActions);
            if (s.ToolCalls >= MaxToolCalls)
            {
                p.Result = $"Limite de {MaxToolCalls} ações por correção atingido. Não chame mais ferramentas: chame finish agora com o resumo.";
                p.IsError = true;
                if (step != null)
                {
                    step.State = "skipped";
                    step.Output = "Limite de ações atingido.";
                }
                continue;
            }
            if (p.Approved == false)
            {
                p.Result = "O usuário RECUSOU esta ação. Não tente de novo; siga com alternativas ou peça uma ação manual.";
                if (step != null) step.State = "rejected";
                Save(s);
                continue;
            }
            // Monitor: nada que altere o Windows roda aqui, nem com aprovação antiga nem em modo automático.
            if ((!_allowMutations || (SingleActionMode && p.Id != _onlyActionId)) && p.Risk != RiskLevel.Info)
            {
                // Aprovação gravada por um auxiliar que caiu antes de executar: vale pedir de novo.
                if (!p.NeedsRecoveryConsent && !p.NeedsRecentRestoreConsent) p.Approved = null;
                if (step != null) step.State = "pending_approval";
                s.Run.Status = "waiting_approval";
                Save(s);
                return true;
            }
            if (needsApproval)
            {
                if (p.Approved == null)
                {
                    if (step != null) step.State = "pending_approval";
                    s.Run.Status = "waiting_approval";
                    Save(s);
                    return true;
                }
            }

            // Recuperação: ponto de restauração antes de alterar o sistema; ação crítica sem ponto só com consentimento.
            var gate = RiskPolicy.Gate(p.Risk, def.ChangesSystem, s.Recovery, p.RecoveryRetried, p.ConsentWithoutRecovery);
            if (gate == RecoveryGate.CreateRestorePoint)
            {
                if (s.Recovery == RecoveryStatus.Failed) p.RecoveryRetried = true;
                if (step != null) step.State = "running";
                s.Run.Status = "running";
                Save(s);
                var rp = await Task.Run(() => RestorePoint.Create("Zeno - correção automática por IA", 12), ct).ConfigureAwait(false);
                s.Recovery = rp.Status;
                s.RecoveryMessage = rp.Message;
                s.Run.Steps.Insert(step != null && s.Run.Steps.IndexOf(step) is var ix and >= 0 ? ix : s.Run.Steps.Count, new FixStep
                {
                    ActionId = "rp-" + p.Id + (p.RecoveryRetried ? "-2" : ""), Time = Iso.Now(), Kind = "action", Tool = "restore_point",
                    Title = rp.Status switch
                    {
                        RecoveryStatus.Created => "Ponto de restauração criado",
                        RecoveryStatus.RecentExists => "Ponto de restauração recente reaproveitado",
                        _ => "Ponto de restauração NÃO foi criado",
                    },
                    Risk = RiskPolicy.Wire(RiskLevel.Safe), State = rp.Ok ? "ok" : "failed", Output = rp.Message,
                });
                Save(s);
                gate = RiskPolicy.Gate(p.Risk, def.ChangesSystem, s.Recovery, p.RecoveryRetried || !rp.Ok, p.ConsentWithoutRecovery);
            }
            // Pontos reaproveitados podem desfazer alterações feitas desde sua data; aprovação comum não basta.
            if (def.ChangesSystem && s.Recovery == RecoveryStatus.RecentExists && !p.AcceptRecentRestorePoint)
            {
                p.NeedsRecentRestoreConsent = true;
                if (step != null)
                {
                    step.State = "pending_approval";
                    step.ReusedRestorePoint = true;
                    step.RecoveryWarning = s.RecoveryMessage ?? "Um ponto anterior será usado. A restauração pode desfazer alterações posteriores a essa data.";
                }
                s.Run.Status = "waiting_approval";
                Save(s);
                return true;
            }
            if (gate == RecoveryGate.NeedsConsent)
            {
                p.NeedsRecoveryConsent = true;
                if (step != null)
                {
                    step.State = "pending_approval";
                    step.RecoveryWarning = "Não foi possível garantir um ponto de restauração: " + (s.RecoveryMessage ?? "motivo desconhecido.")
                                           + " Esta é uma ação crítica; sem o ponto, pode não haver como voltar atrás se algo der errado.";
                }
                s.Run.Status = "waiting_approval";
                Save(s);
                return true;
            }

            // Executa
            s.Run.Status = "running";
            if (step != null)
            {
                step.State = "running";
                step.RecoveryWarning = null;
            }
            s.ToolCalls++;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string output;
            bool ok = true;
            try
            {
                if (def.RequiresReboot) p.AwaitBootAfter = BootTimeUtc();
                // Marca "iniciada" (e "aguardando boot") ANTES de executar: o PC pode reiniciar logo, e se o serviço cair
                // no meio a ação não é repetida sem nova decisão.
                p.StartedAt = DateTime.UtcNow;
                Save(s);
                output = await _tools.ExecuteAsync(def.Name, p.Input, ct).ConfigureAwait(false);
                if (def.ChangesSystem && !RiskPolicy.IsRecoverable(s.Recovery))
                    output += "\n\n(Executada SEM ponto de restauração: " + (s.RecoveryMessage ?? "não foi criado") + ")";
            }
            catch (ToolInputException ex)
            {
                ok = false;
                output = ex.Message;
            }
            catch (Proc.ProcessCancelledException ex)
            {
                ok = false;
                output = InterruptedResult + (ex.ProcessStopped
                    ? " O processo foi encerrado após o cancelamento; os efeitos parciais ainda precisam ser verificados."
                    : " O Windows não confirmou que o processo encerrou; verifique se ele continua em execução.")
                    + (string.IsNullOrWhiteSpace(ex.Output) ? "" : "\nSaída parcial:\n" + Proc.Tail(ex.Output, 3000));
            }
            catch (ServiceException ex)
            {
                ok = false;
                output = ex.Message;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or System.ComponentModel.Win32Exception
                                           or System.Management.ManagementException or System.Diagnostics.Eventing.Reader.EventLogException)
            {
                ok = false;
                output = "Falhou: " + ex.Message;
            }
            s.ActiveMs += sw.ElapsedMilliseconds;
            output = Secrets.Redact(AiExplainer.Redact(output));
            if (!ok) p.AwaitBootAfter = null;
            if (p.AwaitBootAfter != null)
            {
                // Agendou reinício: o resultado final vem depois do boot.
                if (step != null)
                {
                    step.State = "running";
                    step.Output = Proc.Truncate(output, 3000) + "\n\nAguardando o PC reiniciar; a correção continua sozinha quando o Zeno abrir de novo.";
                }
                Save(s);
                return true;
            }
            p.Result = Proc.Tail(output, 12000);
            p.IsError = !ok;
            if (step != null)
            {
                step.State = ok ? "ok" : "failed";
                step.Output = Proc.Truncate(output, 4096);
            }
            Save(s);
        }

        // Todos resolvidos: manda os tool_result num único turno do usuário.
        var results = s.Pending.Select(p => ToolResultBlock(p.Id, p.Result ?? "", p.IsError)).ToList();
        s.Messages.Add(new StoredMessage("user", results));
        s.Pending.Clear();
        s.Run.Status = "running";
        Save(s);
        return false;
    }

    private async Task<string> AfterBootReportAsync(PendingTool p, DateTime bootBefore, CancellationToken ct)
    {
        var sb = new StringBuilder("O PC foi reiniciado (" + Iso.Utc(BootTimeUtc()) + ").\n");
        if (p.Name == "schedule_memory_test" || p.Name == "restart_computer")
        {
            try
            {
                var m = _health.MemtestResults();
                if (m.LastRun != null && DateTime.Parse(m.LastRun).ToUniversalTime() > bootBefore)
                    sb.AppendLine($"Teste de memória: {(m.Passed == true ? "sem erros" : m.Passed == false ? "ERROS ENCONTRADOS" : "resultado indefinido")} — {m.Message}");
                else if (p.Name == "schedule_memory_test")
                    sb.AppendLine("Nenhum resultado novo do teste de memória foi registrado (o teste pode ter sido pulado ou cancelado).");
            }
            catch (ServiceException ex)
            {
                sb.AppendLine("Resultado do teste de memória indisponível: " + ex.Message);
            }
        }
        // Resultado do chkdsk no boot (Wininit 1001, log Application).
        try
        {
            var q = new System.Diagnostics.Eventing.Reader.EventLogQuery("Application", System.Diagnostics.Eventing.Reader.PathType.LogName,
                "*[System[Provider[@Name='Microsoft-Windows-Wininit'] and EventID=1001]]") { ReverseDirection = true };
            using var r = new System.Diagnostics.Eventing.Reader.EventLogReader(q);
            if (r.ReadEvent() is { } e)
            {
                using (e)
                {
                    if (e.TimeCreated?.ToUniversalTime() > bootBefore)
                        sb.AppendLine("Verificação de disco no boot (chkdsk):\n" + Proc.Tail(e.FormatDescription() ?? "", 3000));
                }
            }
        }
        catch (System.Diagnostics.Eventing.Reader.EventLogException ex)
        {
            Log.Warn("Wininit 1001: " + ex.Message);
        }
        if (p.Name == "remove_gpu_driver_ddu")
            sb.AppendLine("A limpeza do driver de vídeo foi processada; o resultado detalhado está no histórico de ações (gpu.ddu.done). Use get_action_history e list_gpu_driver_versions para conferir.");
        await Task.CompletedTask.ConfigureAwait(false);
        return sb.ToString();
    }

    // ================================================================== chamada à API

    private static JsonElement TextBlock(string text) => JsonSerializer.SerializeToElement(new { type = "text", text });

    private static JsonElement ToolResultBlock(string id, string content, bool isError) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = content, ["is_error"] = isError });

    private static List<ToolUnion> BuildTools() => FixTools.All.Select(t => (ToolUnion)new Tool
    {
        Name = t.Name,
        Description = t.Description,
        InputSchema = InputSchema.FromRawUnchecked(FixTools.Schema(t)),
    }).ToList();

    private static readonly Lazy<List<ToolUnion>> Tools = new(BuildTools);

    private async Task CallModelAsync(FixState s, CancellationToken ct)
    {
        var key = _settings.GetAiKey() ?? throw new ServiceException("ai_not_configured", "Configure sua chave da API Claude em Ajustes.");
        var client = new AnthropicClient { ApiKey = key };
        var messages = s.Messages.Select(m => m.Role == "assistant"
            ? (MessageParam)new AssistantMessageParam { Content = m.Content.Select(b => new ContentBlockParam(b)).ToList() }
            : new UserMessageParam { Content = m.Content.Select(b => new ContentBlockParam(b)).ToList() }).ToList();

        var thinking = new FixStep { ActionId = "t-" + Guid.NewGuid().ToString("N")[..8], Time = Iso.Now(), Kind = "thought", Title = "Analisando...", State = "running" };
        s.Run.Steps.Add(thinking);
        s.Run.Status = "running";
        Save(s);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Message response;
        try
        {
            using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            callCts.CancelAfter(TimeSpan.FromMinutes(10));
            response = await client.Messages.Create(new MessageCreateParams
            {
                Model = AiExplainer.Model,
                MaxTokens = 16000,
                System = FixPrompt.System,
                Tools = Tools.Value,
                Messages = messages,
            }, callCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (AiErrors.Map(ex, ct) is { } se)
        {
            s.Run.Steps.Remove(thinking);
            throw se;
        }
        finally
        {
            s.ActiveMs += sw.ElapsedMilliseconds;
        }
        s.Run.Steps.Remove(thinking);

        var stop = response.StopReason?.Raw();
        if (stop == "refusal")
        {
            Finish(s, "failed", "A IA não pôde continuar esta correção. Use as orientações locais do crash ou procure assistência técnica.");
            return;
        }

        // Guarda o turno do assistente exatamente como veio (thinking incluído).
        var raw = response.Content.Select(b => b.Json).ToList();
        s.Messages.Add(new StoredMessage("assistant", raw));

        var toolUses = new List<ToolUseBlock>();
        foreach (var block in response.Content)
        {
            if (block.TryPickText(out var text) && !string.IsNullOrWhiteSpace(text.Text))
            {
                var t = text.Text.Trim();
                var first = t.Split('\n')[0].TrimStart('#', ' ', '*');
                s.Run.Steps.Add(new FixStep
                {
                    ActionId = "t-" + Guid.NewGuid().ToString("N")[..8], Time = Iso.Now(), Kind = "thought",
                    Title = Proc.Truncate(first, 140), Detail = t.Length > first.Length ? t : null, State = "ok",
                });
            }
            else if (block.TryPickToolUse(out var tu))
            {
                toolUses.Add(tu);
            }
        }

        if (stop == "max_tokens" && toolUses.Count > 0)
        {
            // Entrada da ferramenta pode estar cortada: não executa; avisa a IA.
            s.Messages.Add(new StoredMessage("user", toolUses.Select(t => ToolResultBlock(t.ID, "Sua resposta foi cortada pelo limite de tamanho; a ferramenta NÃO foi executada. Repita a chamada de forma mais curta.", true)).ToList()));
            Save(s);
            return;
        }

        if (toolUses.Count == 0)
        {
            // Terminou sem finish: usa o texto final como resumo.
            var finalText = string.Join("\n\n", response.Content.Select(b => b.TryPickText(out var t) ? t.Text : null).Where(x => !string.IsNullOrWhiteSpace(x)));
            Finish(s, "done", finalText.Length > 0 ? finalText : "A IA encerrou sem um resumo.");
            return;
        }

        foreach (var tu in toolUses)
        {
            var input = JsonSerializer.SerializeToElement(tu.Input);
            var def = FixTools.Find(tu.Name);
            var pending = new PendingTool { Id = tu.ID, Name = tu.Name, Input = input };
            s.Pending.Add(pending);

            // Validação rigorosa ANTES de mostrar ao usuário: entrada inválida nunca chega a pedir aprovação nem a executar.
            string? invalid = null;
            if (def == null) invalid = "Ferramenta inexistente. Use só as ferramentas listadas.";
            else
            {
                try
                {
                    ToolArgs.Validate(def, input);
                }
                catch (ToolInputException e)
                {
                    invalid = "Parâmetros inválidos: " + e.Message + " A ação NÃO foi executada.";
                }
            }
            if (invalid != null)
            {
                pending.Result = invalid;
                pending.IsError = true;
                s.Run.Steps.Add(new FixStep
                {
                    ActionId = tu.ID, Time = Iso.Now(), Kind = "action", Tool = Proc.Truncate(tu.Name, 60), Title = def?.TitlePt ?? "Ação desconhecida pedida pela IA",
                    State = "failed", Output = invalid, Risk = def == null ? null : RiskPolicy.Wire(def.Risk),
                });
                continue;
            }

            pending.Risk = _tools.EffectiveRisk(def!, input);
            pending.SignFor(s.Run.RunId);
            if (def!.Kind == ToolKind.Finish) continue;
            string? explanation = input.TryGetProperty(FixTools.ExplanationProp, out var ex) && ex.ValueKind == JsonValueKind.String ? ex.GetString() : null;
            var step = new FixStep
            {
                ActionId = tu.ID, Time = Iso.Now(), Kind = def.Kind == ToolKind.Manual ? "manual" : "action", Tool = tu.Name,
                Title = def.Kind == ToolKind.Manual && input.TryGetProperty("action_id", out var actionId) && actionId.ValueKind == JsonValueKind.String
                    ? FixTools.GetManualAction(actionId.GetString()!).Title : def.Kind == ToolKind.Manual ? "Ação manual indisponível" : def.TitlePt,
                Detail = def.Kind == ToolKind.Manual ? ManualDetail(input) : explanation,
                Risk = def.Kind == ToolKind.Manual ? null : RiskPolicy.Wire(pending.Risk),
                State = "running",
            };
            s.Run.Steps.Add(step);
        }
        if (s.ToolCalls >= MaxToolCalls && ++s.CallsAfterLimit > 3)
        {
            Finish(s, "done", "A correção atingiu o limite de ações. Veja os passos acima.");
            return;
        }
        Save(s);
    }

    /// <summary>Instruções manuais vêm exclusivamente do catálogo local; conteúdo da IA não vira instrução.</summary>
    private static string ManualDetail(JsonElement input)
    {
        if (!input.TryGetProperty("action_id", out var actionId) || actionId.ValueKind != JsonValueKind.String)
            return "Esta ação manual pertence a uma versão anterior do Zeno e foi bloqueada por segurança. Inicie uma nova correção para receber instruções atuais.";
        var action = FixTools.GetManualAction(actionId.GetString()!);
        var sb = new StringBuilder();
        sb.AppendLine(action.Reason).AppendLine();
        for (int i = 0; i < action.Steps.Length; i++) sb.AppendLine($"{i + 1}. {action.Steps[i]}");
        sb.AppendLine().AppendLine("⚠️ " + action.Safety);
        return sb.ToString().Trim();
    }
}

/// <summary>Conversão das exceções do SDK em erros do protocolo (mesmos códigos do crashes.explainAi).</summary>
public static class AiErrors
{
    public static ServiceException? Map(Exception ex, CancellationToken ct) => ex switch
    {
        AnthropicUnauthorizedException => new ServiceException("ai_invalid_key", "A chave da API Claude é inválida ou foi revogada. Atualize-a em Ajustes.", ex),
        AnthropicForbiddenException => new ServiceException("ai_invalid_key", "A chave da API Claude não tem permissão para usar este modelo.", ex),
        AnthropicRateLimitException => new ServiceException("ai_rate_limited", "Limite de uso da API Claude atingido. Tente novamente em alguns minutos.", ex),
        AnthropicIOException or HttpRequestException => new ServiceException("ai_network", "Não foi possível conectar à API Claude. Verifique sua conexão com a internet.", ex),
        OperationCanceledException when !ct.IsCancellationRequested => new ServiceException("ai_network", "A API Claude demorou demais para responder. Tente novamente.", ex),
        Anthropic4xxException => new ServiceException("ai_error", "A API Claude recusou a requisição: " + Secrets.Redact(ex.Message), ex),
        AnthropicServiceException => new ServiceException("ai_error", "A API Claude está indisponível no momento. Tente novamente mais tarde.", ex),
        AnthropicException => new ServiceException("ai_error", "Erro na API Claude: " + Secrets.Redact(ex.Message), ex),
        _ => null,
    };
}
