using Zeno.Service.Fix;

namespace Zeno.Service.Tests;

public class RiskPolicyTests
{
    [Theory]
    [InlineData("get_system_info", RiskLevel.Info)]
    [InlineData("read_event_log", RiskLevel.Info)]
    [InlineData("run_chkdsk_scan", RiskLevel.Safe)]
    [InlineData("set_power_plan", RiskLevel.Safe)]
    [InlineData("run_sfc", RiskLevel.Moderate)]
    [InlineData("run_dism_restorehealth", RiskLevel.Moderate)]
    [InlineData("clear_temp_files", RiskLevel.Moderate)]
    [InlineData("disable_startup_item", RiskLevel.Moderate)]
    [InlineData("undo_action", RiskLevel.Moderate)]
    [InlineData("rollback_gpu_driver", RiskLevel.Critical)]
    [InlineData("install_gpu_driver_version", RiskLevel.Critical)]
    [InlineData("remove_gpu_driver_ddu", RiskLevel.Critical)]
    [InlineData("schedule_memory_test", RiskLevel.Critical)]
    [InlineData("schedule_chkdsk_repair", RiskLevel.Critical)]
    [InlineData("reset_network_stack", RiskLevel.Critical)]
    [InlineData("restart_computer", RiskLevel.Critical)]
    public void Classificacao_do_catalogo(string tool, RiskLevel expected)
    {
        Assert.Equal(expected, FixTools.Find(tool)!.Risk);
    }

    [Fact]
    public void Todo_efeito_perigoso_tem_nivel_compativel()
    {
        foreach (var t in FixTools.All)
            Assert.True(t.Risk >= RiskPolicy.MinimumFor(t.Effects), $"{t.Name}: risco {t.Risk} abaixo do exigido por {t.Effects}");
    }

    [Fact]
    public void Perda_de_dados_rede_driver_e_reinicio_sempre_pedem_aprovacao()
    {
        var graves = ToolEffects.DataLoss | ToolEffects.NetworkOutage | ToolEffects.DriverChange | ToolEffects.Reboot;
        foreach (var t in FixTools.All.Where(t => (t.Effects & graves) != 0))
        {
            Assert.True(RiskPolicy.RequiresApproval(t.Risk, autoSafeAllowed: true), t.Name + " rodaria sem aprovação");
        }
    }

    [Fact]
    public void Reinicio_e_tudo_que_agenda_boot_e_critico()
    {
        foreach (var t in FixTools.All.Where(t => t.RequiresReboot)) Assert.Equal(RiskLevel.Critical, t.Risk);
    }

    [Fact]
    public void Ferramentas_que_alteram_o_sistema_nao_sao_informativas()
    {
        foreach (var t in FixTools.All.Where(t => t.ChangesSystem)) Assert.NotEqual(RiskLevel.Info, t.Risk);
        // Reversível = tem desfazer: só esses podem ser "seguros" entre as que alteram o sistema.
        foreach (var t in FixTools.All.Where(t => t.ChangesSystem && t.Risk == RiskLevel.Safe)) Assert.True(t.Reversible, t.Name);
    }

    [Theory]
    [InlineData(RiskLevel.Info, false, false)]
    [InlineData(RiskLevel.Info, true, false)]
    [InlineData(RiskLevel.Safe, false, true)]
    [InlineData(RiskLevel.Safe, true, false)]
    [InlineData(RiskLevel.Moderate, false, true)]
    [InlineData(RiskLevel.Moderate, true, true)]
    [InlineData(RiskLevel.Critical, false, true)]
    [InlineData(RiskLevel.Critical, true, true)]
    public void Matriz_de_aprovacao(RiskLevel risk, bool autoSafe, bool expected)
    {
        Assert.Equal(expected, RiskPolicy.RequiresApproval(risk, autoSafe));
    }

    [Fact]
    public void Ferramentas_desconhecidas_nao_existem_no_catalogo()
    {
        Assert.Null(FixTools.Find("run_shell"));
        Assert.Null(FixTools.Find("powershell"));
        Assert.Null(FixTools.Find("execute_command"));
        // Nenhuma ferramenta recebe comando, caminho ou URL livre.
        foreach (var t in FixTools.All)
            foreach (var name in t.Properties.Keys)
                Assert.DoesNotMatch("(?i)command|cmd|path|url|script|args", name);
    }

    [Theory]
    [InlineData("gpu.installVersion", true)]
    [InlineData("net.dns.set", true)]
    [InlineData("startup.setEnabled", false)]
    [InlineData("fix.set_power_plan", false)]
    public void Desfazer_driver_ou_rede_e_critico(string action, bool critical)
    {
        Assert.Equal(critical, FixTools.IsCriticalUndoTarget(action));
    }

    // ------------------------------------------------------------------ recuperação

    [Fact]
    public void Sem_ponto_ainda_tenta_criar_antes_de_alterar()
    {
        Assert.Equal(RecoveryGate.CreateRestorePoint, RiskPolicy.Gate(RiskLevel.Moderate, true, RecoveryStatus.None, false, false));
        Assert.Equal(RecoveryGate.CreateRestorePoint, RiskPolicy.Gate(RiskLevel.Critical, true, RecoveryStatus.None, false, false));
    }

    [Fact]
    public void Leitura_e_acoes_que_nao_alteram_nao_precisam_de_ponto()
    {
        Assert.Equal(RecoveryGate.Proceed, RiskPolicy.Gate(RiskLevel.Info, false, RecoveryStatus.None, false, false));
        Assert.Equal(RecoveryGate.Proceed, RiskPolicy.Gate(RiskLevel.Critical, false, RecoveryStatus.Failed, true, false));
    }

    [Theory]
    [InlineData(RecoveryStatus.Created)]
    [InlineData(RecoveryStatus.RecentExists)]
    public void Ponto_valido_libera(RecoveryStatus status)
    {
        Assert.Equal(RecoveryGate.Proceed, RiskPolicy.Gate(RiskLevel.Critical, true, status, false, false));
    }

    [Fact]
    public void Critica_sem_ponto_tenta_de_novo_e_depois_exige_consentimento()
    {
        Assert.Equal(RecoveryGate.CreateRestorePoint, RiskPolicy.Gate(RiskLevel.Critical, true, RecoveryStatus.Failed, retriedForThisAction: false, consentWithoutRecovery: false));
        Assert.Equal(RecoveryGate.NeedsConsent, RiskPolicy.Gate(RiskLevel.Critical, true, RecoveryStatus.Failed, retriedForThisAction: true, consentWithoutRecovery: false));
        Assert.Equal(RecoveryGate.Proceed, RiskPolicy.Gate(RiskLevel.Critical, true, RecoveryStatus.Failed, retriedForThisAction: true, consentWithoutRecovery: true));
    }

    [Fact]
    public void Moderada_sem_ponto_segue_com_aviso()
    {
        Assert.Equal(RecoveryGate.Proceed, RiskPolicy.Gate(RiskLevel.Moderate, true, RecoveryStatus.Failed, false, false));
    }

    [Fact]
    public void Falhou_nao_conta_como_recuperacao()
    {
        Assert.False(RiskPolicy.IsRecoverable(RecoveryStatus.Failed));
        Assert.False(RiskPolicy.IsRecoverable(RecoveryStatus.None));
    }
}
