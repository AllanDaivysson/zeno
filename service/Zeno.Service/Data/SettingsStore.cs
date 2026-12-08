using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Zeno.Service.Protocol;

namespace Zeno.Service.Data;

public sealed class AlertSettings
{
    public bool Enabled { get; set; } = true;
    public double CpuTempLimit { get; set; } = 90;
    public double GpuTempLimit { get; set; } = 85;
}

public sealed class OverlaySettings
{
    public string Hotkey { get; set; } = "Shift+F10";
    public string Position { get; set; } = "top-left";
    public bool UseRtss { get; set; }
    public List<string> Items { get; set; } = new() { "fps", "frametime", "cpu", "gpu", "temps" };
    public OverlayStyle Style { get; set; } = new();
}

/// <summary>Aparência do overlay. Cores em #RRGGBB; LabelColor "auto" = uma cor por métrica.</summary>
public sealed class OverlayStyle
{
    public string TextColor { get; set; } = "#F2F2F2";
    public string LabelColor { get; set; } = "auto";
    public string BgColor { get; set; } = "#0A0A10";
    /// <summary>0 = sem fundo; 100 = fundo opaco.</summary>
    public int BgOpacity { get; set; } = 62;
    /// <summary>Tamanho do texto em % (80–160).</summary>
    public int Scale { get; set; } = 100;
    /// <summary>Contorno escuro no texto (deixa legível sem fundo).</summary>
    public bool Shadow { get; set; } = true;
}

public sealed class Settings
{
    public AlertSettings Alerts { get; set; } = new();
    public bool HistoryEnabled { get; set; } = true;
    public OverlaySettings Overlay { get; set; } = new();
    public bool Autostart { get; set; }
    public string Theme { get; set; } = "system";

    /// <summary>
    /// A IA pode executar ações de risco "seguro" (só verificam ou têm desfazer) sem pedir aprovação.
    /// DESLIGADO por padrão: só quem ligar explicitamente em Ajustes tem execução automática.
    /// Ações moderadas e críticas pedem aprovação sempre, independentemente disto.
    /// </summary>
    public bool AiAutoSafeActions { get; set; }

    /// <summary>Registra consentimento explícito dado nesta versão para a execução automática segura.</summary>
    public bool AiAutoSafeActionsConsentRecorded { get; set; }

    /// <summary>
    /// A atualização desligou uma permissão de execução automática concedida por versão anterior. O app mostra
    /// um aviso até a pessoa decidir de novo (ligar/desligar) ou dispensar.
    /// </summary>
    public bool AiAutoSafeActionsRevokedNotice { get; set; }

    /// <summary>Somente leitura para o app: indica se há chave da API salva. A chave nunca sai do serviço.</summary>
    public bool AiKeySet { get; set; }

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, Json.Options), Json.Options)!;
}

/// <summary>
/// Persiste settings.json e a chave da API Claude (criptografada com DPAPI, escopo CurrentUser) em
/// %LOCALAPPDATA%\Zeno. Thread-safe.
/// </summary>
public sealed class SettingsStore
{
    public static readonly string[] Positions = { "top-left", "top-right", "bottom-left", "bottom-right" };
    public static readonly string[] OverlayItems = { "fps", "frametime", "cpu", "gpu", "ram", "vram", "temps", "clocks" };
    public static readonly string[] Themes = { "light", "dark", "system" };

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Zeno.Service.AiKey.v1");

    private readonly string _settingsPath;
    private readonly string _keyPath;
    private readonly object _lock = new();
    private Settings _current;

    public event Action<Settings>? Changed;

    public SettingsStore(string dataDir)
    {
        _settingsPath = Path.Combine(dataDir, "settings.json");
        _keyPath = Path.Combine(dataDir, "aikey.bin");
        _current = Load(out var migrated);
        if (migrated) Save(_current);
    }

    public Settings Get()
    {
        lock (_lock)
        {
            var s = _current.Clone();
            s.AiKeySet = File.Exists(_keyPath);
            return s;
        }
    }

    private Settings Load(out bool migrated)
    {
        migrated = false;
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                using var doc = JsonDocument.Parse(json);
                var hasConsentMarker = doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("aiAutoSafeActionsConsentRecorded", out _);
                var s = JsonSerializer.Deserialize<Settings>(json, Json.Options);
                if (s != null)
                {
                    if (!hasConsentMarker)
                    {
                        // Versões anteriores podiam manter a permissão ligada sem consentimento registrado.
                        if (s.AiAutoSafeActions)
                        {
                            s.AiAutoSafeActionsRevokedNotice = true;
                            Log.Warn("Migração: a execução automática da IA estava ligada por uma versão anterior e foi DESLIGADA; a pessoa precisa decidir de novo em Ajustes.");
                        }
                        s.AiAutoSafeActions = false;
                        s.AiAutoSafeActionsConsentRecorded = true;
                        migrated = true;
                    }
                    Sanitize(s);
                    return s;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn("settings.json ilegível, usando padrões: " + ex.Message);
        }
        return new Settings();
    }

    private static bool IsHexColor(string? c) =>
        c is { Length: 7 } && c[0] == '#' && c.Skip(1).All(Uri.IsHexDigit);

    private static void Sanitize(Settings s)
    {
        s.Alerts ??= new AlertSettings();
        s.Overlay ??= new OverlaySettings();
        s.Overlay.Items ??= new List<string>();
        s.Overlay.Items = s.Overlay.Items.Where(i => OverlayItems.Contains(i)).Distinct().ToList();
        if (!Positions.Contains(s.Overlay.Position)) s.Overlay.Position = "top-left";
        if (!IsValidHotkey(s.Overlay.Hotkey)) s.Overlay.Hotkey = "Shift+F10";
        var st = s.Overlay.Style ??= new OverlayStyle();
        if (!IsHexColor(st.TextColor)) st.TextColor = "#F2F2F2";
        if (st.LabelColor != "auto" && !IsHexColor(st.LabelColor)) st.LabelColor = "auto";
        if (!IsHexColor(st.BgColor)) st.BgColor = "#0A0A10";
        st.BgOpacity = Math.Clamp(st.BgOpacity, 0, 100);
        st.Scale = Math.Clamp(st.Scale, 80, 160);
        if (!Themes.Contains(s.Theme)) s.Theme = "system";
        s.Alerts.CpuTempLimit = Math.Clamp(s.Alerts.CpuTempLimit, 40, 115);
        s.Alerts.GpuTempLimit = Math.Clamp(s.Alerts.GpuTempLimit, 40, 115);
    }

    /// <summary>Aplica um Partial&lt;Settings&gt; (+ aiKey opcional). Campos ausentes ficam como estão.</summary>
    public Settings Apply(JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object)
            throw new ServiceException("invalid_params", "Parâmetros de configurações inválidos.");

        Settings snapshot;
        lock (_lock)
        {
            var s = _current.Clone();

            if (patch.TryGetProperty("alerts", out var a) && a.ValueKind == JsonValueKind.Object)
            {
                if (TryBool(a, "enabled", out var en)) s.Alerts.Enabled = en;
                if (TryNum(a, "cpuTempLimit", out var c)) s.Alerts.CpuTempLimit = RequireRange(c, 40, 115, "Limite de temperatura da CPU");
                if (TryNum(a, "gpuTempLimit", out var g)) s.Alerts.GpuTempLimit = RequireRange(g, 40, 115, "Limite de temperatura da GPU");
            }
            if (TryBool(patch, "aiAutoSafeActionsRevokedNotice", out var notice) && !notice) s.AiAutoSafeActionsRevokedNotice = false;
            if (TryBool(patch, "historyEnabled", out var h)) s.HistoryEnabled = h;
            if (TryBool(patch, "autostart", out var au)) s.Autostart = au;
            if (TryBool(patch, "aiAutoSafeActions", out var aas))
            {
                s.AiAutoSafeActions = aas;
                s.AiAutoSafeActionsConsentRecorded = true;
                s.AiAutoSafeActionsRevokedNotice = false;
            }
            if (patch.TryGetProperty("theme", out var th))
            {
                var t = th.ValueKind == JsonValueKind.String ? th.GetString() : null;
                if (t == null || !Themes.Contains(t)) throw new ServiceException("invalid_params", "Tema inválido (use light, dark ou system).");
                s.Theme = t;
            }
            if (patch.TryGetProperty("overlay", out var o) && o.ValueKind == JsonValueKind.Object)
            {
                if (o.TryGetProperty("hotkey", out var hk))
                {
                    var v = hk.ValueKind == JsonValueKind.String ? hk.GetString() : null;
                    if (!IsValidHotkey(v))
                        throw new ServiceException("invalid_params", "Atalho do overlay inválido. Use uma tecla de função (F1–F24) ou uma combinação com Ctrl, Alt, Shift ou Super (ex.: Shift+F10).");
                    s.Overlay.Hotkey = v!.Trim();
                }
                if (o.TryGetProperty("position", out var pos))
                {
                    var v = pos.ValueKind == JsonValueKind.String ? pos.GetString() : null;
                    if (v == null || !Positions.Contains(v)) throw new ServiceException("invalid_params", "Posição do overlay inválida.");
                    s.Overlay.Position = v;
                }
                if (TryBool(o, "useRtss", out var ur)) s.Overlay.UseRtss = ur;
                if (o.TryGetProperty("items", out var items))
                {
                    if (items.ValueKind != JsonValueKind.Array) throw new ServiceException("invalid_params", "Itens do overlay inválidos.");
                    var list = new List<string>();
                    foreach (var it in items.EnumerateArray())
                    {
                        var v = it.ValueKind == JsonValueKind.String ? it.GetString() : null;
                        if (v == null || !OverlayItems.Contains(v)) throw new ServiceException("invalid_params", $"Item de overlay desconhecido: {it}.");
                        if (!list.Contains(v)) list.Add(v);
                    }
                    s.Overlay.Items = list;
                }
                if (o.TryGetProperty("style", out var sty) && sty.ValueKind == JsonValueKind.Object)
                {
                    var st = s.Overlay.Style;
                    string Color(string name, bool allowAuto)
                    {
                        var v = sty.GetProperty(name);
                        var c = v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : null;
                        if (c != null && ((allowAuto && c == "auto") || IsHexColor(c))) return c.ToUpperInvariant() == "AUTO" ? "auto" : c.ToUpperInvariant();
                        throw new ServiceException("invalid_params", "Cor do overlay inválida (use #RRGGBB).");
                    }
                    if (sty.TryGetProperty("textColor", out _)) st.TextColor = Color("textColor", false);
                    if (sty.TryGetProperty("labelColor", out _)) st.LabelColor = Color("labelColor", true);
                    if (sty.TryGetProperty("bgColor", out _)) st.BgColor = Color("bgColor", false);
                    if (TryNum(sty, "bgOpacity", out var bo)) st.BgOpacity = (int)RequireRange(bo, 0, 100, "Opacidade do fundo");
                    if (TryNum(sty, "scale", out var sc)) st.Scale = (int)RequireRange(sc, 80, 160, "Tamanho do texto");
                    if (TryBool(sty, "shadow", out var sh)) st.Shadow = sh;
                }
            }

            if (patch.TryGetProperty("aiKey", out var key))
            {
                // null ou "" removem a chave; qualquer outro tipo é erro (não apaga a chave salva por engano).
                if (key.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    throw new ServiceException("invalid_params", "Chave da API inválida.");
                var k = key.ValueKind == JsonValueKind.String ? key.GetString()?.Trim() : null;
                if (string.IsNullOrEmpty(k)) DeleteKey();
                else SaveKey(k);
            }

            Save(s);
            _current = s;
            snapshot = s.Clone();
            snapshot.AiKeySet = File.Exists(_keyPath);
        }
        Changed?.Invoke(snapshot);
        return snapshot;
    }

    private void Save(Settings s)
    {
        s.AiKeySet = false; // nunca persistido; calculado a partir do arquivo da chave
        var tmp = _settingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, new JsonSerializerOptions(Json.Options) { WriteIndented = true }));
        File.Move(tmp, _settingsPath, overwrite: true);
    }

    public string? GetAiKey()
    {
        lock (_lock)
        {
            if (!File.Exists(_keyPath)) return null;
            byte[]? plain = null;
            try
            {
                plain = ProtectedData.Unprotect(File.ReadAllBytes(_keyPath), Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plain);
            }
            catch (CryptographicException ex)
            {
                // Só o tipo do erro: a mensagem do DPAPI não contém a chave, mas nada do conteúdo vai para o log.
                Log.Warn("Não foi possível descriptografar a chave da API (outro usuário/máquina?): " + ex.GetType().Name);
                return null;
            }
            finally
            {
                if (plain != null) CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    /// <summary>Formato mínimo de uma chave da API: sem espaços/controles e tamanho razoável (não grava lixo colado por engano).</summary>
    internal static bool LooksLikeApiKey(string key) =>
        key.Length is >= 20 and <= 400 && key.All(c => c > ' ' && c < 127);

    private void SaveKey(string key)
    {
        if (!LooksLikeApiKey(key))
            throw new ServiceException("invalid_params", "A chave da API parece inválida (verifique se copiou a chave inteira, sem espaços).");
        var plain = Encoding.UTF8.GetBytes(key);
        try
        {
            // DPAPI no escopo do usuário + entropia própria: outro usuário do PC (ou o arquivo copiado para outra máquina) não abre.
            var enc = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            var tmp = _keyPath + ".tmp";
            File.WriteAllBytes(tmp, enc);
            File.Move(tmp, _keyPath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private void DeleteKey()
    {
        if (File.Exists(_keyPath)) File.Delete(_keyPath);
    }

    private static readonly string[] HotkeyModifiers =
        { "ctrl", "control", "alt", "shift", "super", "meta", "cmd", "command", "cmdorctrl", "commandorcontrol", "option", "altgr" };

    /// <summary>
    /// Atalho no formato do plugin global-shortcut do Tauri ("Ctrl+Shift+F10"): modificadores conhecidos, sem repetição,
    /// seguidos de uma única tecla (código alfanumérico, ex.: F10, O, 5, Numpad1). Sem modificador, só F1–F24.
    /// </summary>
    public static bool IsValidHotkey(string? hotkey)
    {
        if (string.IsNullOrWhiteSpace(hotkey) || hotkey.Length > 64) return false;
        var parts = hotkey.Trim().Split('+');
        if (parts.Any(p => p.Length == 0 || p.Trim().Length != p.Length)) return false;
        var key = parts[^1];
        var mods = parts[..^1].Select(p => p.ToLowerInvariant()).ToList();
        if (mods.Any(m => !HotkeyModifiers.Contains(m)) || mods.Distinct().Count() != mods.Count) return false;
        if (HotkeyModifiers.Contains(key.ToLowerInvariant())) return false;
        if (key.Length > 20 || !key.All(char.IsAsciiLetterOrDigit)) return false;
        bool fn = key.Length >= 2 && (key[0] is 'F' or 'f') && int.TryParse(key[1..], out var n) && n is >= 1 and <= 24 && key[1] != '0';
        if (!fn && !IsKnownKey(key)) return false;
        return mods.Count > 0 || fn;
    }

    private static readonly HashSet<string> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Space", "Tab", "Enter", "Escape", "Esc", "Backspace", "Delete", "Insert", "Home", "End", "PageUp", "PageDown",
        "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "Up", "Down", "Left", "Right",
        "PrintScreen", "ScrollLock", "Pause", "CapsLock", "NumLock",
        "NumpadAdd", "NumpadSubtract", "NumpadMultiply", "NumpadDivide", "NumpadDecimal", "NumpadEnter",
    };

    /// <summary>Teclas aceitas pelo parser do global-shortcut: letra/dígito único, KeyX, DigitN, NumpadN ou nomes conhecidos.</summary>
    private static bool IsKnownKey(string key)
    {
        if (key.Length == 1) return char.IsAsciiLetterOrDigit(key[0]);
        if (key.Length == 4 && key.StartsWith("Key", StringComparison.OrdinalIgnoreCase)) return char.IsAsciiLetter(key[3]);
        if (key.Length == 6 && key.StartsWith("Digit", StringComparison.OrdinalIgnoreCase)) return char.IsAsciiDigit(key[5]);
        if (key.Length == 7 && key.StartsWith("Numpad", StringComparison.OrdinalIgnoreCase)) return char.IsAsciiDigit(key[6]);
        return NamedKeys.Contains(key);
    }

    private static bool TryBool(JsonElement obj, string name, out bool value)
    {
        value = false;
        if (!obj.TryGetProperty(name, out var v)) return false;
        if (v.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (v.ValueKind == JsonValueKind.False) return true;
        throw new ServiceException("invalid_params", $"Campo \"{name}\" deve ser verdadeiro ou falso.");
    }

    private static bool TryNum(JsonElement obj, string name, out double value)
    {
        value = 0;
        if (!obj.TryGetProperty(name, out var v)) return false;
        if (v.ValueKind == JsonValueKind.Number) { value = v.GetDouble(); return true; }
        throw new ServiceException("invalid_params", $"Campo \"{name}\" deve ser numérico.");
    }

    private static double RequireRange(double v, double min, double max, string label)
    {
        if (v < min || v > max) throw new ServiceException("invalid_params", $"{label} deve estar entre {min} e {max} °C.");
        return v;
    }
}
