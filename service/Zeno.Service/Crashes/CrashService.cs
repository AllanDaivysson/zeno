using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Zeno.Service.Data;
using Zeno.Service.Protocol;

namespace Zeno.Service.Crashes;

/// <summary>Registro bruto lido do EventLog (independente da API, para facilitar testes).</summary>
public sealed record RawEvent(
    string Log,
    string Provider,
    int EventId,
    long RecordId,
    DateTime TimeUtc,
    IReadOnlyList<object?> Properties,
    string? Description);

public sealed record RawDump(string Path, DateTime TimeUtc, MinidumpInfo? Info, string? Error);

/// <summary>
/// Detecta crashes a partir do EventLog (System/Application) e dos minidumps, agrupa eventos relacionados,
/// aplica a base de conhecimento local e observa novos eventos em tempo real (EventLogWatcher → "crash.new").
/// </summary>
public sealed partial class CrashService : IDisposable
{
    public const string MinidumpDir = @"C:\Windows\Minidump";

    private const string ProvKernelPower = "Microsoft-Windows-Kernel-Power";
    private const string ProvEventLog = "EventLog";
    private const string ProvBugCheck = "Microsoft-Windows-WER-SystemErrorReporting";
    private const string ProvWhea = "Microsoft-Windows-WHEA-Logger";
    private const string ProvDisplay = "Display";
    private const string ProvWer = "Windows Error Reporting";
    private const string ProvAppError = "Application Error";
    private const string ProvAppHang = "Application Hang";

    private const string SystemIds = "EventID=41 or EventID=6008 or EventID=1001 or EventID=4101 or EventID=17 or EventID=18 or EventID=19 or EventID=47";
    private const string AppIds = "EventID=1000 or EventID=1001 or EventID=1002";

    private readonly IMessageSink _sink;
    private readonly Database? _db;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, CrashEvent> _cache = new();
    private readonly HashSet<string> _notified = new();
    private readonly List<EventLogWatcher> _watchers = new();

    public CrashService(IMessageSink sink, Database? db)
    {
        _sink = sink;
        _db = db;
    }

    // ------------------------------------------------------------------ API

    public List<CrashEvent> List(int days)
    {
        days = Math.Clamp(days, 1, 365);
        var since = DateTime.UtcNow.AddDays(-days);
        var raw = new List<RawEvent>();
        raw.AddRange(ReadLog("System", SystemIds, since));
        raw.AddRange(ReadLog("Application", AppIds, since));
        var dumps = ReadDumps(since);
        var events = Build(raw, dumps);
        foreach (var e in events) Enrich(e);
        lock (_cacheLock)
        {
            foreach (var e in events) _cache[e.Id] = e;
        }
        return events;
    }

    public CrashEvent? Find(string id)
    {
        lock (_cacheLock)
        {
            // O id pode ser de uma versão anterior do mesmo evento agrupado (ex.: notificado antes do 1001 chegar):
            // prefere a versão mais completa (com mais registros).
            var hit = _cache.Values.Where(x => x.Id == id || x.RecordKeys.Contains(id)).OrderByDescending(x => x.RecordKeys.Count).FirstOrDefault();
            if (hit != null) return hit;
        }
        // Não está no cache (ex.: serviço reiniciado): reconstrói a lista de 90 dias.
        return List(90).FirstOrDefault(e => e.Id == id || e.RecordKeys.Contains(id));
    }

    /// <summary>Inicia os watchers e notifica crashes ocorridos desde a última execução (ex.: tela azul → reinício).</summary>
    public void Start()
    {
        foreach (var (log, ids) in new[] { ("System", SystemIds), ("Application", AppIds) })
        {
            try
            {
                var q = new EventLogQuery(log, PathType.LogName, $"*[System[({ids})]]");
                var w = new EventLogWatcher(q);
                w.EventRecordWritten += OnEventWritten;
                w.Enabled = true;
                _watchers.Add(w);
            }
            catch (Exception ex)
            {
                Log.Warn($"EventLogWatcher para {log} indisponível: {ex.Message}");
            }
        }

        Task.Run(NotifySinceLastRun);
    }

    private void NotifySinceLastRun()
    {
        if (_db == null) return;
        try
        {
            var last = _db.GetValue("crashes.lastNotifiedUtc");
            var events = List(7);
            var newest = events.Count > 0 ? events.Max(e => e.TimeUtc) : DateTime.UtcNow;
            if (last != null && DateTime.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var lastUtc))
            {
                foreach (var e in events.Where(e => e.TimeUtc > lastUtc && e.Kind is not ("app_crash" or "app_hang")).OrderBy(e => e.TimeUtc))
                    NotifyOnce(e);
            }
            var mark = newest > DateTime.UtcNow ? newest : DateTime.UtcNow;
            _db.SetValue("crashes.lastNotifiedUtc", Iso.Utc(mark));
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao verificar crashes desde a última execução", ex);
        }
    }

    /// <summary>
    /// Emite "crash.new" uma única vez por crash: se qualquer registro que compõe o evento já foi notificado
    /// (ex.: 41+6008 no início e o 1001 do mesmo crash minutos depois), só atualiza o cache.
    /// </summary>
    internal bool NotifyOnce(CrashEvent e)
    {
        var keys = e.RecordKeys.Count > 0 ? e.RecordKeys : new[] { e.Id };
        lock (_cacheLock)
        {
            _cache[e.Id] = e;
            bool already = keys.Any(_notified.Contains) || _notified.Contains(e.Id);
            foreach (var k in keys) _notified.Add(k);
            _notified.Add(e.Id);
            if (already) return false;
        }
        _sink.Emit("crash.new", e);
        return true;
    }

    private void OnEventWritten(object? sender, EventRecordWrittenEventArgs args)
    {
        try
        {
            using var rec = args.EventRecord;
            if (rec == null) return;
            var raw = ToRaw(rec);
            if (raw == null) return;
            var key = RecordKey(raw);
            CrashEvent? grouped = null;
            if (IsGroupable(raw))
            {
                // 41/6008/1001 do mesmo crash chegam separados: monta o evento com os registros vizinhos (e o minidump).
                grouped = List(2).FirstOrDefault(e => e.RecordKeys.Contains(key));
            }
            var built = grouped != null ? new List<CrashEvent> { grouped } : Build(new[] { raw }, Array.Empty<RawDump>());
            foreach (var e in built)
            {
                if (grouped == null) Enrich(e);
                NotifyOnce(e);
            }
            _db?.SetValue("crashes.lastNotifiedUtc", Iso.Now());
        }
        catch (Exception ex)
        {
            Log.Error("Erro processando evento em tempo real", ex);
        }
    }

    private static bool IsGroupable(RawEvent r) =>
        r.Log.Equals("System", StringComparison.OrdinalIgnoreCase)
        && ((r.EventId == 41 && r.Provider == ProvKernelPower) || (r.EventId == 6008 && r.Provider == ProvEventLog) || (r.EventId == 1001 && r.Provider == ProvBugCheck));

    private static string RecordKey(RawEvent r) =>
        (r.Log.Equals("Application", StringComparison.OrdinalIgnoreCase) ? "app-" : "sys-") + r.RecordId.ToString(CultureInfo.InvariantCulture);

    private static string DumpKey(RawDump d) => "dmp-" + Path.GetFileNameWithoutExtension(d.Path);

    // ------------------------------------------------------------------ leitura

    private static IEnumerable<RawEvent> ReadLog(string log, string ids, DateTime since)
    {
        long ms = Math.Max(1, (long)(DateTime.UtcNow - since).TotalMilliseconds);
        var query = new EventLogQuery(log, PathType.LogName, $"*[System[({ids}) and TimeCreated[timediff(@SystemTime) <= {ms}]]]")
        {
            ReverseDirection = true,
        };
        var list = new List<RawEvent>();
        try
        {
            using var reader = new EventLogReader(query);
            for (var rec = reader.ReadEvent(); rec != null; rec = reader.ReadEvent())
            {
                using (rec)
                {
                    var r = ToRaw(rec);
                    if (r != null) list.Add(r);
                }
                if (list.Count >= 2000) break;
            }
        }
        catch (EventLogException ex)
        {
            Log.Warn($"Leitura do log {log} falhou: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Warn($"Sem permissão para ler o log {log}: {ex.Message}");
        }
        return list;
    }

    private static RawEvent? ToRaw(EventRecord rec)
    {
        var provider = rec.ProviderName ?? "";
        int id = rec.Id;
        if (!IsRelevant(rec.LogName ?? "", provider, id)) return null;
        string? desc = null;
        try
        {
            desc = rec.FormatDescription();
        }
        catch (EventLogException)
        {
            // Mensagem do provedor indisponível: as propriedades brutas continuam no "raw".
        }
        var props = rec.Properties.Select(p => p.Value).ToList();
        var time = rec.TimeCreated?.ToUniversalTime() ?? DateTime.UtcNow;
        return new RawEvent(rec.LogName ?? "", provider, id, rec.RecordId ?? 0, time, props, desc);
    }

    public static bool IsRelevant(string log, string provider, int id)
    {
        if (log.Equals("Application", StringComparison.OrdinalIgnoreCase))
        {
            return (id == 1000 && provider == ProvAppError)
                   || (id == 1002 && provider == ProvAppHang)
                   || (id == 1001 && provider == ProvWer);
        }
        return id switch
        {
            41 => provider == ProvKernelPower,
            6008 => provider == ProvEventLog,
            1001 => provider == ProvBugCheck,
            4101 => provider == ProvDisplay,
            17 or 18 or 19 or 47 => provider == ProvWhea,
            _ => false,
        };
    }

    private static List<RawDump> ReadDumps(DateTime since)
    {
        var list = new List<RawDump>();
        try
        {
            if (!Directory.Exists(MinidumpDir)) return list;
            foreach (var f in Directory.EnumerateFiles(MinidumpDir, "*.dmp"))
            {
                var t = File.GetLastWriteTimeUtc(f);
                if (t < since) continue;
                try
                {
                    list.Add(new RawDump(f, t, MinidumpParser.ParseFile(f), null));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    list.Add(new RawDump(f, t, null, ex.Message));
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            Log.Warn("Sem permissão para listar C:\\Windows\\Minidump (requer administrador).");
        }
        catch (IOException ex)
        {
            Log.Warn("Falha ao listar minidumps: " + ex.Message);
        }
        return list;
    }

    // ------------------------------------------------------------------ montagem / agrupamento

    private sealed class Group
    {
        public required string Kind;
        public RawEvent? Primary;
        public RawEvent? Bug1001;
        public RawEvent? Power41;
        public RawEvent? Unexpected6008;
        public RawDump? Dump;
        public uint? BugCheck;
        public string? BugParams;

        public DateTime Anchor => Power41?.TimeUtc ?? Bug1001?.TimeUtc ?? Unexpected6008?.TimeUtc ?? Dump?.TimeUtc ?? Primary!.TimeUtc;
    }

    [GeneratedRegex(@"0x([0-9a-fA-F]{1,8})\s*\(([^)]*)\)")]
    private static partial Regex BugCheckRegex();

    /// <summary>Agrupa registros brutos em CrashEvents (sem enriquecimento). Público para testes.</summary>
    public static List<CrashEvent> Build(IEnumerable<RawEvent> rawEvents, IEnumerable<RawDump> rawDumps)
    {
        var raw = rawEvents.OrderBy(r => r.TimeUtc).ToList();
        var dumps = rawDumps.OrderBy(d => d.TimeUtc).ToList();
        var groups = new List<Group>();
        var result = new List<CrashEvent>();

        // 1) Telas azuis registradas pelo WER (System/1001), com minidump correspondente (±2 min ou mesmo caminho).
        var usedDumps = new HashSet<RawDump>();
        foreach (var b in raw.Where(r => r.EventId == 1001 && r.Provider == ProvBugCheck))
        {
            var g = new Group { Kind = "bsod", Primary = b, Bug1001 = b };
            var p0 = Prop(b, 0);
            var m = BugCheckRegex().Match(p0);
            if (m.Success && KnowledgeBase.TryParseCode(m.Groups[1].Value, out var code))
            {
                g.BugCheck = code;
                g.BugParams = m.Groups[2].Value.Trim();
            }
            var dumpPath = Prop(b, 1);
            var dump = dumps.FirstOrDefault(d => !usedDumps.Contains(d) &&
                (string.Equals(Path.GetFileName(d.Path), Path.GetFileName(dumpPath), StringComparison.OrdinalIgnoreCase)
                 || Math.Abs((d.TimeUtc - b.TimeUtc).TotalMinutes) <= 2));
            if (dump != null)
            {
                usedDumps.Add(dump);
                g.Dump = dump;
                if (g.BugCheck == null && dump.Info != null) g.BugCheck = dump.Info.BugCheckCode;
                if (g.BugParams == null && dump.Info != null) g.BugParams = MinidumpParser.FormatParams(dump.Info);
            }
            groups.Add(g);
        }

        // 2) Minidumps sem evento 1001.
        foreach (var d in dumps.Where(d => !usedDumps.Contains(d)))
        {
            groups.Add(new Group
            {
                Kind = "bsod",
                Dump = d,
                BugCheck = d.Info?.BugCheckCode,
                BugParams = d.Info != null ? MinidumpParser.FormatParams(d.Info) : null,
            });
        }

        // 3) Kernel-Power 41: com bugcheck → junta à tela azul correspondente (ou cria uma); sem → desligamento inesperado.
        foreach (var k in raw.Where(r => r.EventId == 41 && r.Provider == ProvKernelPower))
        {
            uint bc = (uint)PropLong(k, 0);
            if (bc != 0)
            {
                var g = groups.FirstOrDefault(x => x.Kind == "bsod" && x.Power41 == null && (x.BugCheck == null || x.BugCheck == bc)
                                                   && Math.Abs((x.Anchor - k.TimeUtc).TotalMinutes) <= 30);
                if (g == null)
                {
                    g = new Group { Kind = "bsod", Primary = k, BugCheck = bc };
                    groups.Add(g);
                }
                g.Power41 = k;
                g.BugCheck ??= bc;
                if (g.BugParams == null)
                {
                    g.BugParams = string.Join(", ", Enumerable.Range(1, 4).Select(i => $"0x{unchecked((ulong)PropLong(k, i)):X16}"));
                }
            }
            else
            {
                groups.Add(new Group { Kind = "unexpected_shutdown", Primary = k, Power41 = k });
            }
        }

        // 4) EventLog 6008: mesmo boot que um 41 (±5 min) ou uma tela azul → mesmo evento; senão evento próprio.
        foreach (var u in raw.Where(r => r.EventId == 6008 && r.Provider == ProvEventLog))
        {
            var g = groups.Where(x => x.Unexpected6008 == null && x.Kind is "unexpected_shutdown" or "bsod")
                          .OrderBy(x => Math.Abs((x.Anchor - u.TimeUtc).TotalSeconds))
                          .FirstOrDefault(x => Math.Abs((x.Anchor - u.TimeUtc).TotalMinutes) <= 5);
            if (g != null) g.Unexpected6008 = u;
            else groups.Add(new Group { Kind = "unexpected_shutdown", Primary = u, Unexpected6008 = u });
        }

        foreach (var g in groups) result.Add(FromGroup(g));

        // 5) Eventos independentes.
        foreach (var r in raw)
        {
            var e = r switch
            {
                { EventId: 4101, Provider: ProvDisplay } => FromTdr(r),
                { EventId: 17 or 18 or 19 or 47, Provider: ProvWhea } => FromWhea(r),
                { EventId: 1001, Provider: ProvWer } => FromWer(r),
                { EventId: 1000, Provider: ProvAppError } => FromAppCrash(r),
                { EventId: 1002, Provider: ProvAppHang } => FromAppHang(r),
                _ => null,
            };
            if (e != null) result.Add(e);
        }

        return result.OrderByDescending(e => e.TimeUtc).ToList();
    }

    private static string Prop(RawEvent r, int i) => i < r.Properties.Count ? r.Properties[i]?.ToString()?.Trim() ?? "" : "";

    private static long PropLong(RawEvent r, int i)
    {
        if (i >= r.Properties.Count || r.Properties[i] is not { } v) return 0;
        try
        {
            return v switch
            {
                ulong u => unchecked((long)u),
                _ => Convert.ToInt64(v, CultureInfo.InvariantCulture),
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return 0;
        }
    }

    /// <summary>
    /// O evento 6008 traz, na propriedade 7, dois SYSTEMTIME (16 bytes cada): hora local e hora UTC do desligamento
    /// anterior. Usa o UTC se for plausível (até 7 dias antes do registro).
    /// </summary>
    public static DateTime? ShutdownTimeFrom6008(RawEvent u)
    {
        if (u.Properties.Count <= 7 || u.Properties[7] is not byte[] b || b.Length < 32) return null;
        try
        {
            int year = BitConverter.ToUInt16(b, 16), month = BitConverter.ToUInt16(b, 18), day = BitConverter.ToUInt16(b, 22);
            int hour = BitConverter.ToUInt16(b, 24), min = BitConverter.ToUInt16(b, 26), sec = BitConverter.ToUInt16(b, 28), ms = BitConverter.ToUInt16(b, 30);
            var t = new DateTime(year, month, day, hour, min, sec, Math.Min(ms, (ushort)999), DateTimeKind.Utc);
            if (t <= u.TimeUtc && u.TimeUtc - t <= TimeSpan.FromDays(7)) return t;
        }
        catch (ArgumentOutOfRangeException)
        {
            // SYSTEMTIME inválido.
        }
        return null;
    }

    private static string RawText(RawEvent r)
    {
        var sb = new StringBuilder();
        sb.Append($"[{r.Log}] {r.Provider} — evento {r.EventId} — {Iso.Utc(r.TimeUtc)} (registro {r.RecordId})\n");
        if (!string.IsNullOrWhiteSpace(r.Description)) sb.Append(r.Description.Trim()).Append('\n');
        if (r.Properties.Count > 0)
        {
            sb.Append("Propriedades: ");
            sb.Append(string.Join(" | ", r.Properties.Select((p, i) => $"[{i}] {FormatProp(p)}")));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string FormatProp(object? p) => p switch
    {
        null => "",
        byte[] b => b.Length > 64 ? Convert.ToHexString(b, 0, 64) + "…" : Convert.ToHexString(b),
        _ => p.ToString()?.Replace("\u200e", "") ?? "",
    };

    private static CrashEvent FromGroup(Group g)
    {
        var raw = new StringBuilder();
        var sources = new List<string>();
        foreach (var r in new[] { g.Bug1001, g.Power41, g.Unexpected6008 })
        {
            if (r == null) continue;
            sources.Add($"EventLog {r.Log}/{r.EventId}");
            raw.Append(RawText(r)).Append('\n');
        }
        if (g.Dump != null)
        {
            sources.Add($"Minidump {g.Dump.Path}");
            raw.Append($"Minidump: {g.Dump.Path} ({Iso.Utc(g.Dump.TimeUtc)})\n");
            if (g.Dump.Info != null)
                raw.Append($"BugCheckCode: {KnowledgeBase.FormatCode(g.Dump.Info.BugCheckCode)}  Parâmetros: {MinidumpParser.FormatParams(g.Dump.Info)}  Versão: {g.Dump.Info.MajorVersion}.{g.Dump.Info.MinorVersion}\n");
            else if (g.Dump.Error != null)
                raw.Append($"Não foi possível ler o minidump: {g.Dump.Error}\n");
            else
                raw.Append("Cabeçalho do minidump não reconhecido.\n");
        }

        // Horário real do desligamento (6008) é mais preciso que o horário do registro (feito no boot seguinte).
        var shutdownAt = g.Unexpected6008 != null ? ShutdownTimeFrom6008(g.Unexpected6008) : null;
        var time = shutdownAt ?? (g.Dump?.TimeUtc ?? g.Anchor);
        if (shutdownAt == null && g.Dump == null) time = g.Anchor;

        string id = g.Bug1001 != null ? RecordKey(g.Bug1001)
                  : g.Power41 != null ? RecordKey(g.Power41)
                  : g.Unexpected6008 != null ? RecordKey(g.Unexpected6008)
                  : DumpKey(g.Dump!);
        var keys = new[] { g.Bug1001, g.Power41, g.Unexpected6008 }.Where(r => r != null).Select(r => RecordKey(r!)).ToList();
        if (g.Dump != null) keys.Add(DumpKey(g.Dump));

        if (g.Kind == "bsod")
        {
            uint code = g.BugCheck ?? 0;
            var kb = g.BugCheck.HasValue ? KnowledgeBase.ForBugCheck(code) : null;
            var title = kb != null ? $"Tela azul: {kb.Name}" : "Tela azul (código não identificado)";
            var summary = kb != null ? kb.Summary : "O Windows parou com uma tela azul, mas não foi possível ler o código do erro (o minidump pode estar inacessível sem permissão de administrador).";
            if (g.BugParams != null) raw.Append($"Parâmetros do bugcheck: {g.BugParams}\n");
            if (shutdownAt != null && g.Power41 != null)
                summary += $" O computador reiniciou e voltou a ligar às {g.Power41.TimeUtc.ToLocalTime():HH:mm}.";
            return new CrashEvent
            {
                Id = id,
                Time = Iso.Utc(time),
                TimeUtc = time,
                Kind = "bsod",
                Title = title,
                Severity = "critical",
                Code = g.BugCheck.HasValue ? KnowledgeBase.FormatCode(code) : null,
                Source = string.Join(" + ", sources),
                Summary = summary,
                Causes = kb?.Causes ?? new[] { "Driver com problema", "Instabilidade de hardware" },
                Solutions = kb?.Solutions ?? KnowledgeBase.ForBugCheck(0).Solutions,
                Raw = raw.ToString().TrimEnd(),
                RecordKeys = keys,
            };
        }

        // Desligamento inesperado (41 sem bugcheck e/ou 6008).
        var entry = g.Power41 != null ? KnowledgeBase.KernelPowerNoBugcheck : KnowledgeBase.UnexpectedShutdown;
        var sum = entry.Summary;
        if (shutdownAt != null)
        {
            sum += $" O último registro de funcionamento foi às {shutdownAt.Value.ToLocalTime():HH:mm:ss}";
            if (g.Power41 != null) sum += $" e o PC voltou a ligar às {g.Power41.TimeUtc.ToLocalTime():HH:mm:ss}";
            sum += ".";
        }
        return new CrashEvent
        {
            Id = id,
            Time = Iso.Utc(time),
            TimeUtc = time,
            Kind = "unexpected_shutdown",
            Title = entry.ShortTitle,
            Severity = "critical",
            Source = string.Join(" + ", sources),
            Summary = sum,
            Causes = entry.Causes,
            Solutions = entry.Solutions,
            Raw = raw.ToString().TrimEnd(),
            RecordKeys = keys,
        };
    }

    private static CrashEvent FromTdr(RawEvent r)
    {
        var driver = Prop(r, 0);
        string? module = string.IsNullOrWhiteSpace(driver) ? null : (driver.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) ? driver : driver + ".sys");
        var kb = KnowledgeBase.Tdr;
        return new CrashEvent
        {
            Id = $"sys-{r.RecordId}",
            Time = Iso.Utc(r.TimeUtc),
            TimeUtc = r.TimeUtc,
            Kind = "gpu_driver_reset",
            Title = "Reset do driver de vídeo" + (module != null ? $" ({module})" : ""),
            Severity = "warning",
            Module = module,
            Source = $"EventLog System/{r.EventId}",
            Summary = kb.Summary,
            Causes = kb.Causes,
            Solutions = kb.Solutions,
            Raw = RawText(r).TrimEnd(),
        };
    }

    private static CrashEvent FromWhea(RawEvent r)
    {
        var kb = KnowledgeBase.Whea(r.EventId);
        return new CrashEvent
        {
            Id = $"sys-{r.RecordId}",
            Time = Iso.Utc(r.TimeUtc),
            TimeUtc = r.TimeUtc,
            Kind = "hardware_error",
            Title = kb.ShortTitle + $" (WHEA {r.EventId})",
            Severity = r.EventId == 18 ? "critical" : "warning",
            Source = $"EventLog System/{r.EventId}",
            Summary = kb.Summary,
            Causes = kb.Causes,
            Solutions = kb.Solutions,
            Raw = RawText(r).TrimEnd(),
        };
    }

    /// <summary>
    /// WER (Application/1001): propriedades [2] = nome do evento, [5] = P1. Só LiveKernelEvent interessa aqui;
    /// falhas de aplicativos já vêm pelo evento 1000 e telas azuis pelo System/1001.
    /// </summary>
    private static CrashEvent? FromWer(RawEvent r)
    {
        if (!string.Equals(Prop(r, 2), "LiveKernelEvent", StringComparison.OrdinalIgnoreCase)) return null;
        var code = Prop(r, 5);
        if (string.IsNullOrEmpty(code)) code = "?";
        var kb = KnowledgeBase.LiveKernel(code);
        bool gpu = KnowledgeBase.IsGpuLiveKernel(code);
        return new CrashEvent
        {
            Id = $"app-{r.RecordId}",
            Time = Iso.Utc(r.TimeUtc),
            TimeUtc = r.TimeUtc,
            Kind = gpu ? "gpu_driver_reset" : "hardware_error",
            Title = kb.ShortTitle,
            Severity = "warning",
            Code = KnowledgeBase.TryParseCode(code, out var c) ? KnowledgeBase.FormatCode(c) : null,
            Source = $"EventLog Application/{r.EventId} (LiveKernelEvent)",
            Summary = kb.Summary,
            Causes = kb.Causes,
            Solutions = kb.Solutions,
            Raw = RawText(r).TrimEnd(),
        };
    }

    /// <summary>Application Error 1000: [0] app, [1] versão, [3] módulo, [4] versão do módulo, [6] código da exceção, [7] offset.</summary>
    private static CrashEvent FromAppCrash(RawEvent r)
    {
        var app = Prop(r, 0);
        if (string.IsNullOrEmpty(app)) app = "Aplicativo desconhecido";
        var module = Prop(r, 3);
        var exc = Prop(r, 6);
        string? code = KnowledgeBase.TryParseCode(exc, out var c) ? KnowledgeBase.FormatCode(c) : null;
        var kb = KnowledgeBase.AppCrash(app, string.IsNullOrEmpty(module) ? null : module, exc);
        return new CrashEvent
        {
            Id = $"app-{r.RecordId}",
            Time = Iso.Utc(r.TimeUtc),
            TimeUtc = r.TimeUtc,
            Kind = "app_crash",
            Title = kb.ShortTitle,
            Severity = "warning",
            Code = code,
            Module = string.IsNullOrEmpty(module) ? null : module,
            Source = $"EventLog Application/{r.EventId}",
            Summary = kb.Summary,
            Causes = kb.Causes,
            Solutions = kb.Solutions,
            Raw = RawText(r).TrimEnd(),
        };
    }

    private static CrashEvent FromAppHang(RawEvent r)
    {
        var app = Prop(r, 0);
        if (string.IsNullOrEmpty(app)) app = "Aplicativo desconhecido";
        var kb = KnowledgeBase.AppHang(app);
        return new CrashEvent
        {
            Id = $"app-{r.RecordId}",
            Time = Iso.Utc(r.TimeUtc),
            TimeUtc = r.TimeUtc,
            Kind = "app_hang",
            Title = kb.ShortTitle,
            Severity = "info",
            Module = app,
            Source = $"EventLog Application/{r.EventId}",
            Summary = kb.Summary,
            Causes = kb.Causes,
            Solutions = kb.Solutions,
            Raw = RawText(r).TrimEnd(),
        };
    }

    // ------------------------------------------------------------------ enriquecimento com dados reais

    /// <summary>Acrescenta ao resumo as temperaturas máximas registradas pelo Zeno nos 10 min anteriores ao evento.</summary>
    private void Enrich(CrashEvent e)
    {
        if (_db == null || e.Kind is "app_hang") return;
        try
        {
            var (cpu, gpu, count) = _db.MaxTemps(e.TimeUtc.AddMinutes(-10), e.TimeUtc.AddMinutes(1));
            if (count == 0 || (cpu == null && gpu == null)) return;
            var parts = new List<string>();
            if (cpu != null) parts.Add($"a CPU chegou a {cpu.Value:0} °C");
            if (gpu != null) parts.Add($"a GPU chegou a {gpu.Value:0} °C");
            e.Summary += $" Nos 10 minutos anteriores, segundo o histórico do Zeno, {string.Join(" e ", parts)}.";
            bool hot = cpu >= 90 || gpu >= 85;
            if (hot)
            {
                e.Summary += " Essas temperaturas são altas e podem ter contribuído para o problema.";
                e.Causes = new[] { "Temperatura alta registrada pelo Zeno pouco antes do evento" }.Concat(e.Causes).ToList();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Enriquecimento com histórico falhou: " + ex.Message);
        }
    }

    public void Dispose()
    {
        foreach (var w in _watchers)
        {
            try
            {
                w.Enabled = false;
                w.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn("Fechando EventLogWatcher: " + ex.Message);
            }
        }
        _watchers.Clear();
    }
}
