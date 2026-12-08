using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Zeno.Service.Protocol;

/// <summary>
/// Confirmação nativa do auxiliar elevado. É a barreira que um programa malicioso da conta não consegue clicar:
/// a janela pertence a um processo elevado (UIPI bloqueia entrada sintética de processos comuns) e descreve a
/// operação a partir dos parâmetros que o auxiliar vai de fato executar.
/// </summary>
public static partial class OperationPrompt
{
    private static readonly Dictionary<string, string> Extra = new(StringComparer.Ordinal)
    {
        ["gpu.ddu.prepare"] = "Baixa o Display Driver Uninstaller (DDU) do site oficial e o guarda numa pasta protegida.",
        ["gamemode.revert"] = "Desfaz o Modo Jogo, restaurando as configurações gravadas antes dele.",
        ["startup.setEnabled"] = "Liga ou desliga um programa na inicialização do Windows.",
        ["fix.approve"] = "Executa uma ação pedida pela correção com IA.",
        ["app.installMonitor"] = "Cria a tarefa do Windows que inicia o monitor do Zeno (só leitura) ao entrar no Windows, sem pedir UAC a cada vez.",
    };

    public static string Impact(string method) =>
        Consent.Methods.TryGetValue(method, out var i) ? i : Extra.TryGetValue(method, out var e) ? e : "Operação de administrador.";

    /// <summary>Texto da confirmação (testável). Os delegados buscam títulos no banco local.</summary>
    public static string Build(string method, JsonElement? p, Func<string, string, (string Title, string? Detail, string? Risk)?> fixAction, Func<string, string?> actionTitle)
    {
        string? S(string n) => p is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? Clean(v.GetString()!) : null;
        bool? B(string n) => p is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(n, out var v) ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
        int Count(string n) => p is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : 0;

        var sb = new StringBuilder();
        sb.AppendLine("O Zeno pediu permissão de administrador para:").AppendLine();
        sb.AppendLine(Impact(method)).AppendLine();
        switch (method)
        {
            case "fix.approve":
            {
                var a = S("runId") is { } run && S("actionId") is { } act ? fixAction(run, act) : null;
                sb.AppendLine(a is { } x ? $"Ação: {Clean(x.Title)}" + (x.Risk != null ? $" (risco: {x.Risk})" : "") : "Ação: não encontrada, alterada fora do Zeno ou sem proteção. Se você continuar, o Zeno vai recusar.");
                if (a?.Detail is { Length: > 0 } d) sb.AppendLine($"Motivo dado pela IA: {Trim(Clean(d), 300)}");
                if (B("withoutRestorePoint") == true) sb.AppendLine("ATENÇÃO: SEM ponto de restauração.");
                if (B("acceptRecentRestorePoint") == true) sb.AppendLine("Usa um ponto de restauração anterior (restaurar desfaz também o que mudou depois dele).");
                break;
            }
            case "gpu.installVersion": sb.AppendLine($"Versão: {S("id")}"); break;
            case "gpu.ddu.run":
                sb.AppendLine($"Fabricante: {S("vendor")?.ToUpperInvariant()}; depois: {S("afterwards") ?? "none"}");
                sb.AppendLine(B("restartNow") == true ? "O PC reinicia em seguida, no Modo Seguro." : "A limpeza acontece no próximo reinício.");
                break;
            case "drivers.install": sb.AppendLine($"Atualizações selecionadas: {Count("updateIds")}"); break;
            case "net.dns.set": sb.AppendLine($"DNS: {S("provider")}"); break;
            case "actions.undo":
                sb.AppendLine(S("id") is { } id && actionTitle(id) is { } t
                    ? $"Desfazer: {Clean(t)}"
                    : "Desfazer: registro alterado fora do Zeno ou sem proteção. Se você continuar, o Zeno vai recusar.");
                break;
            case "gamemode.apply":
                sb.AppendLine($"Ajustes: {Count("items")}" + (Count("closeApps") > 0 ? $"; programas que serão FECHADOS: {Count("closeApps")}" : ""));
                break;
            case "startup.setEnabled": sb.AppendLine($"{(B("enabled") == true ? "Ligar" : "Desligar")}: {S("id")}"); break;
            case "health.memtest.schedule": sb.AppendLine(B("restartNow") == true ? "O PC reinicia agora." : "O teste roda no próximo reinício."); break;
            case "system.restart": sb.AppendLine("O PC vai reiniciar."); break;
        }
        if (B("createRestorePoint") == false) sb.AppendLine("ATENÇÃO: SEM ponto de restauração.");
        sb.AppendLine().Append("Se você não pediu isso agora no Zeno, clique em Não.");
        return sb.ToString();
    }

    private static string Clean(string s) => new(s.Where(c => !char.IsControl(c) || c == '\n').ToArray());

    private static string Trim(string s, int max) => s.Length > max ? s[..max] + "…" : s;

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(IntPtr hWnd, string text, string caption, uint type);

    /// <summary>Mostra a confirmação; "Não" é o botão padrão. true = a pessoa clicou Sim.</summary>
    public static bool Confirm(string text)
    {
        const uint MB_YESNO = 0x4, MB_ICONWARNING = 0x30, MB_DEFBUTTON2 = 0x100, MB_SETFOREGROUND = 0x10000, MB_TOPMOST = 0x40000;
        return MessageBox(IntPtr.Zero, text, "Zeno: confirmar operação de administrador", MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 | MB_SETFOREGROUND | MB_TOPMOST) == 6;
    }
}
