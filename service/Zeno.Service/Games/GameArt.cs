using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Zeno.Service.Data;
using Zeno.Service.Util;

namespace Zeno.Service.Games;

/// <summary>Identidade visual de um jogo: nome, ícone do executável e arte da Steam (quando houver).</summary>
public sealed record GameArtInfo(string Process, string? Name, string? ExePath, string? Icon, string? Banner, string? Store);

/// <summary>
/// Acha o executável de um jogo pelo nome do processo e devolve nome, ícone e arte. Fontes, em ordem:
/// caminho gravado quando a sessão começou, processo em execução, manifests da Epic e bibliotecas da Steam.
/// </summary>
public sealed partial class GameArt
{
    private const string PathKeyPrefix = "gamepath:";
    private readonly Database _db;
    private readonly ConcurrentDictionary<string, GameArtInfo> _cache = new(StringComparer.OrdinalIgnoreCase);
    private List<Installed>? _installed;
    private DateTime _installedAt;

    private sealed record Installed(string Name, string Dir, string Store, string? SteamAppId);

    public GameArt(Database db) => _db = db;

    /// <summary>Guarda o caminho do executável do jogo (chamado quando a sessão começa).</summary>
    public void Remember(string process, int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            var path = p.MainModule?.FileName;
            if (string.IsNullOrEmpty(path)) return;
            _db.SetValue(PathKeyPrefix + process.ToLowerInvariant(), path);
            _cache.TryRemove(process, out _);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    public Dictionary<string, GameArtInfo> Get(IEnumerable<string> processes)
    {
        var result = new Dictionary<string, GameArtInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var proc in processes.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(100))
            result[proc] = _cache.GetOrAdd(proc, Resolve);
        return result;
    }

    private GameArtInfo Resolve(string process)
    {
        var exe = FindExe(process);
        var lib = exe != null ? InstalledGames().FirstOrDefault(g => exe.StartsWith(g.Dir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) : null;
        lib ??= InstalledGames().FirstOrDefault(g => FindFile(g.Dir, process) is { } f && (exe ??= f) != null);
        string? banner = lib?.SteamAppId is { } appId ? SteamBanner(appId) : null;
        var name = lib?.Name ?? (exe != null ? ProductName(exe) : null);
        return new GameArtInfo(process, name, exe, IconExtractor.DataUrl(exe, 96), banner, lib?.Store);
    }

    private string? FindExe(string process)
    {
        var saved = _db.GetValue(PathKeyPrefix + process.ToLowerInvariant());
        if (saved != null && File.Exists(saved)) return saved;
        try
        {
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(process)))
            {
                using (p)
                {
                    try
                    {
                        if (p.MainModule?.FileName is { } f && File.Exists(f)) return f;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                    }
                }
            }
        }
        catch (InvalidOperationException)
        {
        }
        return null;
    }

    private static string? ProductName(string exe)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(exe);
            var n = (v.ProductName ?? v.FileDescription)?.Trim();
            return string.IsNullOrEmpty(n) ? null : n;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Procura o executável dentro da pasta do jogo (até 4 níveis).</summary>
    private static string? FindFile(string dir, string file)
    {
        if (!Directory.Exists(dir)) return null;
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
            return Directory.EnumerateFiles(dir, file, opts).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private List<Installed> InstalledGames()
    {
        if (_installed != null && DateTime.UtcNow - _installedAt < TimeSpan.FromMinutes(10)) return _installed;
        var list = new List<Installed>();
        list.AddRange(EpicGames());
        list.AddRange(SteamGames());
        _installedAt = DateTime.UtcNow;
        return _installed = list;
    }

    private static IEnumerable<Installed> EpicGames()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
        if (!Directory.Exists(dir)) yield break;
        foreach (var f in Directory.EnumerateFiles(dir, "*.item"))
        {
            Installed? item = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                var r = doc.RootElement;
                var name = r.TryGetProperty("DisplayName", out var n) ? n.GetString() : null;
                var loc = r.TryGetProperty("InstallLocation", out var l) ? l.GetString() : null;
                // Itens de conteúdo adicional não têm executável próprio.
                var launch = r.TryGetProperty("LaunchExecutable", out var le) ? le.GetString() : null;
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(loc) && !string.IsNullOrEmpty(launch))
                    item = new Installed(name.Replace("®", "").Replace("™", "").Trim(), loc, "Epic Games", null);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
            {
            }
            if (item != null) yield return item;
        }
    }

    private static string? SteamRoot()
    {
        var p = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
        return p != null && Directory.Exists(p) ? p.Replace('/', '\\') : null;
    }

    private static IEnumerable<Installed> SteamGames()
    {
        var root = SteamRoot();
        if (root == null) yield break;
        var libs = new List<string> { root };
        try
        {
            var vdf = File.ReadAllText(Path.Combine(root, @"steamapps\libraryfolders.vdf"));
            libs.AddRange(VdfPath().Matches(vdf).Select(m => m.Groups[1].Value.Replace(@"\\", @"\")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var apps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var acf in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                Installed? item = null;
                try
                {
                    var t = File.ReadAllText(acf);
                    var id = AcfField(t, "appid");
                    var name = AcfField(t, "name");
                    var dir = AcfField(t, "installdir");
                    if (id != null && name != null && dir != null)
                        item = new Installed(name, Path.Combine(apps, "common", dir), "Steam", id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
                if (item != null) yield return item;
            }
        }
    }

    private static string? AcfField(string text, string key)
    {
        var m = Regex.Match(text, "\"" + key + "\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Banner horizontal da biblioteca da Steam (header.jpg), já baixado pelo próprio cliente.</summary>
    private static string? SteamBanner(string appId)
    {
        var root = SteamRoot();
        if (root == null) return null;
        var cache = Path.Combine(root, @"appcache\librarycache");
        foreach (var f in new[] { Path.Combine(cache, appId, "header.jpg"), Path.Combine(cache, appId + "_header.jpg") })
        {
            try
            {
                var info = new FileInfo(f);
                if (info.Exists && info.Length is > 0 and < 2_000_000)
                    return "data:image/jpeg;base64," + Convert.ToBase64String(File.ReadAllBytes(f));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return null;
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"")]
    private static partial Regex VdfPath();
}
