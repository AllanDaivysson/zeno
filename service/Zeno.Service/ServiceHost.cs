using System.Reflection;
using System.Text.Json;
using Zeno.Service.Crashes;
using Zeno.Service.Data;
using Zeno.Service.Drivers;
using Zeno.Service.Fix;
using Zeno.Service.Gpu;
using Zeno.Service.Health;
using Zeno.Service.Optimize;
using Zeno.Service.Games;
using Zeno.Service.Hardware;
using Zeno.Service.Protocol;

namespace Zeno.Service;

/// <summary>Cria os serviços, registra os métodos do protocolo e coordena o encerramento.</summary>
public sealed class ServiceHost : IDisposable
{
    public static readonly int[] HistoryHours = { 1, 6, 24, 168 };

    private readonly CancellationTokenSource _shutdown = new();
    private readonly IMessageSink _sink;
    private readonly SettingsStore _settings;
    private readonly Database _db;
    private readonly SystemInfoProvider _sys = new();
    private readonly SensorService _sensors;
    private readonly CrashService _crashes;
    private readonly AiExplainer _ai;
    private readonly DriverService _drivers;
    private readonly GameCaptureService _games;
    private readonly GameArt _art;
    private readonly RtssOsd _rtss;
    private readonly ActionLog _actions;
    private readonly GpuDriverService _gpu;
    private readonly HealthService _health;
    private readonly GameModeService _gameMode;
    private readonly StartupService _startup;
    private readonly NetService _net;
    private readonly SpeedTest _speed;
    private readonly Routes.RouteService _routes;
    private readonly FixService _fix;

    public Router Router { get; }

    public static string Version =>
        typeof(ServiceHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(ServiceHost).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    public ServiceMode Mode { get; }

    public ServiceHost(IMessageSink sink, string dataDir, string? presentMonPath, ServiceMode mode = ServiceMode.Full)
    {
        Mode = mode;
        _sink = sink;
        _settings = new SettingsStore(dataDir);
        _db = new Database(Path.Combine(dataDir, "zeno.db"));
        _sensors = new SensorService(sink, _settings, _db, _sys);
        _crashes = new CrashService(sink, _db);
        _ai = new AiExplainer(_settings);
        _drivers = new DriverService(sink);
        _games = new GameCaptureService(sink, _sensors, _db, presentMonPath);
        _art = new GameArt(_db);
        _games.SessionStarted = (proc, pid) => _art.Remember(proc, pid);
        _rtss = new RtssOsd(_settings, _sensors, _games);
        var dbPath = Path.Combine(dataDir, "zeno.db");
        _actions = new ActionLog(dbPath, dataDir);
        _gpu = new GpuDriverService(sink, _actions, dataDir);
        _health = new HealthService(_actions);
        _gameMode = new GameModeService(_db, _actions);
        _startup = new StartupService(_actions);
        _net = new NetService(sink, _db, _actions);
        _speed = new SpeedTest(sink, _db);
        _routes = new Routes.RouteService(sink, _db);
        var tools = new FixTools(_crashes, _sys, _db, _health, _gpu, _startup, _actions);
        _fix = new FixService(sink, _settings, _crashes, _sys, tools, _health, dbPath, _shutdown.Token, allowMutations: mode != ServiceMode.Monitor)
        {
            SingleActionMode = mode == ServiceMode.Operation,
        };
        Router = new Router(sink, _shutdown.Token, mode);
        Register();
    }

    /// <summary>Texto da confirmação nativa do auxiliar para esta requisição.</summary>
    public string DescribeOperation(string method, System.Text.Json.JsonElement? prms) =>
        OperationPrompt.Build(method, prms, (run, act) => _fix.Describe(run, act), id => _actions.VerifiedTitle(id));

    public void Start()
    {
        _sensors.Start();
        _crashes.Start();
        // Aquece o cache de informações do sistema (WMI é lento na primeira consulta).
        _ = _sys.GetAsync();
        // v2: conclui a limpeza com DDU do último boot e retoma correções com IA interrompidas.
        _ = Task.Run(async () =>
        {
            try
            {
                await _gpu.ResumeAfterBootAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error("Retomada do DDU", ex);
            }
            try
            {
                _fix.ResumeAll();
            }
            catch (Exception ex)
            {
                Log.Error("Retomada das correções com IA", ex);
            }
        });
    }

    private void Register()
    {
        var r = Router;
        r.Register("app.ping", _ => new { version = Version });

        r.Register("system.info", async _ => await _sys.GetAsync().ConfigureAwait(false));

        r.Register("sensors.snapshot", _ => _sensors.Snapshot());

        r.Register("sensors.history", ctx =>
        {
            var metric = ctx.GetString("metric") ?? throw new ServiceException("invalid_params", "Informe a métrica (cpuTemp, gpuTemp, cpuLoad, gpuLoad ou ramLoad).");
            var hours = ctx.GetInt("hours") ?? 1;
            if (!HistoryHours.Contains(hours)) throw new ServiceException("invalid_params", "Período inválido: use 1, 6, 24 ou 168 horas.");
            return new { points = _db.History(metric, hours) };
        });

        r.Register("crashes.list", async ctx =>
        {
            int days = ctx.GetInt("days") ?? 30;
            var events = await Task.Run(() => _crashes.List(days), ctx.Cancellation).ConfigureAwait(false);
            return new { events };
        });

        r.Register("crashes.explainAi", async ctx =>
        {
            var id = ctx.GetString("id") ?? throw new ServiceException("invalid_params", "Informe o id do crash.");
            if (_settings.GetAiKey() == null)
                throw new ServiceException("ai_not_configured", "Configure sua chave da API Claude em Ajustes para usar a explicação com IA.");
            var crash = await Task.Run(() => _crashes.Find(id), ctx.Cancellation).ConfigureAwait(false)
                        ?? throw new ServiceException("not_found", "Evento de crash não encontrado.");
            SystemInfo? sys = null;
            try
            {
                sys = await _sys.GetAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn("system.info indisponível para a IA: " + ex.Message);
            }
            (double?, double?, int)? near = null;
            try
            {
                near = _db.MaxTemps(crash.TimeUtc.AddMinutes(-10), crash.TimeUtc.AddMinutes(1));
            }
            catch (Exception ex)
            {
                Log.Warn("Histórico indisponível para a IA: " + ex.Message);
            }
            var prompt = AiExplainer.BuildPrompt(crash, sys, _sensors.Latest, near);
            var md = await _ai.ExplainAsync(prompt, ctx.Cancellation).ConfigureAwait(false);
            return new { markdown = md };
        });

        r.Register("drivers.scan", async ctx => await _drivers.ScanAsync(ctx.Cancellation).ConfigureAwait(false));

        r.Register("drivers.install", async ctx =>
        {
            var p = ctx.RequireObject();
            if (!p.TryGetProperty("updateIds", out var idsEl) || idsEl.ValueKind != JsonValueKind.Array)
                throw new ServiceException("invalid_params", "Informe updateIds (lista de atualizações).");
            var ids = idsEl.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Distinct().ToList();
            bool restore = ctx.GetBool("createRestorePoint") ?? true;
            return await _drivers.InstallAsync(ids, restore, ctx.Cancellation).ConfigureAwait(false);
        });

        r.Register("games.start", _ =>
        {
            _games.Start();
            return new { ok = true };
        });
        r.Register("games.stop", _ =>
        {
            _games.Stop();
            return new { ok = true };
        });
        r.Register("games.sessions", _ => new { sessions = _games.Sessions() });
        r.Register("games.art", async ctx =>
        {
            var procs = StringList(ctx, "processes") ?? throw new ServiceException("invalid_params", "Informe processes (lista).");
            return new { items = await Task.Run(() => _art.Get(procs).Values.ToList(), ctx.Cancellation).ConfigureAwait(false) };
        });

        r.Register("rtss.status", _ => RtssOsd.Status());
        r.Register("rtss.setEnabled", ctx =>
        {
            var enabled = ctx.GetBool("enabled") ?? throw new ServiceException("invalid_params", "Informe enabled (true/false).");
            _rtss.SetEnabled(enabled);
            return new { ok = true };
        });

        r.Register("settings.get", _ => _settings.Get());
        r.Register("settings.set", ctx => _settings.Apply(ctx.RequireObject()));

        // ------------------------------------------------------------------ v2

        r.Register("gpu.versions", async ctx => await _gpu.VersionsAsync(ctx.Cancellation).ConfigureAwait(false));
        r.Register("gpu.installVersion", async ctx =>
        {
            var id = ctx.GetString("id") ?? throw new ServiceException("invalid_params", "Informe o id da versão.");
            return await _gpu.InstallVersionAsync(id, ctx.GetBool("createRestorePoint") ?? true, "user", ctx.Cancellation).ConfigureAwait(false);
        });
        r.Register("gpu.ddu.status", _ => _gpu.DduStatus());
        r.Register("gpu.ddu.cancel", async ctx => await _gpu.DduCancelAsync("user", ctx.Cancellation).ConfigureAwait(false));
        r.Register("gpu.ddu.prepare", async ctx => await _gpu.DduPrepareAsync(ctx.Cancellation).ConfigureAwait(false));
        r.Register("gpu.ddu.run", async ctx =>
        {
            var vendor = ctx.GetString("vendor") ?? throw new ServiceException("invalid_params", "Informe o fabricante (amd, nvidia ou intel).");
            return await _gpu.DduRunAsync(vendor, ctx.GetString("afterwards") ?? "none", ctx.GetString("versionId"),
                ctx.GetBool("createRestorePoint") ?? true, ctx.GetBool("restartNow") ?? false, "user", ctx.Cancellation).ConfigureAwait(false);
        });
        r.Register("system.restart", async ctx =>
        {
            var delay = ctx.GetInt("delaySec") ?? 10;
            if (delay is < 0 or > 600) throw new ServiceException("invalid_params", "delaySec precisa estar entre 0 e 600 segundos.");
            var id = _actions.Begin("user", "system.restart", "Reiniciar o PC", new { delaySec = delay }, null);
            var res = await GpuDriverService.RestartAsync(delay, ctx.Cancellation).ConfigureAwait(false);
            _actions.Complete(id, $"Reinício em {delay} s.");
            return res;
        });

        r.Register("fix.start", async ctx =>
            await _fix.StartAsync(ctx.GetString("crashId") ?? throw new ServiceException("invalid_params", "Informe o crashId."), ctx.Cancellation).ConfigureAwait(false));
        if (Mode == ServiceMode.Operation)
        {
            // Auxiliar elevado: aprova e executa aqui mesmo; recusar é por fix.reject (sem UAC).
            r.Register("fix.approve", async ctx =>
            {
                if (ctx.GetBool("approved") != true) throw new ServiceException("invalid_params", "Para recusar, use fix.reject.");
                return await _fix.ApproveAndRunAsync(Req(ctx, "runId"), Req(ctx, "actionId"),
                    ctx.GetBool("withoutRestorePoint") ?? false, ctx.GetBool("acceptRecentRestorePoint") ?? false).ConfigureAwait(false);
            });
        }
        else
        {
            r.Register("fix.approve", ctx => _fix.Approve(Req(ctx, "runId"), Req(ctx, "actionId"),
                ctx.GetBool("approved") ?? throw new ServiceException("invalid_params", "Informe approved (true/false)."),
                ctx.GetBool("withoutRestorePoint") ?? false,
                ctx.GetBool("acceptRecentRestorePoint") ?? false));
        }
        r.Register("fix.reject", ctx => _fix.Reject(Req(ctx, "runId"), Req(ctx, "actionId")));
        r.Register("fix.resume", ctx => _fix.Resume(Req(ctx, "runId")));
        r.Register("app.installMonitor", async ctx =>
            await Task.Run(() => SystemOps.MonitorTask.Install(AppContext.BaseDirectory), ctx.Cancellation).ConfigureAwait(false));
        r.Register("fix.manualDone", ctx => _fix.ManualDone(Req(ctx, "runId"), Req(ctx, "actionId"), Req(ctx, "result"), ctx.GetString("note")));
        r.Register("fix.cancel", ctx => _fix.Cancel(Req(ctx, "runId")));
        r.Register("fix.get", ctx => _fix.Get(Req(ctx, "runId")));
        r.Register("fix.list", ctx => _fix.List(ctx.GetString("crashId")));

        r.Register("health.disks", async ctx => await Task.Run(_health.Disks, ctx.Cancellation).ConfigureAwait(false));
        r.Register("health.memtest.schedule", async ctx =>
            await _health.ScheduleMemtestAsync(ctx.GetBool("restartNow") ?? false, "user", ctx.Cancellation).ConfigureAwait(false));
        r.Register("health.memtest.results", _ => _health.MemtestResults());

        r.Register("gamemode.status", async ctx => await Task.Run(_gameMode.Status, ctx.Cancellation).ConfigureAwait(false));
        r.Register("gamemode.apply", async ctx =>
        {
            var items = StringList(ctx, "items") ?? throw new ServiceException("invalid_params", "Informe items (lista).");
            var close = StringList(ctx, "closeApps") ?? new List<string>();
            return await Task.Run(() => _gameMode.Apply(items, close, "user"), ctx.Cancellation).ConfigureAwait(false);
        });
        r.Register("gamemode.revert", async ctx => await Task.Run(() => _gameMode.Revert("user"), ctx.Cancellation).ConfigureAwait(false));

        r.Register("startup.list", async ctx => await Task.Run(_startup.List, ctx.Cancellation).ConfigureAwait(false));
        r.Register("startup.setEnabled", async ctx =>
        {
            var id = Req(ctx, "id");
            var en = ctx.GetBool("enabled") ?? throw new ServiceException("invalid_params", "Informe enabled (true/false).");
            return await Task.Run(() => _startup.SetEnabled(id, en, "user"), ctx.Cancellation).ConfigureAwait(false);
        });

        r.Register("net.ping", async ctx => await _net.PingAsync(StringList(ctx, "targets"), ctx.Cancellation).ConfigureAwait(false));
        r.Register("net.dns.benchmark", async ctx => await _net.BenchmarkAsync(ctx.Cancellation).ConfigureAwait(false));
        r.Register("net.dns.set", async ctx => await _net.SetDnsAsync(Req(ctx, "provider"), "user", ctx.Cancellation).ConfigureAwait(false));
        r.Register("net.speedtest", async ctx => await _speed.RunAsync(ctx.Cancellation).ConfigureAwait(false));
        r.Register("net.speedtest.history", _ => new { results = _speed.History() });
        r.Register("routes.servers", async ctx => await Task.Run(() => _routes.Servers(ctx.GetString("process")), ctx.Cancellation).ConfigureAwait(false));
        r.Register("routes.ping", async ctx =>
        {
            var ip = Req(ctx, "ip");
            var res = await _routes.PingAsync(ip, 20, ctx.Cancellation).ConfigureAwait(false);
            if (ctx.GetString("process") is { } proc) _routes.RecordPing(proc, ip, res.AvgMs);
            return res;
        });
        r.Register("routes.trace", async ctx => await _routes.TraceAsync(Req(ctx, "ip"), ctx.Cancellation).ConfigureAwait(false));
        r.Register("routes.forget", ctx =>
        {
            _routes.Forget(Req(ctx, "process"), ctx.GetString("ip"));
            return new { ok = true };
        });

        r.Register("actions.list", _ => _actions.List());
        r.Register("actions.undo", async ctx => await _actions.UndoAsync(Req(ctx, "id"), "user", ctx.Cancellation).ConfigureAwait(false));
    }

    private static string Req(RequestContext ctx, string name) =>
        ctx.GetString(name) is { Length: > 0 } v ? v : throw new ServiceException("invalid_params", $"Informe {name}.");

    private static List<string>? StringList(RequestContext ctx, string name)
    {
        if (ctx.Params is not { ValueKind: JsonValueKind.Object } p || !p.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array) return null;
        return el.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Distinct().ToList();
    }

    /// <summary>Encerramento limpo: para captura, libera o slot do RTSS, fecha sensores e watchers.</summary>
    public void Dispose()
    {
        _shutdown.Cancel();
        void Safe(string what, Action a)
        {
            try
            {
                a();
            }
            catch (Exception ex)
            {
                Log.Warn($"Encerrando {what}: {ex.Message}");
            }
        }
        Safe("RTSS", _rtss.Dispose);
        Safe("captura de jogos", _games.Dispose);
        Safe("rotas", _routes.Dispose);
        Safe("sensores", _sensors.Dispose);
        Safe("crashes", _crashes.Dispose);
        Safe("drivers", _drivers.Dispose);
    }
}
