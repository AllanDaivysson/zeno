using System.Reflection;
using System.Text.Json;
using Zeno.Service.Crashes;
using Zeno.Service.Data;
using Zeno.Service.Drivers;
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
    private readonly RtssOsd _rtss;

    public Router Router { get; }

    public static string Version =>
        typeof(ServiceHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(ServiceHost).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    public ServiceHost(IMessageSink sink, string dataDir, string? presentMonPath)
    {
        _sink = sink;
        _settings = new SettingsStore(dataDir);
        _db = new Database(Path.Combine(dataDir, "zeno.db"));
        _sensors = new SensorService(sink, _settings, _db, _sys);
        _crashes = new CrashService(sink, _db);
        _ai = new AiExplainer(_settings);
        _drivers = new DriverService(sink);
        _games = new GameCaptureService(sink, _sensors, _db, presentMonPath);
        _rtss = new RtssOsd(_settings, _sensors, _games);
        Router = new Router(sink, _shutdown.Token);
        Register();
    }

    public void Start()
    {
        _sensors.Start();
        _crashes.Start();
        // Aquece o cache de informações do sistema (WMI é lento na primeira consulta).
        _ = _sys.GetAsync();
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

        r.Register("rtss.status", _ => RtssOsd.Status());
        r.Register("rtss.setEnabled", ctx =>
        {
            var enabled = ctx.GetBool("enabled") ?? throw new ServiceException("invalid_params", "Informe enabled (true/false).");
            _rtss.SetEnabled(enabled);
            return new { ok = true };
        });

        r.Register("settings.get", _ => _settings.Get());
        r.Register("settings.set", ctx => _settings.Apply(ctx.RequireObject()));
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
        Safe("sensores", _sensors.Dispose);
        Safe("crashes", _crashes.Dispose);
        Safe("drivers", _drivers.Dispose);
    }
}
