using System.Text.Json;

namespace Zeno.Service.Protocol;

/// <summary>
/// Contrato de consentimento do protocolo. Operações que mexem em drivers, rede, dados ou reiniciam o PC só rodam
/// com <c>"confirmed": true</c>, enviado pela interface depois que a pessoa viu o impacto e confirmou. Desligar o
/// ponto de restauração exige, além disso, <c>"withoutRestorePoint": true</c>.
/// Isto impede execução por engano, por chamada antiga ou por outro componente que não passou pela confirmação.
/// Não substitui o isolamento de processos: código rodando na própria interface consegue mandar os campos.
/// </summary>
public static class Consent
{
    /// <summary>Método → impacto mostrado/registrado ao exigir o consentimento.</summary>
    public static readonly IReadOnlyDictionary<string, string> Methods = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["drivers.install"] = "Instala drivers e atualizações do Windows Update; pode exigir reinício.",
        ["gpu.installVersion"] = "Troca o driver de vídeo; a tela pode piscar e pode ser preciso reiniciar.",
        ["gpu.ddu.run"] = "Agenda a remoção completa do driver de vídeo no Modo Seguro e reinicia o PC.",
        ["system.restart"] = "Reinicia o computador; trabalhos não salvos são perdidos.",
        ["health.memtest.schedule"] = "Agenda o diagnóstico de memória do Windows no próximo boot.",
        ["gamemode.apply"] = "Altera configurações do Windows e pode fechar programas abertos (trabalho não salvo é perdido).",
        ["net.dns.set"] = "Troca o DNS dos adaptadores de rede; a conexão pode cair por alguns segundos.",
        ["actions.undo"] = "Desfaz uma alteração anterior do Zeno, restaurando o estado gravado antes dela.",
        ["app.installMonitor"] = "Cria a tarefa do Windows que inicia o monitor do Zeno (só leitura) ao entrar no Windows.",
    };

    /// <summary>Métodos com parâmetro createRestorePoint (padrão true).</summary>
    public static readonly IReadOnlySet<string> RecoveryMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "drivers.install", "gpu.installVersion", "gpu.ddu.run",
    };

    public static Handler Guard(string method, Handler handler) =>
        Methods.ContainsKey(method) ? ctx => { Check(method, ctx); return handler(ctx); } : handler;

    /// <summary>Regras (testáveis): confirmed=true literal; sem ponto de restauração só com withoutRestorePoint=true.</summary>
    public static void Check(string method, RequestContext ctx)
    {
        if (!Methods.TryGetValue(method, out var impact)) return;
        if (ctx.GetBool("confirmed") != true)
            throw new ServiceException("consent_required", $"{impact} Esta operação precisa de confirmação explícita (confirmed: true).");
        if (RecoveryMethods.Contains(method) && ctx.GetBool("createRestorePoint") == false && ctx.GetBool("withoutRestorePoint") != true)
            throw new ServiceException("consent_required",
                "Continuar sem ponto de restauração exige confirmação explícita (withoutRestorePoint: true): se algo der errado, pode não haver como voltar atrás automaticamente.");
        if (ctx.Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("createRestorePoint", out var crp)
            && crp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ServiceException("invalid_params", "createRestorePoint precisa ser true ou false.");
        Log.Info($"Consentimento recebido para {method}.");
    }
}
