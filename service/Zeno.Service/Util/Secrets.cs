using System.Text.RegularExpressions;

namespace Zeno.Service.Util;

/// <summary>
/// Remove segredos e dados pessoais desnecessários de textos que vão para log, banco ou para a tela:
/// chaves da API Anthropic, cabeçalhos/campos de autenticação e o caminho do perfil do usuário.
/// </summary>
public static partial class Secrets
{
    public const string Mask = "***";

    /// <summary>Chaves Anthropic (sk-ant-api03-..., sk-ant-admin01-...).</summary>
    [GeneratedRegex(@"sk-ant-[A-Za-z0-9_\-]{6,}")]
    private static partial Regex AnthropicKey();

    /// <summary>"Bearer xxx" em cabeçalhos.</summary>
    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9._~+/\-]{8,}=*")]
    private static partial Regex BearerToken();

    /// <summary>Campos nomeados: x-api-key: ..., "aiKey":"...", api_key=..., authorization: ..., token=..., password=...</summary>
    [GeneratedRegex(@"(?i)(x-api-key|api[_-]?key|aikey|authorization|access[_-]?token|refresh[_-]?token|client[_-]?secret|password|senha)(\""?\s*[:=]\s*\""?)([^\s\"",;}&]{4,})")]
    private static partial Regex NamedSecret();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var r = AnthropicKey().Replace(text, "sk-ant-" + Mask);
        r = BearerToken().Replace(r, "Bearer " + Mask);
        r = NamedSecret().Replace(r, m => m.Groups[1].Value + m.Groups[2].Value + Mask);
        return RedactProfile(r, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    /// <summary>Troca o caminho do perfil (que contém o nome do usuário) por %USERPROFILE%.</summary>
    internal static string RedactProfile(string text, string? profileDir)
    {
        if (string.IsNullOrEmpty(profileDir) || profileDir.Length < 4) return text;
        return text.Replace(profileDir, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
    }
}
