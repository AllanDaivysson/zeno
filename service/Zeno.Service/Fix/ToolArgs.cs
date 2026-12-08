using System.Text.Json;
using System.Text.RegularExpressions;

namespace Zeno.Service.Fix;

/// <summary>
/// Especificação de um parâmetro de ferramenta. Gera o JSON Schema enviado à API e valida, no serviço,
/// o que a IA mandou (o schema da API é só uma dica: a validação que vale é esta).
/// </summary>
public sealed record ToolProp(string Type, string Description)
{
    public string[]? Enum { get; init; }
    public int Min { get; init; } = int.MinValue;
    public int Max { get; init; } = int.MaxValue;
    public int MaxLength { get; init; } = 500;
    public int MaxItems { get; init; } = 20;
    public Regex? Pattern { get; init; }
    /// <summary>Para arrays: spec de cada item.</summary>
    public ToolProp? Items { get; init; }

    public static ToolProp Str(string desc, int maxLength = 500, Regex? pattern = null) => new("string", desc) { MaxLength = maxLength, Pattern = pattern };
    public static ToolProp Int(string desc, int min, int max) => new("integer", desc) { Min = min, Max = max };
    public static ToolProp Bool(string desc) => new("boolean", desc);
    public static ToolProp OneOf(string desc, params string[] values) => new("string", desc) { Enum = values };
    public static ToolProp StrArray(string desc, int maxItems, int itemMaxLength) => new("array", desc) { MaxItems = maxItems, Items = Str("", itemMaxLength) };
    public static ToolProp IntArray(string desc, int maxItems, int min, int max) => new("array", desc) { MaxItems = maxItems, Items = Int("", min, max) };

    /// <summary>JSON Schema (para a API).</summary>
    public object ToSchema()
    {
        var d = new Dictionary<string, object> { ["type"] = Type };
        if (Description.Length > 0) d["description"] = Description;
        if (Enum != null) d["enum"] = Enum;
        if (Type == "integer")
        {
            if (Min != int.MinValue) d["minimum"] = Min;
            if (Max != int.MaxValue) d["maximum"] = Max;
        }
        if (Type == "string" && Enum == null) d["maxLength"] = MaxLength;
        if (Type == "array")
        {
            d["maxItems"] = MaxItems;
            if (Items != null) d["items"] = Items.ToSchema();
        }
        return d;
    }
}

public static partial class ToolArgs
{
    /// <summary>Ids gerados pelo próprio Zeno (crash, ação, item de inicialização em base64url, versão de driver).</summary>
    [GeneratedRegex(@"^[A-Za-z0-9._:\-]{1,120}$")]
    public static partial Regex SafeId();

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,400}$")]
    public static partial Regex Base64UrlId();

    [GeneratedRegex(@"^[0-9a-f]{12}$")]
    public static partial Regex ActionId();

    [GeneratedRegex(@"^(local:[A-Za-z0-9_.\-]{1,100}\.inf|nvidia:[0-9]{2,4}\.[0-9]{1,3}|amd:[0-9.]{1,20}|amd:site|intel:site)$", RegexOptions.IgnoreCase)]
    public static partial Regex DriverVersionId();

    /// <summary>
    /// Valida a entrada contra a spec: objeto, todas as propriedades presentes, nenhuma extra, tipos e faixas corretos.
    /// Não corrige valores: qualquer desvio é rejeitado e volta para a IA como erro.
    /// </summary>
    public static void Validate(ToolDef def, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new ToolInputException("Os parâmetros devem ser um objeto JSON.");
        foreach (var p in input.EnumerateObject())
            if (!def.Properties.ContainsKey(p.Name)) throw new ToolInputException($"Parâmetro desconhecido: \"{Trim(p.Name)}\". Use só os parâmetros da ferramenta.");
        foreach (var (name, spec) in def.Properties)
        {
            if (!input.TryGetProperty(name, out var v)) throw new ToolInputException($"Parâmetro \"{name}\" ausente.");
            Check(name, spec, v);
        }
        if (def.Name == "request_manual_action") CheckManual(input);
    }

    private static void Check(string name, ToolProp spec, JsonElement v)
    {
        switch (spec.Type)
        {
            case "string":
            {
                if (v.ValueKind != JsonValueKind.String) throw new ToolInputException($"\"{name}\" deve ser texto.");
                var s = v.GetString()!;
                if (spec.Enum != null)
                {
                    if (!spec.Enum.Contains(s, StringComparer.Ordinal)) throw new ToolInputException($"\"{name}\" inválido. Use um de: {string.Join(", ", spec.Enum)}.");
                    return;
                }
                if (s.Length > spec.MaxLength) throw new ToolInputException($"\"{name}\" passa de {spec.MaxLength} caracteres.");
                if (s.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) throw new ToolInputException($"\"{name}\" contém caracteres de controle.");
                if (spec.Pattern != null && !spec.Pattern.IsMatch(s)) throw new ToolInputException($"\"{name}\" tem formato inválido.");
                return;
            }
            case "integer":
            {
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var i)) throw new ToolInputException($"\"{name}\" deve ser um número inteiro.");
                if (i < spec.Min || i > spec.Max) throw new ToolInputException($"\"{name}\" deve estar entre {spec.Min} e {spec.Max}.");
                return;
            }
            case "boolean":
                if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ToolInputException($"\"{name}\" deve ser true ou false.");
                return;
            case "array":
            {
                if (v.ValueKind != JsonValueKind.Array) throw new ToolInputException($"\"{name}\" deve ser uma lista.");
                if (v.GetArrayLength() > spec.MaxItems) throw new ToolInputException($"\"{name}\" aceita no máximo {spec.MaxItems} itens.");
                foreach (var item in v.EnumerateArray()) Check(name + "[]", spec.Items!, item);
                return;
            }
            default:
                throw new InvalidOperationException("Tipo de parâmetro sem validação: " + spec.Type);
        }
    }

    private static string Trim(string s) => s.Length > 40 ? s[..40] + "…" : s;

    // ------------------------------------------------------------------ ações manuais

    /// <summary>
    /// Comandos de terminal/registro/boot que a IA NÃO pode pedir para a pessoa digitar: seria um terminal por procuração.
    /// Passos manuais são físicos ou de interface (abrir Configurações, reencaixar a placa, limpar poeira...).
    /// </summary>
    [GeneratedRegex(@"(?ix)
        \b(powershell|pwsh|cmd(\.exe)?\s*/[ck]|wscript|cscript|mshta|rundll32|regsvr32|certutil|bitsadmin)\b
      | \breg(\.exe)?\s+(add|delete|import|load)\b
      | \b(bcdedit|diskpart|bootrec|takeown|icacls|cacls|vssadmin|wmic|schtasks|sc(\.exe)?\s+(delete|config|create|stop))\b
      | \bformat(\.com)?\s+[a-z]:
      | \b(del|erase)\s+(/[a-z]\s+)*[a-z]:\\
      | \b(rd|rmdir)\s+/s\b
      | \bnet\s+(user|localgroup)\b
      | \b(Set-ExecutionPolicy|Invoke-WebRequest|Invoke-Expression|iex|iwr|Start-Process|Remove-Item)\b
      | \b(curl|wget)\s+(-|https?://)
      | \bhttps?://(?!([a-z0-9-]+\.)*(microsoft|windows|nvidia|amd|intel)\.com\b)
    ")]
    private static partial Regex CommandLike();

    public static bool LooksLikeCommand(string text) => CommandLike().IsMatch(text);

    private static void CheckManual(JsonElement input)
    {
        var texts = new List<string>();
        foreach (var n in new[] { "title", "reason", "safety" })
            if (input.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String) texts.Add(v.GetString()!);
        if (input.TryGetProperty("steps", out var st) && st.ValueKind == JsonValueKind.Array)
            texts.AddRange(st.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
        if (input.TryGetProperty("steps", out var st2) && st2.ValueKind == JsonValueKind.Array && st2.GetArrayLength() == 0)
            throw new ToolInputException("A ação manual precisa de pelo menos um passo.");
        if (texts.Any(LooksLikeCommand))
            throw new ToolInputException("Ações manuais não podem pedir para o usuário executar comandos (terminal, PowerShell, registro, bcdedit, diskpart etc.) nem abrir links fora dos sites oficiais. Use as ferramentas do Zeno ou descreva passos físicos/de interface gráfica.");
    }
}
