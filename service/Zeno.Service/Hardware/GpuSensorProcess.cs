using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;
using Zeno.Service.Protocol;

namespace Zeno.Service.Hardware;

/// <summary>
/// Lê os sensores da GPU num processo filho (<c>zeno-service.exe --gpu-sensors</c>).
///
/// Motivo: os drivers de vídeo (ADL da AMD, NVAPI) às vezes corrompem memória dentro da chamada nativa
/// (ex.: <c>ADL2_Adapter_FrameMetrics_Get</c> → AccessViolationException). No .NET isso não pode ser capturado
/// e derrubava o serviço inteiro. Isolado aqui, só o filho cai; o serviço segue e o reinicia com backoff.
///
/// Protocolo do filho: uma linha JSON por segundo no stdout com <see cref="GpuSensors"/> (ou <c>null</c> se não há GPU).
/// O filho encerra sozinho quando o stdin fecha (o serviço pai morreu).
/// </summary>
public sealed class GpuSensorProcess : IDisposable
{
    public const string HostArg = "--gpu-sensors";

    /// <summary>Leitura mais antiga que isso é descartada (o filho travou ou está reiniciando).</summary>
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(3);
    /// <summary>Rodando há este tempo sem cair, o backoff volta ao início.</summary>
    private static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(2);

    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private readonly object _lock = new();
    private Process? _child;
    private volatile Reading? _latest;

    private sealed record Reading(GpuSensors? Gpu, long Ticks);

    public GpuSensorProcess()
    {
        _thread = new Thread(Supervise) { IsBackground = true, Name = "Zeno.GpuSensors" };
    }

    public void Start() => _thread.Start();

    /// <summary>Última leitura da GPU, ou null se não há GPU ou o processo de leitura não respondeu recentemente.</summary>
    public GpuSensors? Current
    {
        get
        {
            var r = _latest;
            if (r == null) return null;
            return Stopwatch.GetElapsedTime(r.Ticks) <= Stale ? r.Gpu : null;
        }
    }

    /// <summary>Atraso antes da tentativa <paramref name="attempt"/> (1-based): 1s, 2s, 4s... máx. 60s.</summary>
    internal static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Clamp(attempt - 1, 0, 6)));

    /// <summary>Interpreta uma linha do filho. Retorna false se não for JSON de GPU válido.</summary>
    internal static bool TryParseLine(string line, out GpuSensors? gpu)
    {
        gpu = null;
        line = line.Trim();
        if (line.Length == 0) return false;
        if (line == "null") return true;
        try
        {
            gpu = JsonSerializer.Deserialize<GpuSensors>(line, Json.Options);
            return gpu != null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void Supervise()
    {
        int attempt = 0;
        while (!_cts.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            string reason;
            var stderrTail = new Queue<string>();
            try
            {
                reason = RunChildOnce(stderrTail);
            }
            catch (Exception ex)
            {
                reason = "falha ao iniciar: " + ex.Message;
            }
            _latest = null;
            if (_cts.IsCancellationRequested) return;

            if (Stopwatch.GetElapsedTime(started) >= StableAfter) attempt = 0;
            attempt++;
            var delay = Backoff(attempt);
            var tail = stderrTail.Count > 0 ? Environment.NewLine + string.Join(Environment.NewLine, stderrTail) : "";
            Log.Warn($"Leitura da GPU parou ({reason}); o serviço continua. Nova tentativa em {delay.TotalSeconds:0}s.{tail}");
            if (_cts.Token.WaitHandle.WaitOne(delay)) return;
        }
    }

    private string RunChildOnce(Queue<string> stderrTail)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("caminho do executável desconhecido");
        var psi = new ProcessStartInfo(exe, HostArg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stderrTail)
            {
                stderrTail.Enqueue("  [gpu] " + e.Data);
                while (stderrTail.Count > 12) stderrTail.Dequeue();
            }
        };
        p.Start();
        lock (_lock) _child = p;
        p.BeginErrorReadLine();

        try
        {
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                if (TryParseLine(line, out var gpu)) _latest = new Reading(gpu, Stopwatch.GetTimestamp());
            }
            p.WaitForExit(2000);
            if (!p.HasExited) return "saída fechada";
            return p.ExitCode == unchecked((int)0xC0000005)
                ? "erro de acesso à memória no driver de vídeo (0xC0000005)"
                : $"código de saída {p.ExitCode}";
        }
        finally
        {
            lock (_lock) _child = null;
            if (!p.HasExited)
            {
                try { p.Kill(); } catch (InvalidOperationException) { }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_lock)
        {
            try
            {
                // Fechar o stdin faz o filho sair sozinho; Kill garante.
                _child?.StandardInput.Close();
                _child?.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                // Já saiu.
            }
        }
        _thread.Join(3000);
    }

    // ------------------------------------------------------------------ processo filho

    /// <summary>Ponto de entrada do filho: lê a GPU via LHM e escreve uma linha JSON por segundo.</summary>
    public static int RunHost()
    {
        Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
        Log.Init(null); // só stderr: o pai repassa ao log dele se o filho cair.
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(Console.Error); // bibliotecas não podem sujar o protocolo

        // stdin fechado = o serviço pai morreu: encerra.
        var parentGone = new ManualResetEventSlim(false);
        new Thread(() =>
        {
            try
            {
                using var stdin = Console.OpenStandardInput();
                var buf = new byte[64];
                while (stdin.Read(buf, 0, buf.Length) > 0) { }
            }
            catch (IOException) { }
            parentGone.Set();
        }) { IsBackground = true, Name = "Zeno.GpuSensors.Stdin" }.Start();

        var computer = new Computer { IsGpuEnabled = true };
        computer.Open();
        try
        {
            var gpu = SensorService.PickGpu(computer.Hardware.ToList());
            Log.Info(gpu == null ? "GPU: nenhuma encontrada pelo LHM" : $"GPU: {gpu.HardwareType} '{gpu.Name}'");
            var sw = Stopwatch.StartNew();
            long next = 0;
            while (!parentGone.IsSet)
            {
                GpuSensors? reading = null;
                if (gpu != null)
                {
                    SensorService.UpdateHardware(gpu);
                    reading = SensorService.ReadGpu(gpu);
                }
                try
                {
                    stdout.WriteLine(Json.Serialize(reading));
                }
                catch (IOException)
                {
                    break; // pai fechou o pipe
                }

                next += 1000;
                var wait = next - sw.ElapsedMilliseconds;
                if (wait < 0)
                {
                    next = sw.ElapsedMilliseconds;
                    wait = 0;
                }
                if (parentGone.Wait((int)wait)) break;
            }
        }
        finally
        {
            try { computer.Close(); } catch (Exception) { }
        }
        return 0;
    }
}
