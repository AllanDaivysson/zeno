using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Zeno.Service.Data;
using Zeno.Service.Hardware;
using Zeno.Service.Protocol;

namespace Zeno.Service.Games;

/// <summary>
/// Captura de FPS com o PresentMon (console, saída CSV no stdout). Escolhe o processo-alvo, calcula FPS, frametime,
/// 1% e 0,1% low (janela móvel de 30 s), mescla com os sensores (evento "game" a 1 Hz) e grava sessões em SQLite.
/// </summary>
public sealed class GameCaptureService : IDisposable
{
    public const string SessionName = "Zeno";

    /// <summary>Processos que apresentam quadros mas não são jogos.</summary>
    public static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm.exe", "zeno.exe", "zeno-service.exe", "msedgewebview2.exe", "explorer.exe", "searchhost.exe", "searchapp.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe", "textinputhost.exe", "applicationframehost.exe",
        "lockapp.exe", "systemsettings.exe", "widgets.exe", "gamebar.exe", "gamebarftserver.exe", "presentmon.exe",
        "rtss.exe", "encoderserver.exe", "encoderserver64.exe", "nvcontainer.exe", "nvidia overlay.exe",
        "radeonsoftware.exe", "amdrsserv.exe", "csrss.exe",
    };

    private const double WindowMs = 30_000;

    /// <summary>FPS médio mínimo nos primeiros 10 s para um processo ser considerado jogo e gerar sessão.</summary>
    private const double MinSessionFps = 15;

    /// <summary>
    /// Aplicativos comuns que apresentam quadros (navegadores, terminais, apps Electron): aparecem ao vivo se estiverem
    /// em primeiro plano, mas não geram sessões de jogo gravadas.
    /// </summary>
    public static readonly HashSet<string> NonGameApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe", "opera_gx.exe", "vivaldi.exe",
        "windowsterminal.exe", "conhost.exe", "code.exe", "discord.exe", "spotify.exe", "slack.exe", "teams.exe", "ms-teams.exe",
        "whatsapp.exe", "telegram.exe", "obs64.exe", "vlc.exe", "steamwebhelper.exe", "epicgameslauncher.exe",
    };

    private readonly HashSet<int> _notGames = new();

    private readonly IMessageSink _sink;
    private readonly SensorService _sensors;
    private readonly Database _db;
    /// <summary>Chamado (fora do lock) quando uma sessão de jogo é confirmada: nome do processo e pid.</summary>
    public Action<string, int>? SessionStarted { get; set; }
    private readonly string? _presentMonPath;
    private readonly object _lock = new();

    /// <summary>Pontos da linha do tempo gravados por sessão (o app recebe até 50 sessões de uma vez).</summary>
    public const int MaxTimelinePoints = 600;

    private Process? _proc;
    private Thread? _reader;
    private Timer? _timer;
    private bool _running;

    private readonly Dictionary<int, ProcFrames> _frames = new();
    private SessionRecorder? _session;
    private volatile GameFrame? _latest;
    private DateTime _latestAt;

    public event Action<GameFrame>? FrameReady;

    public GameCaptureService(IMessageSink sink, SensorService sensors, Database db, string? presentMonPath)
    {
        _sink = sink;
        _sensors = sensors;
        _db = db;
        _presentMonPath = presentMonPath;
    }

    public bool IsRunning
    {
        get { lock (_lock) return _running; }
    }

    /// <summary>Último GameFrame (se emitido nos últimos 3 s).</summary>
    public GameFrame? Latest => _latest != null && DateTime.UtcNow - _latestAt < TimeSpan.FromSeconds(3) ? _latest : null;

    // ------------------------------------------------------------------ localização do PresentMon

    /// <summary>
    /// Ordem: --presentmon &lt;caminho&gt;, variável ZENO_PRESENTMON, ao lado do exe, resources\ e ..\resources\,
    /// e por fim service\tools\ subindo a partir do exe (ambiente de desenvolvimento).
    /// </summary>
    public static string? ResolvePresentMon(string[] args)
    {
        var candidates = new List<string>();
        int i = Array.FindIndex(args, a => string.Equals(a, "--presentmon", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < args.Length) candidates.Add(args[i + 1]);
        var env = Environment.GetEnvironmentVariable("ZENO_PRESENTMON");
        if (!string.IsNullOrWhiteSpace(env)) candidates.Add(env);

        var baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "PresentMon.exe"));
        candidates.Add(Path.Combine(baseDir, "resources", "PresentMon.exe"));
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "resources", "PresentMon.exe")));
        var dir = new DirectoryInfo(baseDir);
        for (int up = 0; up < 8 && dir != null; up++, dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "tools", "PresentMon.exe"));
            candidates.Add(Path.Combine(dir.FullName, "service", "tools", "PresentMon.exe"));
        }
        foreach (var c in candidates)
        {
            try
            {
                var full = Path.GetFullPath(c.Trim('"'));
                if (File.Exists(full)) return full;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Log.Warn($"Caminho do PresentMon inválido: {c}");
            }
        }
        return null;
    }

    // ------------------------------------------------------------------ start/stop

    public void Start()
    {
        lock (_lock)
        {
            if (_running) return;
            if (_presentMonPath == null || !File.Exists(_presentMonPath))
                throw new ServiceException("presentmon_missing", "PresentMon não encontrado. Reinstale o Zeno para restaurar o componente de captura de FPS.");

            var psi = new ProcessStartInfo(_presentMonPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(_presentMonPath)!,
            };
            foreach (var a in new[] { "--output_stdout", "--no_console_stats", "--session_name", SessionName, "--stop_existing_session" })
                psi.ArgumentList.Add(a);
            foreach (var ex in new[] { "dwm.exe", "msedgewebview2.exe", "zeno.exe", "zeno-service.exe" })
            {
                psi.ArgumentList.Add("--exclude");
                psi.ArgumentList.Add(ex);
            }

            Process proc;
            try
            {
                proc = Process.Start(psi) ?? throw new Win32Exception("Process.Start retornou null");
            }
            catch (Win32Exception ex)
            {
                throw new ServiceException("presentmon_failed", "Não foi possível iniciar o PresentMon: " + ex.Message, ex);
            }
            try
            {
                Native.AssignToKillOnCloseJob(proc);
            }
            catch (Win32Exception ex)
            {
                Log.Warn("Não foi possível associar o PresentMon ao Job Object: " + ex.Message);
            }

            _proc = proc;
            _frames.Clear();
            _notGames.Clear();
            _running = true;
            // Cada processo tem seu próprio parser: uma thread de leitura de um PresentMon anterior (parar/iniciar
            // rápido) não pode consumir o cabeçalho nem injetar quadros na captura nova.
            var csv = new PresentMonCsv();
            _reader = new Thread(() => ReadLoop(proc, csv)) { IsBackground = true, Name = "Zeno.PresentMon" };
            _reader.Start();
            var errThread = new Thread(() => ErrLoop(proc)) { IsBackground = true, Name = "Zeno.PresentMon.err" };
            errThread.Start();
            _timer = new Timer(_ => Tick(), null, 1000, 1000);
            Log.Info($"PresentMon iniciado (pid {proc.Id}): {_presentMonPath}");
        }
    }

    public void Stop()
    {
        Process? proc;
        lock (_lock)
        {
            if (!_running) return;
            _running = false;
            _timer?.Dispose();
            _timer = null;
            proc = _proc;
            _proc = null;
            FinishSession(force: true);
            _latest = null;
        }
        if (proc != null)
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                Log.Warn("Encerrando PresentMon: " + ex.Message);
            }
            proc.Dispose();
            StopEtwSession();
        }
    }

    /// <summary>Encerrar o PresentMon à força deixa a sessão ETW aberta; pede ao próprio PresentMon para fechá-la.</summary>
    private void StopEtwSession()
    {
        if (_presentMonPath == null) return;
        try
        {
            var psi = new ProcessStartInfo(_presentMonPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("--terminate_existing_session");
            psi.ArgumentList.Add("--session_name");
            psi.ArgumentList.Add(SessionName);
            using var p = Process.Start(psi);
            if (p != null && !p.WaitForExit(5000)) p.Kill();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log.Warn("Falha ao encerrar a sessão ETW do PresentMon: " + ex.Message);
        }
    }

    private void ReadLoop(Process proc, PresentMonCsv csv)
    {
        try
        {
            var reader = proc.StandardOutput;
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (!csv.HasHeader)
                {
                    if (!csv.TryParseHeader(line)) Log.Warn("PresentMon: cabeçalho inesperado: " + line);
                    continue;
                }
                var row = csv.ParseRow(line);
                if (row is { } r) AddRow(proc, r);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Log.Warn("Leitura do PresentMon interrompida: " + ex.Message);
        }

        bool unexpected;
        lock (_lock) unexpected = _running && ReferenceEquals(_proc, proc);
        if (unexpected)
        {
            int code = -1;
            try { code = proc.ExitCode; } catch (InvalidOperationException) { }
            Log.Warn($"PresentMon terminou inesperadamente (código {code}).");
            _sink.Emit("log", new { level = "warn", message = "A captura de FPS (PresentMon) parou inesperadamente. Inicie a captura novamente." });
            lock (_lock)
            {
                if (ReferenceEquals(_proc, proc))
                {
                    _running = false;
                    _timer?.Dispose();
                    _timer = null;
                    _proc = null;
                    FinishSession(force: true);
                }
            }
            // Ninguém mais referencia este processo (Stop não o verá): libera o handle.
            proc.Dispose();
        }
    }

    private static void ErrLoop(Process proc)
    {
        try
        {
            string? line;
            while ((line = proc.StandardError.ReadLine()) != null)
            {
                if (!string.IsNullOrWhiteSpace(line)) Log.Info("PresentMon: " + line.Trim());
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Processo encerrado.
        }
    }

    // ------------------------------------------------------------------ dados por processo

    private sealed class ProcFrames
    {
        public required string Name;
        public readonly Queue<(double T, double Ft)> Frames = new();
        public double LastT;
        public long LastWallTicks;
        public readonly List<double> NewFrames = new();
    }

    private void AddRow(Process source, PresentRow r)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_proc, source)) return;
            if (!_frames.TryGetValue(r.ProcessId, out var pf))
            {
                pf = new ProcFrames { Name = ResolveName(r.Application, r.ProcessId) };
                _frames[r.ProcessId] = pf;
            }
            if (Ignored.Contains(pf.Name)) return;
            pf.Frames.Enqueue((r.TimeMs, r.MsBetweenPresents));
            pf.NewFrames.Add(r.MsBetweenPresents);
            pf.LastT = Math.Max(pf.LastT, r.TimeMs);
            pf.LastWallTicks = Environment.TickCount64;
            while (pf.Frames.Count > 0 && pf.Frames.Peek().T < pf.LastT - WindowMs) pf.Frames.Dequeue();
        }
    }

    private static string ResolveName(string app, int pid)
    {
        if (!string.IsNullOrWhiteSpace(app) && !app.StartsWith('<')) return app;
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName + ".exe";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return $"pid {pid}";
        }
    }

    private bool IsActive(ProcFrames pf) => Environment.TickCount64 - pf.LastWallTicks < 2000;

    // ------------------------------------------------------------------ tick 1 Hz

    private void Tick()
    {
        try
        {
            GameFrame? frame = null;
            lock (_lock)
            {
                if (!_running) return;
                long now = Environment.TickCount64;
                foreach (var dead in _frames.Where(kv => now - kv.Value.LastWallTicks > 60_000).Select(kv => kv.Key).ToList())
                    _frames.Remove(dead);

                int fg = Native.ForegroundProcessId();
                var active = _frames.Where(kv => IsActive(kv.Value) && kv.Value.Frames.Count > 0).ToList();
                KeyValuePair<int, ProcFrames>? target = null;
                if (active.Any(kv => kv.Key == fg)) target = active.First(kv => kv.Key == fg);
                else if (active.Count > 0) target = active.OrderByDescending(kv => FramesInLastSecond(kv.Value)).First();

                var sensors = _sensors.Latest;
                if (target is { } t)
                {
                    var pf = t.Value;
                    var last1s = pf.Frames.Where(f => f.T > pf.LastT - 1000).Select(f => f.Ft).ToList();
                    var window = pf.Frames.Select(f => f.Ft).ToList();
                    double fps = last1s.Count > 0 ? FrameStats.AverageFps(last1s) : 0;
                    frame = new GameFrame(
                        pf.Name, t.Key,
                        Math.Round(fps, 1),
                        Math.Round(FrameStats.AverageFrameTime(last1s), 2),
                        Math.Round(FrameStats.Fps1Low(window), 1),
                        Math.Round(FrameStats.Fps01Low(window), 1),
                        sensors?.Cpu.LoadPct, sensors?.Cpu.TempC, sensors?.Cpu.ClockMhz,
                        sensors?.Gpu?.LoadPct, sensors?.Gpu?.TempC, sensors?.Gpu?.CoreClockMhz, sensors?.Gpu?.MemClockMhz,
                        sensors?.Gpu?.VramUsedMb, sensors?.Ram.UsedMb, sensors?.Ram.ClockMhz);
                }

                UpdateSession(target, frame, sensors);
                foreach (var pf in _frames.Values) pf.NewFrames.Clear();
            }

            if (frame != null)
            {
                _latest = frame;
                _latestAt = DateTime.UtcNow;
                _sink.Emit("game", frame);
                FrameReady?.Invoke(frame);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Erro no tick da captura de jogos", ex);
        }
    }

    private static int FramesInLastSecond(ProcFrames pf) => pf.Frames.Count(f => f.T > pf.LastT - 1000);

    // ------------------------------------------------------------------ sessões

    private sealed class SessionRecorder
    {
        public required int Pid;
        public required string Process;
        public required DateTime StartedAt;
        public DateTime LastActive;
        public bool Confirmed;
        public readonly FrameTimeHistogram FrameTimes = new();
        public List<TimelinePoint> Timeline = new();
        public double? MaxCpu;
        public double? MaxGpu;
    }

    /// <summary>Chamado sob _lock. Sessão: começa quando um jogo apresenta quadros por &gt;10 s; termina após 15 s sem quadros.</summary>
    private void UpdateSession(KeyValuePair<int, ProcFrames>? target, GameFrame? frame, SensorFrame? sensors)
    {
        var now = DateTime.UtcNow;
        if (_session == null && target is { } t && frame != null && !_notGames.Contains(t.Key) && !NonGameApps.Contains(t.Value.Name))
        {
            _session = new SessionRecorder { Pid = t.Key, Process = t.Value.Name, StartedAt = now, LastActive = now };
        }
        if (_session == null) return;

        var s = _session;
        _frames.TryGetValue(s.Pid, out var pf);
        bool active = pf != null && IsActive(pf);
        if (active)
        {
            s.LastActive = now;
            s.FrameTimes.AddRange(pf!.NewFrames);
            double fps = FrameStats.AverageFps(pf!.Frames.Where(f => f.T > pf.LastT - 1000).Select(f => f.Ft).ToList());
            // Sessões muito longas (> 10 h): compacta em vez de parar de registrar o fim da sessão.
            if (s.Timeline.Count >= 36_000) s.Timeline = TimelineMath.Downsample(s.Timeline, 18_000);
            s.Timeline.Add(new TimelinePoint(Math.Round((now - s.StartedAt).TotalSeconds), Math.Round(fps, 1), sensors?.Cpu.LoadPct, sensors?.Gpu?.LoadPct));
            if (sensors?.Cpu.TempC is { } ct) s.MaxCpu = Math.Max(s.MaxCpu ?? ct, ct);
            if (sensors?.Gpu?.TempC is { } gt) s.MaxGpu = Math.Max(s.MaxGpu ?? gt, gt);
            if (!s.Confirmed && now - s.StartedAt > TimeSpan.FromSeconds(10))
            {
                // Janelas que só redesenham de vez em quando (terminais, chats) apresentam poucos quadros: não são jogos.
                if (s.FrameTimes.AverageFps < MinSessionFps)
                {
                    _notGames.Add(s.Pid);
                    _session = null;
                    return;
                }
                s.Confirmed = true;
                Log.Info($"Sessão de jogo iniciada: {s.Process} (pid {s.Pid})");
                if (SessionStarted is { } cb)
                {
                    var (proc, pid) = (s.Process, s.Pid);
                    ThreadPool.QueueUserWorkItem(_ => { try { cb(proc, pid); } catch (Exception ex) { Log.Warn("SessionStarted: " + ex.Message); } });
                }
            }
        }
        else if (!s.Confirmed)
        {
            // Apareceu por menos de 10 s: não é uma sessão.
            _session = null;
        }
        else if (now - s.LastActive > TimeSpan.FromSeconds(15))
        {
            FinishSession(force: false);
        }
    }

    /// <summary>Chamado sob _lock.</summary>
    private void FinishSession(bool force)
    {
        var s = _session;
        _session = null;
        if (s == null || !s.Confirmed || s.FrameTimes.Count == 0) return;
        var ended = force ? (DateTime.UtcNow - s.LastActive < TimeSpan.FromSeconds(15) ? DateTime.UtcNow : s.LastActive) : s.LastActive;
        double duration = (ended - s.StartedAt).TotalSeconds;
        if (duration < 10) return;
        var session = new GameSession(
            Guid.NewGuid().ToString("N"),
            s.Process,
            Iso.Utc(s.StartedAt),
            Iso.Utc(ended),
            Math.Round(duration),
            Math.Round(s.FrameTimes.AverageFps, 1),
            Math.Round(s.FrameTimes.Fps1Low, 1),
            Math.Round(s.FrameTimes.Fps01Low, 1),
            s.MaxCpu,
            s.MaxGpu,
            TimelineMath.Downsample(s.Timeline, MaxTimelinePoints));
        try
        {
            _db.SaveSession(session);
            Log.Info($"Sessão de jogo gravada: {s.Process}, {duration:0} s, {session.AvgFps} FPS médio");
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao gravar sessão de jogo", ex);
        }
    }

    /// <summary>Sessões gravadas (sessões antigas, gravadas antes da redução da linha do tempo, também são reduzidas).</summary>
    public List<GameSession> Sessions() =>
        _db.Sessions(50).Select(s => s.Timeline.Count > MaxTimelinePoints ? s with { Timeline = TimelineMath.Downsample(s.Timeline, MaxTimelinePoints) } : s).ToList();

    public void Dispose()
    {
        Stop();
    }
}
