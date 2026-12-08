using System.Text;

namespace Zeno.Service.Gpu;

/// <summary>
/// Gera o script que roda no Modo Seguro (via RunOnce com prefixo "*").
/// Ordem obrigatória: 1) tirar o "safeboot" do BCD (nunca ficar preso em Modo Seguro, mesmo se o DDU falhar);
/// 2) DDU; 3) marcador com o código de saída do DDU; 4) reiniciar para o Windows normal.
/// Se o DDU travar, o passo 1 já garantiu que o próximo boot é normal.
/// </summary>
public static class DduScript
{
    public sealed record Options(string DduExe, IReadOnlyList<string> DduArgs, string RanMarker, string LogFile, string SystemDir);

    /// <summary>Aspas para cmd.exe: caminhos não podem conter aspas nem caracteres especiais do cmd.</summary>
    public static string Quote(string path)
    {
        if (path.IndexOfAny(new[] { '"', '%', '^', '&', '|', '<', '>', '\r', '\n' }) >= 0)
            throw new ArgumentException("Caminho com caractere não suportado no script: " + path);
        return "\"" + path + "\"";
    }

    public static string Build(Options o)
    {
        foreach (var a in o.DduArgs)
            if (a.Length == 0 || !a.StartsWith('-') || a.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))
                throw new ArgumentException("Argumento do DDU inválido: " + a);
        var bcd = Quote(Path.Combine(o.SystemDir, "bcdedit.exe"));
        var shutdown = Quote(Path.Combine(o.SystemDir, "shutdown.exe"));
        var log = Quote(o.LogFile);
        var sb = new StringBuilder();
        sb.Append("@echo off\r\n");
        sb.Append("chcp 65001 >nul\r\n");
        sb.Append($"echo [%date% %time%] Zeno: inicio da limpeza >> {log}\r\n");
        // 1) Sair do Modo Seguro no próximo boot ANTES de qualquer outra coisa.
        sb.Append($"{bcd} /deletevalue {{current}} safeboot >> {log} 2>&1\r\n");
        // 2) DDU (start /wait: espera o processo GUI terminar).
        sb.Append($"start \"\" /wait {Quote(o.DduExe)} {string.Join(' ', o.DduArgs)}\r\n");
        // Guarda o código já na linha seguinte (qualquer outro comando poderia alterar o %errorlevel%).
        sb.Append("set ZENO_RC=%errorlevel%\r\n");
        sb.Append($"echo [%date% %time%] Zeno: DDU terminou com codigo %ZENO_RC% >> {log}\r\n");
        // 3) Marcador com o código: o serviço sabe que o DDU rodou e se terminou bem.
        sb.Append($"echo rc=%ZENO_RC%> {Quote(o.RanMarker)}\r\n");
        // 4) Voltar ao Windows normal.
        sb.Append($"{shutdown} /r /t 5 /c \"Zeno: limpeza do driver concluida, reiniciando\" >> {log} 2>&1\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Lê o marcador gravado pelo script: "rc=N" → N. Marcador antigo ("ok") ou ilegível → null (rodou, código desconhecido).
    /// </summary>
    public static int? ParseRanMarker(string content)
    {
        var t = content.Trim();
        return t.StartsWith("rc=", StringComparison.Ordinal)
               && int.TryParse(t[3..], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var rc) ? rc : null;
    }

    /// <summary>Como sair do Modo Seguro à mão, caso o script não rode (mostrado antes do reinício).</summary>
    public const string ManualExitHelp =
        "Se o PC ficar preso no Modo Seguro: pressione Win+R, digite msconfig, vá em \"Inicialização do Sistema\", desmarque \"Inicialização segura\" e reinicie.";

    /// <summary>Valor da chave RunOnce: o "*" no nome faz rodar também no Modo Seguro.</summary>
    public const string RunOnceName = "*ZenoDDU";

    public static string RunOnceCommand(string systemDir, string scriptPath) =>
        $"{Quote(Path.Combine(systemDir, "cmd.exe"))} /c \"{Quote(scriptPath)}\"";
}
