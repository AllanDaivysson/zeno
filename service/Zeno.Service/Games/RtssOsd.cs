using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Text;
using Microsoft.Win32;
using Zeno.Service.Data;
using Zeno.Service.Hardware;
using Zeno.Service.Protocol;

namespace Zeno.Service.Games;

/// <summary>
/// Escreve o texto de OSD do Zeno no RivaTuner Statistics Server via memória compartilhada "RTSSSharedMemoryV2".
///
/// Layout verificado no SDK oficial instalado com o RTSS 7.3.7
/// (SDK\Include\RTSSSharedMemory.h e SDK\Samples\SharedMemory\RTSSSharedMemorySample):
///
/// RTSS_SHARED_MEMORY (cabeçalho, DWORDs little-endian):
///   0x00 dwSignature       'RTSS' = 0x52545353 (0xDEAD = em desalocação)
///   0x04 dwVersion         (major&lt;&lt;16)+minor; exige ≥ 0x00020000
///   0x08 dwAppEntrySize
///   0x0C dwAppArrOffset
///   0x10 dwAppArrSize
///   0x14 dwOSDEntrySize    tamanho de cada RTSS_SHARED_MEMORY_OSD_ENTRY
///   0x18 dwOSDArrOffset    deslocamento do array de slots OSD
///   0x1C dwOSDArrSize      número de slots OSD
///   0x20 dwOSDFrame        incrementar força o RTSS a redesenhar o OSD
///   0x24 dwBusy (LONG)     v2.14+: bit 0 = OSD travado pelo renderizador (lock via interlocked bit test-and-set)
///
/// RTSS_SHARED_MEMORY_OSD_ENTRY:
///   +0x000 szOSD[256]        texto (versões &lt; 2.7)
///   +0x100 szOSDOwner[256]   identificador do dono do slot ("Zeno")
///   +0x200 szOSDEx[4096]     texto estendido (v2.7+)
///   (+0x1200 buffer[262144] e szOSDEx2[32768] em versões mais novas — não usados)
///
/// Como no exemplo oficial: o slot 0 é reservado ao cliente primário (Afterburner); varre a partir do slot 1,
/// primeiro procurando um slot já nosso, depois o primeiro livre. Ao liberar, zera o slot e incrementa dwOSDFrame.
/// </summary>
public sealed class RtssOsd : IDisposable
{
    public const string MapName = "RTSSSharedMemoryV2";
    public const string Owner = "Zeno";

    private const uint Signature = 0x52545353; // 'RTSS'
    private const int OffVersion = 0x04, OffOsdEntrySize = 0x14, OffOsdArrOffset = 0x18, OffOsdArrSize = 0x1C, OffOsdFrame = 0x20, OffBusy = 0x24;
    private const int EntryOsd = 0x000, EntryOwner = 0x100, EntryOsdEx = 0x200;
    private const int OsdLen = 256, OwnerLen = 256, OsdExLen = 4096;

    private static readonly Encoding Ansi = Encoding.Latin1;

    private readonly SettingsStore _settings;
    private readonly SensorService _sensors;
    private readonly GameCaptureService _games;
    private readonly object _lock = new();
    private Timer? _timer;
    private bool _enabled;

    public RtssOsd(SettingsStore settings, SensorService sensors, GameCaptureService games)
    {
        _settings = settings;
        _sensors = sensors;
        _games = games;
    }

    public static object Status()
    {
        var path = FindInstall();
        bool running = IsRunning();
        if (path != null) return new { installed = true, running, path };
        return new { installed = false, running };
    }

    private static bool IsRunning()
    {
        var procs = Process.GetProcessesByName("RTSS");
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    }

    private static string? FindInstall()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Unwinder\RTSS") ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Unwinder\RTSS");
            if (k?.GetValue("InstallDir") is string dir && File.Exists(Path.Combine(dir, "RTSS.exe"))) return dir;
        }
        catch (System.Security.SecurityException ex)
        {
            Log.Warn("Registro do RTSS inacessível: " + ex.Message);
        }
        var def = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "RivaTuner Statistics Server");
        return File.Exists(Path.Combine(def, "RTSS.exe")) ? def : null;
    }

    public void SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (enabled)
            {
                if (FindInstall() == null)
                    throw new ServiceException("rtss_not_installed", "O RivaTuner Statistics Server não está instalado.");
                if (!IsRunning())
                    throw new ServiceException("rtss_not_running", "O RivaTuner Statistics Server está instalado, mas não está em execução. Abra o RTSS e tente novamente.");
                if (!UpdateOsd(BuildText()))
                    throw new ServiceException("rtss_unavailable", "Não foi possível acessar a memória compartilhada do RTSS (versão incompatível ou sem slot livre).");
                _enabled = true;
                _timer ??= new Timer(_ => Tick(), null, 1000, 1000);
            }
            else
            {
                _enabled = false;
                _timer?.Dispose();
                _timer = null;
                ReleaseOsd();
            }
        }
    }

    private void Tick()
    {
        lock (_lock)
        {
            if (!_enabled) return;
            try
            {
                UpdateOsd(BuildText());
            }
            catch (Exception ex)
            {
                Log.Warn("Atualização do OSD do RTSS falhou: " + ex.Message);
            }
        }
    }

    private string BuildText()
    {
        var items = _settings.Get().Overlay.Items;
        var g = _games.Latest;
        var s = _sensors.Latest;
        var inv = CultureInfo.InvariantCulture;
        var lines = new List<string>();
        string F(double? v, string fmt) => v.HasValue ? v.Value.ToString(fmt, inv) : "-";

        if (items.Contains("fps") || items.Contains("frametime"))
        {
            var parts = new List<string>();
            if (items.Contains("fps")) parts.Add(g != null ? $"FPS {g.Fps:0} (1% {g.Fps1Low:0})" : "FPS -");
            if (items.Contains("frametime")) parts.Add(g != null ? $"{g.FrameTimeMs.ToString("0.0", inv)} ms" : "- ms");
            lines.Add(string.Join("  ", parts));
        }
        if (items.Contains("cpu") || items.Contains("temps") || items.Contains("clocks"))
        {
            var p = new List<string> { "CPU" };
            if (items.Contains("cpu")) p.Add($"{F(s?.Cpu.LoadPct, "0")}%");
            if (items.Contains("temps")) p.Add($"{F(s?.Cpu.TempC, "0")}°C");
            if (items.Contains("clocks")) p.Add($"{F(s?.Cpu.ClockMhz, "0")} MHz");
            lines.Add(string.Join(" ", p));
        }
        if (items.Contains("gpu") || items.Contains("temps") || items.Contains("clocks") || items.Contains("vram"))
        {
            var p = new List<string> { "GPU" };
            if (items.Contains("gpu")) p.Add($"{F(s?.Gpu?.LoadPct, "0")}%");
            if (items.Contains("temps")) p.Add($"{F(s?.Gpu?.TempC, "0")}°C");
            if (items.Contains("clocks")) p.Add($"{F(s?.Gpu?.CoreClockMhz, "0")} MHz");
            if (items.Contains("vram")) p.Add($"VRAM {F(s?.Gpu?.VramUsedMb, "0")} MB");
            lines.Add(string.Join(" ", p));
        }
        if (items.Contains("ram"))
            lines.Add($"RAM {F(s != null ? s.Ram.UsedMb / 1024 : null, "0.0")} GB");
        return string.Join("\n", lines);
    }

    /// <summary>Escreve o texto no slot do Zeno. Retorna false se a memória do RTSS não estiver disponível.</summary>
    public static bool UpdateOsd(string text, string mapName = MapName)
    {
        return WithMemory(mapName, (view, osdEntrySize, osdArrOffset, osdArrSize, version) =>
        {
            for (int pass = 0; pass < 2; pass++)
            {
                for (int entry = 1; entry < osdArrSize; entry++)
                {
                    long e = osdArrOffset + (long)entry * osdEntrySize;
                    var owner = ReadString(view, e + EntryOwner, OwnerLen);
                    if (pass == 1 && owner.Length == 0)
                    {
                        WriteString(view, e + EntryOwner, Owner, OwnerLen);
                        owner = Owner;
                    }
                    if (owner != Owner) continue;

                    if (version >= 0x00020007)
                    {
                        if (version >= 0x0002000E)
                        {
                            // Lock do OSD (v2.14+): se o renderizador estiver lendo, pula esta atualização.
                            if (!TryLock(view)) return true;
                            try
                            {
                                WriteString(view, e + EntryOsdEx, text, OsdExLen);
                            }
                            finally
                            {
                                view.Write(OffBusy, 0);
                            }
                        }
                        else
                        {
                            WriteString(view, e + EntryOsdEx, text, OsdExLen);
                        }
                    }
                    else
                    {
                        WriteString(view, e + EntryOsd, text, OsdLen);
                    }
                    view.Write(OffOsdFrame, view.ReadUInt32(OffOsdFrame) + 1);
                    return true;
                }
            }
            return false;
        });
    }

    /// <summary>Libera (zera) o slot do Zeno.</summary>
    public static void ReleaseOsd(string mapName = MapName)
    {
        WithMemory(mapName, (view, osdEntrySize, osdArrOffset, osdArrSize, _) =>
        {
            var zero = new byte[osdEntrySize];
            for (int entry = 1; entry < osdArrSize; entry++)
            {
                long e = osdArrOffset + (long)entry * osdEntrySize;
                if (ReadString(view, e + EntryOwner, OwnerLen) == Owner)
                {
                    view.WriteArray(e, zero, 0, zero.Length);
                    view.Write(OffOsdFrame, view.ReadUInt32(OffOsdFrame) + 1);
                }
            }
            return true;
        });
    }

    private static unsafe bool TryLock(MemoryMappedViewAccessor view)
    {
        byte* ptr = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            ptr += view.PointerOffset;
            int* busy = (int*)(ptr + OffBusy);
            // Equivalente a _interlockedbittestandset(&dwBusy, 0): retorna o valor anterior do bit 0.
            int prev = Interlocked.Or(ref *busy, 1);
            return (prev & 1) == 0;
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private delegate bool MemoryAction(MemoryMappedViewAccessor view, int osdEntrySize, int osdArrOffset, int osdArrSize, uint version);

    private static bool WithMemory(string mapName, MemoryAction action)
    {
        MemoryMappedFile mmf;
        try
        {
            mmf = MemoryMappedFile.OpenExisting(mapName, MemoryMappedFileRights.ReadWrite);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Warn("Sem acesso à memória do RTSS: " + ex.Message);
            return false;
        }
        using (mmf)
        using (var view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite))
        {
            if (view.Capacity < 0x28) return false;
            if (view.ReadUInt32(0) != Signature) return false;
            uint version = view.ReadUInt32(OffVersion);
            if (version < 0x00020000) return false;
            int entrySize = (int)view.ReadUInt32(OffOsdEntrySize);
            int arrOffset = (int)view.ReadUInt32(OffOsdArrOffset);
            int arrSize = (int)view.ReadUInt32(OffOsdArrSize);
            if (entrySize < EntryOsdEx || arrOffset <= 0 || arrSize <= 1) return false;
            if (arrOffset + (long)entrySize * arrSize > view.Capacity) return false;
            if (version >= 0x00020007 && entrySize < EntryOsdEx + OsdExLen) return false;
            return action(view, entrySize, arrOffset, arrSize, version);
        }
    }

    private static string ReadString(MemoryMappedViewAccessor view, long offset, int max)
    {
        var buf = new byte[max];
        view.ReadArray(offset, buf, 0, max);
        int len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = max;
        return Ansi.GetString(buf, 0, len);
    }

    private static void WriteString(MemoryMappedViewAccessor view, long offset, string s, int max)
    {
        var bytes = Ansi.GetBytes(s);
        int n = Math.Min(bytes.Length, max - 1);
        var buf = new byte[n + 1];
        Array.Copy(bytes, buf, n);
        view.WriteArray(offset, buf, 0, buf.Length);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            if (_enabled) ReleaseOsd();
            _enabled = false;
        }
    }
}
