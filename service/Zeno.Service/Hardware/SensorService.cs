using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;
using Zeno.Service.Data;
using Zeno.Service.Protocol;

namespace Zeno.Service.Hardware;

/// <summary>
/// Lê sensores a 1 Hz numa thread dedicada (nunca no loop de stdin), emite o evento "sensors",
/// grava o histórico (média de 10 s) e dispara alertas de temperatura.
/// Fonte principal: LibreHardwareMonitorLib (CPU via PawnIO/ring0). A GPU (ADL/NVAPI) é lida num processo filho,
/// <see cref="GpuSensorProcess"/>, porque falhas de memória no driver de vídeo derrubariam o serviço inteiro.
/// Fallbacks sem LHM: PerformanceCounter (CPU/disco), GlobalMemoryStatusEx (RAM), NetworkInterface (rede).
/// </summary>
public sealed partial class SensorService : IDisposable
{
    private readonly IMessageSink _sink;
    private readonly SettingsStore _settings;
    private readonly Database _db;
    private readonly SystemInfoProvider _sys;
    private readonly Thread _thread;
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _firstFrame = new(false);

    private Computer? _computer;
    private readonly GpuSensorProcess _gpu = new();
    private volatile SensorFrame? _latest;
    private int? _ramClockMhz;
    private int _baseClockMhz;

    // Fallbacks
    private PerformanceCounter? _pcCpuUtility;
    private PerformanceCounter? _pcCpuPerf;
    private PerformanceCounter[]? _pcCores;
    private readonly Dictionary<string, PerformanceCounter> _pcDiskIdle = new(StringComparer.OrdinalIgnoreCase);

    // Rede
    private long _lastRx, _lastTx;
    private long _lastNetTicks;

    // Histórico (acumulação de 10 s)
    private readonly HistoryAccumulator _acc = new();
    private DateTime _lastPurge = DateTime.MinValue;

    // Alertas
    private DateTime _lastCpuAlert = DateTime.MinValue;
    private DateTime _lastGpuAlert = DateTime.MinValue;

    private string? _sensorsHint;
    private bool _pawnIoInstalled;

    public event Action<SensorFrame>? FrameReady;

    public SensorService(IMessageSink sink, SettingsStore settings, Database db, SystemInfoProvider sys)
    {
        _sink = sink;
        _settings = settings;
        _db = db;
        _sys = sys;
        _thread = new Thread(Run) { IsBackground = true, Name = "Zeno.Sensors", Priority = ThreadPriority.AboveNormal };
    }

    public SensorFrame? Latest => _latest;

    public void Start() => _thread.Start();

    /// <summary>Último quadro; aguarda até 10 s pelo primeiro após a inicialização.</summary>
    public SensorFrame Snapshot()
    {
        if (_latest is { } f) return f;
        if (!_firstFrame.Wait(TimeSpan.FromSeconds(10)))
            throw new ServiceException("sensors_starting", "Os sensores ainda estão inicializando. Tente novamente em alguns segundos.");
        return _latest!;
    }

    private void Run()
    {
        try
        {
            InitStatic();
            OpenLhm();
            InitFallbacks();
            _gpu.Start();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao inicializar sensores", ex);
        }

        var sw = Stopwatch.StartNew();
        long next = 0;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var frame = ReadFrame();
                _latest = frame;
                _firstFrame.Set();
                _sink.Emit("sensors", frame);
                SafeInvoke(() => FrameReady?.Invoke(frame));
                SafeInvoke(() => Accumulate(frame));
                SafeInvoke(() => CheckAlerts(frame));
            }
            catch (Exception ex)
            {
                Log.Error("Erro lendo sensores", ex);
            }

            next += 1000;
            var wait = next - sw.ElapsedMilliseconds;
            if (wait < 0)
            {
                // Atrasou (ex.: atualização lenta do LHM): realinha sem "rajada" de quadros.
                next = sw.ElapsedMilliseconds;
                wait = 0;
            }
            if (_cts.Token.WaitHandle.WaitOne((int)wait)) break;
        }
    }

    private static void SafeInvoke(Action a)
    {
        try
        {
            a();
        }
        catch (Exception ex)
        {
            Log.Error("Erro em consumidor de sensores", ex);
        }
    }

    private void InitStatic()
    {
        try
        {
            var info = _sys.GetAsync().GetAwaiter().GetResult();
            _baseClockMhz = info.Cpu.BaseClockMhz;
            _ramClockMhz = _sys.RamClockMhzAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Warn("Informações estáticas indisponíveis para sensores: " + ex.Message);
        }
    }

    private void OpenLhm()
    {
        _pawnIoInstalled = DetectPawnIo();
        try
        {
            var c = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = false, // ver GpuSensorProcess
                IsStorageEnabled = true,
                IsMemoryEnabled = false,
                IsMotherboardEnabled = false,
                IsNetworkEnabled = false,
                IsControllerEnabled = false,
                IsPsuEnabled = false,
                IsBatteryEnabled = false,
            };
            c.Open();
            _computer = c;
            foreach (var h in c.Hardware) Log.Info($"LHM: {h.HardwareType} '{h.Name}' ({h.Sensors.Length} sensores)");
        }
        catch (Exception ex)
        {
            Log.Error("LibreHardwareMonitor não pôde ser inicializado; usando fallbacks", ex);
            _computer = null;
        }
    }

    /// <summary>PawnIO é o driver ring0 usado pelo LHM 0.9.x (substitui o WinRing0).</summary>
    private static bool DetectPawnIo()
    {
        try
        {
            if (LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled) return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Verificação do PawnIO via LHM falhou: " + ex.Message);
        }
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
        return k != null;
    }

    private void InitFallbacks()
    {
        try
        {
            _pcCpuUtility = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", true);
            _pcCpuPerf = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true);
            _pcCpuUtility.NextValue();
            _pcCpuPerf.NextValue();
            var cat = new PerformanceCounterCategory("Processor");
            _pcCores = cat.GetInstanceNames()
                .Where(n => int.TryParse(n, out _))
                .OrderBy(n => int.Parse(n))
                .Select(n => new PerformanceCounter("Processor", "% Processor Time", n, true))
                .ToArray();
            foreach (var p in _pcCores) p.NextValue();
        }
        catch (Exception ex)
        {
            Log.Warn("Contadores de desempenho indisponíveis: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ leitura

    private SensorFrame ReadFrame()
    {
        var now = DateTime.UtcNow;
        List<IHardware> hw = new();
        if (_computer != null)
        {
            foreach (var h in _computer.Hardware)
            {
                UpdateHardware(h);
                hw.Add(h);
            }
        }

        var cpu = ReadCpu(hw.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu));
        var gpu = _gpu.Current;
        var ram = ReadRam();
        var disks = ReadDisks(hw.Where(h => h.HardwareType == HardwareType.Storage).ToList());
        var net = ReadNet();

        bool available = cpu.TempC != null;
        string? hint = null;
        if (!available)
        {
            _sensorsHint ??= BuildHint();
            hint = _sensorsHint;
        }
        return new SensorFrame(Iso.Utc(now), cpu, gpu, ram, disks, net, available, hint);
    }

    private string BuildHint()
    {
        if (!_pawnIoInstalled)
            return "A temperatura, o clock e a potência da CPU exigem o driver PawnIO. Instale com \"winget install namazso.PawnIO\" (ou em pawnio.eu) e reinicie o Zeno.";
        if (!Native.IsAdministrator())
            return "O PawnIO está instalado, mas o Zeno precisa rodar como administrador para ler a temperatura da CPU.";
        return "O sensor de temperatura da CPU não respondeu. Atualize o PawnIO (winget upgrade namazso.PawnIO) e reinicie o computador.";
    }

    internal static void UpdateHardware(IHardware h)
    {
        try
        {
            h.Update();
            foreach (var s in h.SubHardware) s.Update();
        }
        catch (Exception ex)
        {
            Log.Warn($"Atualização de {h.Name} falhou: {ex.Message}");
        }
    }

    internal static IHardware? PickGpu(List<IHardware> hw)
    {
        // Prioriza GPU dedicada (AMD/NVIDIA) sobre a integrada.
        return hw.FirstOrDefault(h => h.HardwareType is HardwareType.GpuAmd or HardwareType.GpuNvidia)
               ?? hw.FirstOrDefault(h => h.HardwareType == HardwareType.GpuIntel);
    }

    private static IEnumerable<ISensor> AllSensors(IHardware h) => h.Sensors.Concat(h.SubHardware.SelectMany(s => s.Sensors));

    private static double? Value(IHardware? h, SensorType type, params string[] names)
    {
        if (h == null) return null;
        foreach (var n in names)
        {
            var s = AllSensors(h).FirstOrDefault(x => x.SensorType == type && string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase));
            if (s?.Value is { } v && !float.IsNaN(v)) return v;
        }
        return null;
    }

    [GeneratedRegex(@"#(\d+)(?:\s+Thread\s+#(\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex CoreIndexRegex();

    private static (int, int) CoreKey(string name)
    {
        var m = CoreIndexRegex().Match(name);
        if (!m.Success) return (int.MaxValue, 0);
        return (int.Parse(m.Groups[1].Value), m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0);
    }

    private CpuSensors ReadCpu(IHardware? cpu)
    {
        double? load = Value(cpu, SensorType.Load, "CPU Total");
        double? temp = Value(cpu, SensorType.Temperature, "CPU Package", "Core (Tctl/Tdie)", "Core (Tdie)", "Core (Tctl)", "Core Average", "Core Max");
        double? power = Value(cpu, SensorType.Power, "CPU Package", "Package");
        // Sem ring0 o LHM expõe a potência RAPL como 0 W: isso é ausência de dado, não leitura real.
        if (power is <= 0) power = null;

        double? clock = null;
        List<double> perCore = new();
        if (cpu != null)
        {
            var coreLoads = AllSensors(cpu)
                .Where(s => s.SensorType == SensorType.Load && s.Name.StartsWith("CPU Core #", StringComparison.OrdinalIgnoreCase) && s.Value.HasValue)
                .OrderBy(s => CoreKey(s.Name))
                .Select(s => (double)s.Value!.Value)
                .ToList();
            perCore = coreLoads;

            var clocks = AllSensors(cpu)
                .Where(s => s.SensorType == SensorType.Clock && s.Name.StartsWith("CPU Core #", StringComparison.OrdinalIgnoreCase) && s.Value is > 0)
                .Select(s => (double)s.Value!.Value)
                .ToList();
            // Sem ring0 o LHM não lê os multiplicadores; descarta valores absurdos.
            if (clocks.Count > 0 && clocks.Average() is var avg && avg > 100 && avg < 10000) clock = avg;
        }

        if (load == null && _pcCpuUtility != null) load = Math.Min(100, SafeCounter(_pcCpuUtility));
        if (perCore.Count == 0 && _pcCores != null) perCore = _pcCores.Select(SafeCounter).Select(v => (double)Math.Clamp(v, 0, 100)).ToList();
        if (clock == null && _pcCpuPerf != null && _baseClockMhz > 0)
        {
            // Mesma fórmula do Gerenciador de Tarefas: % de desempenho do processador × clock base.
            var perf = SafeCounter(_pcCpuPerf);
            if (perf > 0) clock = _baseClockMhz * perf / 100.0;
        }

        return new CpuSensors(Num.R(load), Num.R(temp), Num.R(clock, 0), Num.R(power), perCore.Select(v => Math.Round(v, 1)).ToList());
    }

    private static float SafeCounter(PerformanceCounter pc)
    {
        try
        {
            return pc.NextValue();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    }

    internal static GpuSensors? ReadGpu(IHardware? gpu)
    {
        if (gpu == null) return null;
        double? load = Value(gpu, SensorType.Load, "GPU Core", "D3D 3D");
        double? temp = Value(gpu, SensorType.Temperature, "GPU Core", "GPU Edge");
        double? hot = Value(gpu, SensorType.Temperature, "GPU Hot Spot", "GPU Hotspot", "GPU Junction");
        double? core = Value(gpu, SensorType.Clock, "GPU Core", "GPU Shader");
        double? mem = Value(gpu, SensorType.Clock, "GPU Memory");
        double? used = Value(gpu, SensorType.SmallData, "GPU Memory Used", "D3D Dedicated Memory Used");
        double? total = Value(gpu, SensorType.SmallData, "GPU Memory Total", "D3D Dedicated Memory Total");
        double? power = Value(gpu, SensorType.Power, "GPU Package", "GPU Power", "GPU Core", "GPU Total");
        double? fan = AllSensors(gpu).Where(s => s.SensorType == SensorType.Fan && s.Value.HasValue).Select(s => (double?)s.Value).FirstOrDefault();
        return new GpuSensors(gpu.Name, Num.R(load), Num.R(temp), Num.R(hot), Num.R(core, 0), Num.R(mem, 0), Num.R(used, 0), Num.R(total, 0), Num.R(power), Num.R(fan, 0));
    }

    private RamSensors ReadRam()
    {
        var m = Native.MemoryStatus();
        double total = m.ullTotalPhys / (1024.0 * 1024.0);
        double used = (m.ullTotalPhys - m.ullAvailPhys) / (1024.0 * 1024.0);
        return new RamSensors(Math.Round(used, 0), Math.Round(total, 0), Math.Round(used / total * 100, 1), _ramClockMhz);
    }

    private List<DiskSensors> ReadDisks(List<IHardware> storage)
    {
        var list = new List<DiskSensors>();
        foreach (var d in storage)
        {
            double? used = Value(d, SensorType.Load, "Used Space");
            double? act = Value(d, SensorType.Load, "Total Activity");
            double? temp = AllSensors(d).Where(s => s.SensorType == SensorType.Temperature && s.Value is > 0 and < 120).Select(s => (double?)s.Value).FirstOrDefault();
            list.Add(new DiskSensors(d.Name, Num.R(used), Num.R(temp), Num.R(act)));
        }
        if (list.Count > 0) return list;

        // Fallback: unidades lógicas fixas.
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                double usedPct = (1 - drive.AvailableFreeSpace / (double)drive.TotalSize) * 100;
                var letter = drive.Name.TrimEnd('\\');
                double? activity = null;
                try
                {
                    if (!_pcDiskIdle.TryGetValue(letter, out var pc))
                    {
                        // A primeira leitura de um contador não tem intervalo de referência: sem dado neste quadro.
                        pc = new PerformanceCounter("LogicalDisk", "% Idle Time", letter, true);
                        pc.NextValue();
                        _pcDiskIdle[letter] = pc;
                    }
                    else
                    {
                        activity = Math.Clamp(100 - pc.NextValue(), 0, 100);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    activity = null;
                }
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? $"Disco local ({letter})" : $"{drive.VolumeLabel} ({letter})";
                list.Add(new DiskSensors(label, Num.R(usedPct), null, Num.R(activity)));
            }
            catch (IOException)
            {
                // Unidade removida durante a leitura.
            }
        }
        return list;
    }

    private NetSensors ReadNet()
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var st = ni.GetIPv4Statistics();
                rx += st.BytesReceived;
                tx += st.BytesSent;
            }
        }
        catch (NetworkInformationException ex)
        {
            Log.Warn("Leitura de rede falhou: " + ex.Message);
        }

        long ticks = Stopwatch.GetTimestamp();
        double down = 0, up = 0;
        if (_lastNetTicks != 0)
        {
            double secs = (ticks - _lastNetTicks) / (double)Stopwatch.Frequency;
            if (secs > 0)
            {
                // Contadores podem "voltar" quando um adaptador cai; ignora deltas negativos.
                down = Math.Max(0, rx - _lastRx) * 8 / 1000.0 / secs;
                up = Math.Max(0, tx - _lastTx) * 8 / 1000.0 / secs;
            }
        }
        _lastRx = rx;
        _lastTx = tx;
        _lastNetTicks = ticks;
        return new NetSensors(Math.Round(down, 1), Math.Round(up, 1));
    }

    // ------------------------------------------------------------------ histórico e alertas

    private void Accumulate(SensorFrame f)
    {
        _acc.Add(f.Cpu.TempC, f.Gpu?.TempC, f.Cpu.LoadPct, f.Gpu?.LoadPct, f.Ram.LoadPct);
        if (_acc.Count < 10) return;
        var sample = _acc.Flush(DateTime.UtcNow);
        if (_settings.Get().HistoryEnabled)
        {
            _db.InsertSample(sample);
        }
        if (DateTime.UtcNow - _lastPurge > TimeSpan.FromHours(1))
        {
            _lastPurge = DateTime.UtcNow;
            int n = _db.PurgeSamples(TimeSpan.FromDays(7));
            if (n > 0) Log.Info($"Histórico: {n} amostras com mais de 7 dias removidas.");
        }
    }

    private void CheckAlerts(SensorFrame f)
    {
        var s = _settings.Get().Alerts;
        if (!s.Enabled) return;
        var now = DateTime.UtcNow;
        if (f.Cpu.TempC is { } ct && ct >= s.CpuTempLimit && now - _lastCpuAlert >= TimeSpan.FromMinutes(5))
        {
            _lastCpuAlert = now;
            _sink.Emit("alert", new AlertEvent("cpuTemp", ct, s.CpuTempLimit));
        }
        if (f.Gpu?.TempC is { } gt && gt >= s.GpuTempLimit && now - _lastGpuAlert >= TimeSpan.FromMinutes(5))
        {
            _lastGpuAlert = now;
            _sink.Emit("alert", new AlertEvent("gpuTemp", gt, s.GpuTempLimit));
        }
    }

    /// <summary>Lista textual de todos os sensores do LHM (diagnóstico: zeno-service --dump-sensors).</summary>
    public static string DumpSensors()
    {
        var c = new Computer { IsCpuEnabled = true, IsGpuEnabled = true, IsStorageEnabled = true, IsMemoryEnabled = true };
        c.Open();
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"PawnIO instalado: {DetectPawnIo()}  Administrador: {Native.IsAdministrator()}");
            foreach (var h in c.Hardware)
            {
                h.Update();
                sb.AppendLine($"[{h.HardwareType}] {h.Name}");
                foreach (var s in AllSensors(h)) sb.AppendLine($"   {s.SensorType,-12} {s.Name,-36} {s.Value}");
            }
            return sb.ToString();
        }
        finally
        {
            c.Close();
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _gpu.Dispose();
        if (_thread.IsAlive && !_thread.Join(3000))
        {
            // A thread ainda está dentro de uma leitura (LHM/WMI lento): fechar o LHM e os contadores agora correria com
            // ela. O processo está encerrando; o SO libera tudo.
            Log.Warn("Thread de sensores não terminou a tempo; recursos não foram fechados.");
            return;
        }
        try
        {
            _computer?.Close();
        }
        catch (Exception ex)
        {
            Log.Warn("Fechando LHM: " + ex.Message);
        }
        _pcCpuUtility?.Dispose();
        _pcCpuPerf?.Dispose();
        if (_pcCores != null) foreach (var p in _pcCores) p.Dispose();
        foreach (var p in _pcDiskIdle.Values) p.Dispose();
    }
}

/// <summary>Acumula valores por métrica e devolve a média (ignorando nulos).</summary>
public sealed class HistoryAccumulator
{
    private readonly double[] _sum = new double[5];
    private readonly int[] _n = new int[5];

    public int Count { get; private set; }

    public void Add(params double?[] values)
    {
        for (int i = 0; i < 5 && i < values.Length; i++)
        {
            if (values[i] is { } v && !double.IsNaN(v))
            {
                _sum[i] += v;
                _n[i]++;
            }
        }
        Count++;
    }

    public HistorySample Flush(DateTime t)
    {
        double? Avg(int i) => _n[i] == 0 ? null : Math.Round(_sum[i] / _n[i], 2);
        var s = new HistorySample(t, Avg(0), Avg(1), Avg(2), Avg(3), Avg(4));
        Array.Clear(_sum);
        Array.Clear(_n);
        Count = 0;
        return s;
    }
}
