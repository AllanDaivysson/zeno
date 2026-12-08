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

    /// <summary>Tempo máximo do DDU antes do reinício forçado (o boot seguinte já é o Windows normal).</summary>
    public const int WatchdogSeconds = 3600;

    public static string Build(Options o)
    {
        foreach (var a in o.DduArgs)
            if (a.Length == 0 || !a.StartsWith('-') || a.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))
                throw new ArgumentException("Argumento do DDU inválido: " + a);
        var bcd = Quote(Path.Combine(o.SystemDir, "bcdedit.exe"));
        var shutdown = Quote(Path.Combine(o.SystemDir, "shutdown.exe"));
        var log = Quote(o.LogFile);
        var marker = Quote(o.RanMarker);
        var sb = new StringBuilder();
        void L(string line) => sb.Append(line).Append("\r\n");
        // Redirecionamento SEMPRE no começo da linha: em "echo rc=1> x" o cmd lê "1>" como o handle 1 ("=" separa palavras).
        L("@echo off");
        L("chcp 65001 >nul");
        L($">> {log} echo [%date% %time%] Zeno: inicio da limpeza");
        // 1) Sair do Modo Seguro no próximo boot ANTES de qualquer outra coisa.
        L($"{bcd} /deletevalue {{current}} safeboot >> {log} 2>&1");
        // Sem conseguir agendar a saída do Modo Seguro: não roda o DDU, não reinicia em ciclo e AVISA na tela.
        L("if errorlevel 1 (");
        L($"  >> {log} echo [%date% %time%] Zeno: falha ao remover safeboot; DDU nao executado");
        L($"  > {marker} echo safeboot_failed");
        L("  echo.");
        L("  echo Zeno: nao foi possivel tirar o Windows do Modo Seguro automaticamente. O driver NAO foi removido.");
        L("  echo " + AsciiHelp);
        L("  pause");
        L("  exit /b 20");
        L(")");
        // Marca início antes de abrir o DDU: se travar ou o PC desligar, o próximo boot reporta resultado incerto.
        L($"> {marker} echo started");
        // Redirecionamento que falha NÃO altera o %errorlevel% no cmd: confere o arquivo em vez do código.
        L($"if not exist {marker} (");
        L($"  >> {log} echo [%date% %time%] Zeno: falha ao gravar marcador; DDU nao executado");
        L($"  {shutdown} /r /t 5 /c \"Zeno: limpeza cancelada, voltando ao Windows normal\" >> {log} 2>&1");
        L("  exit /b 21");
        L(")");
        // Rede de segurança: se o DDU travar, o PC reinicia sozinho (e o boot seguinte é normal, passo 1).
        L($"{shutdown} /r /t {WatchdogSeconds} /c \"Zeno: reinicio de seguranca caso a limpeza trave\" >> {log} 2>&1");
        // 2) DDU (start /wait: espera o processo GUI terminar).
        L($"start \"\" /wait {Quote(o.DduExe)} {string.Join(' ', o.DduArgs)}");
        // Guarda o código já na linha seguinte (qualquer outro comando poderia alterar o %errorlevel%).
        L("set ZENO_RC=%errorlevel%");
        L($">> {log} echo [%date% %time%] Zeno: DDU terminou com codigo %ZENO_RC%");
        // 3) Marcador com o código: o serviço sabe que o DDU rodou e se terminou bem.
        L($"> {marker} echo rc=%ZENO_RC%");
        // 4) Troca o reinício de segurança pelo reinício imediato para o Windows normal.
        L($"{shutdown} /a >> {log} 2>&1");
        L($"{shutdown} /r /t 5 /c \"Zeno: limpeza do driver concluida, reiniciando\" >> {log} 2>&1");
        return sb.ToString();
    }

    /// <summary>Ajuda de saída manual sem acentos/aspas (vai para o console do cmd no Modo Seguro).</summary>
    internal const string AsciiHelp = "Para sair: Win+R, digite msconfig, aba Inicializacao do Sistema, desmarque Inicializacao segura e reinicie.";

    /// <summary>Marcador gravado quando o script não conseguiu tirar o safeboot (o DDU não rodou).</summary>
    public static bool IsSafeBootFailedMarker(string content) => string.Equals(content.Trim(), "safeboot_failed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Lê o marcador gravado pelo script: "rc=N" → N. Marcador antigo ("ok") ou ilegível → null (rodou, código desconhecido).
    /// </summary>
    public static int? ParseRanMarker(string content)
    {
        var t = content.Trim();
        return t.StartsWith("rc=", StringComparison.Ordinal)
               && int.TryParse(t[3..], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var rc) ? rc : null;
    }

    public static bool IsStartedMarker(string content) => string.Equals(content.Trim(), "started", StringComparison.OrdinalIgnoreCase);

    /// <summary>Como sair do Modo Seguro à mão, caso o script não rode (mostrado antes do reinício).</summary>
    public const string ManualExitHelp =
        "Se o PC ficar preso no Modo Seguro: pressione Win+R, digite msconfig, vá em \"Inicialização do Sistema\", desmarque \"Inicialização segura\" e reinicie.";

    /// <summary>Valor da chave RunOnce: o "*" no nome faz rodar também no Modo Seguro.</summary>
    public const string RunOnceName = "*ZenoDDU";

    public static string RunOnceCommand(string systemDir, string scriptPath) =>
        $"{Quote(Path.Combine(systemDir, "cmd.exe"))} /c \"{Quote(scriptPath)}\"";
}
