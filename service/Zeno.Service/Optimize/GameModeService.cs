using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Zeno.Service.Data;
using Zeno.Service.Protocol;
using Zeno.Service.Util;

namespace Zeno.Service.Optimize;

public sealed record BackgroundApp(string Process, string Name, double? MemoryMb, int? Count);

public sealed record GameModeItem(string Id, string Title, string Description, bool Active, bool Supported, string? UnsupportedReason,
    bool RequiresRestart, bool Undoable, string? State, IReadOnlyList<BackgroundApp>? Apps);

public sealed record GameModeStatus(bool Active, IReadOnlyList<GameModeItem> Items);

public sealed record GameModeItemResult(string Id, bool Ok, string Message);

public sealed record GameModeResult(IReadOnlyList<GameModeItemResult> Results, bool RebootRequired);

/// <summary>Modo Jogo: ajustes de um clique, com o estado anterior guardado para reverter exatamente.</summary>
public sealed partial class GameModeService
{
    public static readonly string[] ItemIds = { "ultimatePowerPlan", "windowsGameMode", "hags", "closeBackgroundApps", "clearShaderCache", "disableXboxGameBarCapture" };

    private const string KvState = "gamemode.saved";
    private const string KvStateSig = "gamemode.saved.sig";
    private const string Purpose = "gamemode.saved";

    /// <summary>
    /// Estado anterior ao Modo Jogo, assinado (ver <see cref="Integrity"/>): o desativar roda como administrador
    /// e restaura valores de registro em HKLM a partir dele. Estado alterado fora do Zeno é recusado.
    /// </summary>
    private Saved? LoadSaved(bool forRestore)
    {
        var json = _db.GetValue(KvState);
        if (json == null) return null;
        if (!Integrity.Verify(_db.GetValue(KvStateSig), Purpose, json))
        {
            if (forRestore)
                throw new ServiceException("integrity_failed", Integrity.Available
                    ? "O estado salvo do Modo Jogo foi alterado fora do Zeno (ou é de uma versão sem proteção) e não será usado. Ajuste plano de energia e Game Bar pelas configurações do Windows."
                    : "Desativar o Modo Jogo exige o Zeno com permissão de administrador.");
            Log.Warn("Estado do Modo Jogo sem assinatura válida; ignorado.");
            return null;
        }
        return JsonSerializer.Deserialize<Saved>(json, Json.Options);
    }

    private void StoreSaved(Saved saved)
    {
        var json = JsonSerializer.Serialize(saved, Json.Options);
        _db.SetValue(KvState, json);
        if (Integrity.Sign(Purpose, json) is { } sig) _db.SetValue(KvStateSig, sig);
        else _db.DeleteValue(KvStateSig);
    }

    private void ClearSaved()
    {
        _db.DeleteValue(KvState);
        _db.DeleteValue(KvStateSig);
    }

    /// <summary>Atualização a partir de versão sem assinatura: assina o estado existente uma única vez.</summary>
    private void SignLegacyOnce()
    {
        if (_db.GetValue(KvState) is not { } json || _db.GetValue(KvStateSig) != null) return;
        if (!Integrity.Available || !Integrity.TryClaimOnce("gamemode-legacy-signed")) return;
        _db.SetValue(KvStateSig, Integrity.Sign(Purpose, json)!);
    }
    private const string KvUltimate = "power.ultimateGuid";
    private const string GameBarPath = @"Software\Microsoft\GameBar";
    private const string GraphicsDriversPath = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    private const string GameConfigStorePath = @"System\GameConfigStore";
    private const string GameDvrPath = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";

    /// <summary>Processos pesados conhecidos que podem ser fechados (nunca processos do sistema). nome do exe → nome amigável.</summary>
    internal static readonly IReadOnlyDictionary<string, string> KnownApps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["firefox"] = "Firefox",
        ["opera"] = "Opera",
        ["brave"] = "Brave",
        ["OneDrive"] = "OneDrive",
        ["ms-teams"] = "Microsoft Teams",
        ["Teams"] = "Microsoft Teams (clássico)",
        ["Spotify"] = "Spotify",
        ["EpicGamesLauncher"] = "Epic Games Launcher",
        ["Battle.net"] = "Battle.net",
        ["EADesktop"] = "EA app",
        ["GalaxyClient"] = "GOG Galaxy",
        ["upc"] = "Ubisoft Connect",
        ["slack"] = "Slack",
        ["Zoom"] = "Zoom",
        ["WhatsApp"] = "WhatsApp",
        ["Telegram"] = "Telegram",
        ["Dropbox"] = "Dropbox",
        ["GoogleDriveFS"] = "Google Drive",
        ["Creative Cloud"] = "Adobe Creative Cloud",
        ["Discord"] = "Discord",
    };

    private readonly Database _db;
    private readonly ActionLog _actions;

    public GameModeService(Database db, ActionLog actions)
    {
        _db = db;
        _actions = actions;
        _actions.RegisterUndo("gamemode.apply", (data, ct) => Task.FromResult(RestoreSaved(data.Deserialize<Saved>(Json.Options)!).Message));
        SignLegacyOnce();
    }

    private sealed record Saved(Guid? PowerPlan, RegSnap? GameMode, RegSnap? Hags, RegSnap? GameDvr, RegSnap? AppCapture, string AppliedAt);

    // ------------------------------------------------------------------ status

    public GameModeStatus Status()
    {
        var items = new List<GameModeItem>();

        // Plano Desempenho Máximo
        try
        {
            var active = PowerPlans.Active();
            var ult = FindUltimate();
            items.Add(new GameModeItem("ultimatePowerPlan", "Plano Desempenho Máximo",
                "Mantém CPU e barramentos sempre em alto desempenho (gasta mais energia).",
                ult != null && active == ult, true, null, false, true, "Plano atual: " + (PowerPlans.Name(active) ?? active.ToString()), null));
        }
        catch (ServiceException ex)
        {
            items.Add(new GameModeItem("ultimatePowerPlan", "Plano Desempenho Máximo", "", false, false, ex.Message, false, true, null, null));
        }

        // Modo de Jogo do Windows (padrão ligado quando o valor não existe)
        var gm = RegSnap.GetDword("HKCU", GameBarPath, "AutoGameModeEnabled");
        items.Add(new GameModeItem("windowsGameMode", "Modo de Jogo do Windows",
            "Prioriza o jogo e evita que o Windows Update instale ou reinicie durante a partida.",
            gm != 0, true, null, false, true, gm == 0 ? "Desligado" : "Ligado", null));

        // HAGS
        var (hagsSupported, hagsEnabled) = QueryHags();
        var hagsReg = RegSnap.GetDword("HKLM", GraphicsDriversPath, "HwSchMode");
        items.Add(new GameModeItem("hags", "Agendamento de GPU acelerado por hardware",
            "A placa de vídeo gerencia a própria memória de vídeo; pode reduzir a latência. Exige reiniciar.",
            hagsReg == 2 || hagsEnabled == true, hagsSupported != false,
            hagsSupported == false ? "A placa de vídeo ou o driver atual não suportam este recurso." : null,
            true, true, hagsEnabled == true ? "Ligado agora" : hagsReg == 2 ? "Ligado (após reiniciar)" : "Desligado", null));

        // Apps em segundo plano
        var apps = RunningKnownApps();
        items.Add(new GameModeItem("closeBackgroundApps", "Fechar apps pesados em segundo plano",
            "Libera memória e CPU. Você escolhe quais fechar; nada do sistema é fechado.",
            false, true, null, false, false, apps.Count == 0 ? "Nenhum app pesado conhecido aberto" : $"{apps.Count} app(s) abertos", apps));

        // Cache de shaders
        var dirs = ShaderCacheDirs().Where(Directory.Exists).ToList();
        double mb = dirs.Sum(DirSizeMb);
        items.Add(new GameModeItem("clearShaderCache", "Limpar cache de shaders",
            "Apaga caches do DirectX e do fabricante da GPU; corrige travadinhas após trocar o driver. Os jogos recompilam os shaders na próxima abertura.",
            false, dirs.Count > 0, dirs.Count == 0 ? "Nenhum cache de shader encontrado." : null, false, false,
            dirs.Count == 0 ? null : $"{mb:0} MB em cache", null));

        // Captura da Xbox Game Bar
        var dvr = RegSnap.GetDword("HKCU", GameConfigStorePath, "GameDVR_Enabled");
        var cap = RegSnap.GetDword("HKCU", GameDvrPath, "AppCaptureEnabled");
        bool captureOff = dvr == 0 && cap == 0;
        items.Add(new GameModeItem("disableXboxGameBarCapture", "Desligar a gravação em segundo plano da Xbox Game Bar",
            "Evita que o Windows grave a tela durante o jogo (consome GPU e disco).",
            captureOff, true, null, false, true, captureOff ? "Gravação desligada" : "Gravação permitida", null));

        return new GameModeStatus(_db.GetValue(KvState) != null, items);
    }

    private Guid? FindUltimate()
    {
        var list = PowerPlans.List();
        if (list.Contains(PowerPlans.UltimateTemplate)) return PowerPlans.UltimateTemplate;
        if (Guid.TryParse(_db.GetValue(KvUltimate), out var g) && list.Contains(g)) return g;
        return null;
    }

    // ------------------------------------------------------------------ apply / revert

    public GameModeResult Apply(IReadOnlyList<string> items, IReadOnlyList<string> closeApps, string origin)
    {
        foreach (var i in items)
            if (!ItemIds.Contains(i)) throw new ServiceException("invalid_params", "Item do Modo Jogo desconhecido: " + i);
        bool needsAdmin = items.Contains("hags");
        if (needsAdmin && !Native.IsAdministrator()) throw new ServiceException("not_admin", "Ligar o agendamento de GPU exige o Zeno rodando como administrador.");

        // Estado anterior: se já há um salvo (Modo Jogo já ativo), preserva o original e só completa o que faltar.
        var prev = LoadSaved(forRestore: false);
        var saved = new Saved(
            prev?.PowerPlan ?? (items.Contains("ultimatePowerPlan") ? PowerPlans.Active() : null),
            prev?.GameMode ?? (items.Contains("windowsGameMode") ? RegSnap.Capture("HKCU", GameBarPath, "AutoGameModeEnabled") : null),
            prev?.Hags ?? (items.Contains("hags") ? RegSnap.Capture("HKLM", GraphicsDriversPath, "HwSchMode") : null),
            prev?.GameDvr ?? (items.Contains("disableXboxGameBarCapture") ? RegSnap.Capture("HKCU", GameConfigStorePath, "GameDVR_Enabled") : null),
            prev?.AppCapture ?? (items.Contains("disableXboxGameBarCapture") ? RegSnap.Capture("HKCU", GameDvrPath, "AppCaptureEnabled") : null),
            prev?.AppliedAt ?? Iso.Now());
        StoreSaved(saved);

        var id = _actions.Begin(origin, "gamemode.apply", "Ativar Modo Jogo", new { items, closeApps }, saved);
        var results = new List<GameModeItemResult>();
        bool reboot = false;
        void Do(string item, Func<string> f)
        {
            if (!items.Contains(item)) return;
            try
            {
                results.Add(new GameModeItemResult(item, true, f()));
            }
            catch (Exception ex) when (ex is ServiceException or UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                results.Add(new GameModeItemResult(item, false, ex.Message));
            }
        }

        Do("ultimatePowerPlan", () =>
        {
            var g = FindUltimate();
            if (g == null)
            {
                g = PowerPlans.Duplicate(PowerPlans.UltimateTemplate);
                _db.SetValue(KvUltimate, g.Value.ToString());
            }
            PowerPlans.SetActive(g.Value);
            return "Plano Desempenho Máximo ativado.";
        });
        Do("windowsGameMode", () =>
        {
            RegSnap.SetDword("HKCU", GameBarPath, "AutoGameModeEnabled", 1);
            return "Modo de Jogo do Windows ligado.";
        });
        Do("hags", () =>
        {
            if (QueryHags().Supported == false) throw new ServiceException("unsupported", "A placa de vídeo ou o driver não suportam o agendamento de GPU.");
            RegSnap.SetDword("HKLM", GraphicsDriversPath, "HwSchMode", 2);
            reboot = true;
            return "Agendamento de GPU ligado; vale depois de reiniciar.";
        });
        Do("closeBackgroundApps", () => CloseApps(closeApps));
        Do("clearShaderCache", ClearShaderCache);
        Do("disableXboxGameBarCapture", () =>
        {
            RegSnap.SetDword("HKCU", GameConfigStorePath, "GameDVR_Enabled", 0);
            RegSnap.SetDword("HKCU", GameDvrPath, "AppCaptureEnabled", 0);
            return "Gravação em segundo plano desligada.";
        });

        _actions.Complete(id, string.Join(" ", results.Select(r => (r.Ok ? "" : "Falhou: ") + r.Message)));
        return new GameModeResult(results, reboot);
    }

    public GameModeResult Revert(string origin)
    {
        if (_db.GetValue(KvState) == null) throw new ServiceException("not_active", "O Modo Jogo não está ativo.");
        var saved = LoadSaved(forRestore: true)!;
        var id = _actions.Begin(origin, "gamemode.revert", "Desativar Modo Jogo", null, null);
        var r = RestoreSaved(saved);
        _actions.Complete(id, r.Message);
        return new GameModeResult(r.Results, r.Reboot);
    }

    private (string Message, List<GameModeItemResult> Results, bool Reboot) RestoreSaved(Saved s)
    {
        var results = new List<GameModeItemResult>();
        bool reboot = false;
        void Do(string item, bool when, Action a, string msg)
        {
            if (!when) return;
            try
            {
                a();
                results.Add(new GameModeItemResult(item, true, msg));
            }
            catch (Exception ex) when (ex is ServiceException or UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                results.Add(new GameModeItemResult(item, false, ex.Message));
            }
        }
        Do("ultimatePowerPlan", s.PowerPlan != null, () => PowerPlans.SetActive(s.PowerPlan!.Value), "Plano de energia anterior restaurado.");
        Do("windowsGameMode", s.GameMode != null, () => s.GameMode!.Restore(), "Modo de Jogo do Windows como antes.");
        Do("hags", s.Hags != null, () =>
        {
            var cur = RegSnap.GetDword("HKLM", GraphicsDriversPath, "HwSchMode");
            s.Hags!.Restore();
            reboot = cur != RegSnap.GetDword("HKLM", GraphicsDriversPath, "HwSchMode");
        }, "Agendamento de GPU como antes (vale depois de reiniciar).");
        Do("disableXboxGameBarCapture", s.GameDvr != null || s.AppCapture != null, () =>
        {
            s.GameDvr?.Restore();
            s.AppCapture?.Restore();
        }, "Gravação da Game Bar como antes.");
        ClearSaved();
        var msg = "Configurações anteriores restauradas. Apps fechados e cache limpo não têm como desfazer.";
        if (results.Any(r => !r.Ok)) msg = "Restauração parcial: " + string.Join(" ", results.Where(r => !r.Ok).Select(r => r.Message));
        return (msg, results, reboot);
    }

    // ------------------------------------------------------------------ apps

    internal static List<BackgroundApp> RunningKnownApps()
    {
        var list = new List<BackgroundApp>();
        int self = Environment.ProcessId;
        foreach (var (exe, name) in KnownApps)
        {
            var procs = Process.GetProcessesByName(exe);
            try
            {
                var mine = procs.Where(p => p.Id != self && SameSession(p)).ToList();
                if (mine.Count == 0) continue;
                double mem = 0;
                foreach (var p in mine)
                {
                    try
                    {
                        mem += p.WorkingSet64 / 1048576.0;
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
                list.Add(new BackgroundApp(exe + ".exe", name, Math.Round(mem), mine.Count));
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        return list.OrderByDescending(a => a.MemoryMb).ToList();
    }

    private static bool SameSession(Process p)
    {
        try
        {
            return p.SessionId == Process.GetCurrentProcess().SessionId;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string CloseApps(IReadOnlyList<string> closeApps)
    {
        if (closeApps.Count == 0) return "Nenhum app marcado para fechar.";
        var closed = new List<string>();
        var failed = new List<string>();
        foreach (var raw in closeApps)
        {
            var exe = raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw[..^4] : raw;
            if (!KnownApps.TryGetValue(exe, out var name))
            {
                failed.Add(raw + " (não está na lista de apps permitidos)");
                continue;
            }
            var procs = Process.GetProcessesByName(exe).Where(SameSession).ToList();
            try
            {
                foreach (var p in procs)
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
                var deadline = DateTime.UtcNow.AddSeconds(6);
                foreach (var p in procs)
                {
                    try
                    {
                        var left = deadline - DateTime.UtcNow;
                        if (left > TimeSpan.Zero) p.WaitForExit(left);
                        if (!p.HasExited) p.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                    }
                }
                bool any = Process.GetProcessesByName(exe).Any(SameSession);
                (any ? failed : closed).Add(name);
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        var msg = closed.Count > 0 ? "Fechados: " + string.Join(", ", closed) + "." : "";
        if (failed.Count > 0) msg += (msg.Length > 0 ? " " : "") + "Não fechados: " + string.Join(", ", failed) + ".";
        return msg;
    }

    // ------------------------------------------------------------------ cache de shaders

    internal static IEnumerable<string> ShaderCacheDirs()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var localLow = Path.Combine(Path.GetDirectoryName(local)!, "LocalLow");
        yield return Path.Combine(local, "D3DSCache");
        foreach (var d in new[] { "DxCache", "DxcCache", "GLCache", "VkCache" }) yield return Path.Combine(local, "AMD", d);
        foreach (var d in new[] { "DXCache", "GLCache" }) yield return Path.Combine(local, "NVIDIA", d);
        yield return Path.Combine(localLow, "NVIDIA", "PerDriverVersion", "DXCache");
        yield return Path.Combine(localLow, "NVIDIA", "PerDriverVersion", "GLCache");
        yield return Path.Combine(local, "Intel", "ShaderCache");
    }

    private static double DirSizeMb(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f =>
            {
                try
                {
                    return new FileInfo(f).Length;
                }
                catch (IOException)
                {
                    return 0L;
                }
            }) / 1048576.0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    internal static string ClearShaderCache()
    {
        long freed = 0;
        int skipped = 0;
        foreach (var dir in ShaderCacheDirs().Where(Directory.Exists))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var f in files)
            {
                try
                {
                    var len = new FileInfo(f).Length;
                    File.Delete(f);
                    freed += len;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped++; // em uso por um jogo/driver: pula
                }
            }
        }
        return $"{freed / 1048576.0:0} MB de cache de shaders apagados" + (skipped > 0 ? $" ({skipped} arquivo(s) em uso foram pulados)." : ".");
    }

    // ------------------------------------------------------------------ HAGS (D3DKMT WDDM 2.7 caps)

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ADAPTERINFO
    {
        public uint hAdapter;
        public long AdapterLuid;
        public uint NumOfSources;
        public int bPrecisePresentRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ENUMADAPTERS2
    {
        public uint NumAdapters;
        public IntPtr pAdapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_QUERYADAPTERINFO
    {
        public uint hAdapter;
        public int Type;
        public IntPtr pPrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_CLOSEADAPTER
    {
        public uint hAdapter;
    }

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 p);

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO p);

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER p);

    private const int KMTQAITYPE_WDDM_2_7_CAPS = 70;

    /// <summary>(suportado por algum adaptador, ligado agora). null = não foi possível consultar.</summary>
    internal static (bool? Supported, bool? Enabled) QueryHags()
    {
        try
        {
            var e = new D3DKMT_ENUMADAPTERS2();
            if (D3DKMTEnumAdapters2(ref e) != 0 || e.NumAdapters == 0) return (null, null);
            int sz = Marshal.SizeOf<D3DKMT_ADAPTERINFO>();
            e.pAdapters = Marshal.AllocHGlobal(sz * (int)e.NumAdapters);
            try
            {
                if (D3DKMTEnumAdapters2(ref e) != 0) return (null, null);
                bool supported = false, enabled = false, queried = false;
                var caps = Marshal.AllocHGlobal(4);
                try
                {
                    for (int i = 0; i < e.NumAdapters; i++)
                    {
                        var a = Marshal.PtrToStructure<D3DKMT_ADAPTERINFO>(e.pAdapters + i * sz);
                        Marshal.WriteInt32(caps, 0);
                        var q = new D3DKMT_QUERYADAPTERINFO { hAdapter = a.hAdapter, Type = KMTQAITYPE_WDDM_2_7_CAPS, pPrivateDriverData = caps, PrivateDriverDataSize = 4 };
                        if (D3DKMTQueryAdapterInfo(ref q) == 0)
                        {
                            queried = true;
                            int v = Marshal.ReadInt32(caps);
                            supported |= (v & 1) != 0; // HwSchSupported
                            enabled |= (v & 2) != 0;   // HwSchEnabled
                        }
                        var c = new D3DKMT_CLOSEADAPTER { hAdapter = a.hAdapter };
                        D3DKMTCloseAdapter(ref c);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(caps);
                }
                return queried ? (supported, enabled) : (null, null);
            }
            finally
            {
                Marshal.FreeHGlobal(e.pAdapters);
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return (null, null);
        }
    }
}
