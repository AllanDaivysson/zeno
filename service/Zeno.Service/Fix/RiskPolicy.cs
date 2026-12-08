namespace Zeno.Service.Fix;

/// <summary>
/// Nível de risco de uma ferramenta. Definido SÓ pelo catálogo do serviço (<see cref="FixTools.All"/>):
/// nada que a IA envie (texto, campos extras, "explanation") altera o nível.
/// </summary>
public enum RiskLevel
{
    /// <summary>Só lê informações. Nunca altera o PC.</summary>
    Info,

    /// <summary>Altera pouco e tem desfazer registrado (ou só verifica). Pode rodar sozinha se o usuário permitir.</summary>
    Safe,

    /// <summary>Altera o sistema, apaga dados ou não tem desfazer simples. Sempre pede aprovação.</summary>
    Moderate,

    /// <summary>Pode deixar o PC sem vídeo/rede, reiniciar ou trocar drivers. Aprovação + recuperação (ponto de restauração).</summary>
    Critical,
}

/// <summary>Efeitos que obrigam aprovação explícita (e, para os graves, nível crítico).</summary>
[Flags]
public enum ToolEffects
{
    None = 0,
    /// <summary>Apaga arquivos ou dados.</summary>
    DataLoss = 1,
    /// <summary>Pode deixar o PC sem rede.</summary>
    NetworkOutage = 2,
    /// <summary>Instala, troca ou remove drivers.</summary>
    DriverChange = 4,
    /// <summary>Reinicia o PC (agora ou no próximo boot com ação agendada).</summary>
    Reboot = 8,
    /// <summary>Altera arquivos/configurações do Windows sem desfazer automático.</summary>
    SystemChange = 16,
}

/// <summary>Estado do ponto de restauração de uma execução.</summary>
public enum RecoveryStatus
{
    /// <summary>Ainda não tentado.</summary>
    None,
    /// <summary>Ponto novo criado e confirmado.</summary>
    Created,
    /// <summary>O Windows não criou um novo porque já existe um com menos de 24 h; esse ponto serve para voltar.</summary>
    RecentExists,
    /// <summary>A criação falhou: não há recuperação garantida.</summary>
    Failed,
}

public enum RecoveryGate
{
    /// <summary>Pode executar.</summary>
    Proceed,
    /// <summary>Precisa tentar criar o ponto de restauração antes.</summary>
    CreateRestorePoint,
    /// <summary>Bloqueada: ação crítica sem recuperação e sem consentimento explícito.</summary>
    NeedsConsent,
}

public static class RiskPolicy
{
    public static string Wire(RiskLevel r) => r switch
    {
        RiskLevel.Info => "info",
        RiskLevel.Safe => "safe",
        RiskLevel.Moderate => "moderate",
        _ => "critical",
    };

    /// <summary>Nível mínimo exigido pelos efeitos declarados.</summary>
    public static RiskLevel MinimumFor(ToolEffects e)
    {
        if ((e & (ToolEffects.NetworkOutage | ToolEffects.DriverChange | ToolEffects.Reboot)) != 0) return RiskLevel.Critical;
        if ((e & (ToolEffects.DataLoss | ToolEffects.SystemChange)) != 0) return RiskLevel.Moderate;
        return RiskLevel.Info;
    }

    /// <summary>
    /// Precisa de aprovação do usuário? Info: nunca. Safe: só se o usuário não permitiu execução automática.
    /// Moderate e Critical: sempre, independentemente da configuração.
    /// </summary>
    public static bool RequiresApproval(RiskLevel risk, bool autoSafeAllowed) => risk switch
    {
        RiskLevel.Info => false,
        RiskLevel.Safe => !autoSafeAllowed,
        _ => true,
    };

    public static bool IsRecoverable(RecoveryStatus s) => s is RecoveryStatus.Created or RecoveryStatus.RecentExists;

    /// <summary>
    /// Decide o que fazer quanto à recuperação antes de executar uma ação que altera o sistema.
    /// - Sem ponto ainda: tentar criar.
    /// - Ponto ok: executar.
    /// - Falhou: ações críticas param e pedem consentimento explícito (tentando criar de novo uma vez);
    ///   as demais seguem, com o aviso no resultado.
    /// </summary>
    public static RecoveryGate Gate(RiskLevel risk, bool changesSystem, RecoveryStatus status, bool retriedForThisAction, bool consentWithoutRecovery)
    {
        if (!changesSystem || risk == RiskLevel.Info) return RecoveryGate.Proceed;
        if (IsRecoverable(status)) return RecoveryGate.Proceed;
        if (status == RecoveryStatus.None) return RecoveryGate.CreateRestorePoint;
        // Falhou antes.
        if (risk != RiskLevel.Critical) return RecoveryGate.Proceed;
        if (consentWithoutRecovery) return RecoveryGate.Proceed;
        return retriedForThisAction ? RecoveryGate.NeedsConsent : RecoveryGate.CreateRestorePoint;
    }
}
