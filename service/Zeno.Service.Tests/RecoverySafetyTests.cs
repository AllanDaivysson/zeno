using System.Text.Json;
using Zeno.Service.Data;
using Zeno.Service.Fix;
using Zeno.Service.Gpu;
using Zeno.Service.Protocol;
using Zeno.Service.SystemOps;

namespace Zeno.Service.Tests;

/// <summary>Ponto de restauração, decisão de aprovação/consentimento e segurança do DDU/Modo Seguro.</summary>
public class RecoverySafetyTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    // ------------------------------------------------------------------ ponto de restauração

    [Fact]
    public void Ponto_novo_confirmado_e_criado()
    {
        var r = RestorePoint.Evaluate(0, Now.AddDays(-3), Now.AddSeconds(-5), Now);
        Assert.Equal(RecoveryStatus.Created, r.Status);
        Assert.True(r.Ok);
    }

    [Fact]
    public void Primeiro_ponto_da_maquina_e_criado()
    {
        Assert.Equal(RecoveryStatus.Created, RestorePoint.Evaluate(0, null, Now, Now).Status);
    }

    [Fact]
    public void Codigo_de_erro_nunca_vira_sucesso_mesmo_com_ponto_recente()
    {
        var r = RestorePoint.Evaluate(1058, Now.AddHours(-1), null, Now);
        Assert.Equal(RecoveryStatus.Failed, r.Status);
        Assert.False(r.Ok);
        Assert.Contains("Proteção do Sistema", r.Message);
    }

    [Fact]
    public void Windows_ignorou_mas_ha_ponto_recente_e_reaproveitado_e_dito_claramente()
    {
        var r = RestorePoint.Evaluate(0, Now.AddHours(-3), Now.AddHours(-3), Now);
        Assert.Equal(RecoveryStatus.RecentExists, r.Status);
        Assert.True(r.Ok);
        Assert.Contains("não criou um ponto novo", r.Message);
        Assert.Contains("08/12/2026", r.Message);
        Assert.Contains("alterações feitas depois", r.Message);
    }

    [Fact]
    public void Retorno_zero_sem_ponto_novo_e_sem_ponto_recente_e_falha()
    {
        Assert.Equal(RecoveryStatus.Failed, RestorePoint.Evaluate(0, Now.AddDays(-5), Now.AddDays(-5), Now).Status);
        Assert.Equal(RecoveryStatus.Failed, RestorePoint.Evaluate(0, null, null, Now).Status);
    }

    [Fact]
    public void Falha_na_leitura_anterior_nao_confunde_ponto_velho_com_ponto_novo()
    {
        var attempt = Now;
        var stale = RestorePoint.Evaluate(0, null, Now.AddHours(-2), attempt, Now);
        Assert.Equal(RecoveryStatus.Failed, stale.Status);
        Assert.False(stale.Ok);
    }

    // ------------------------------------------------------------------ aprovação e consentimento

    private static PendingTool Pending(string name = "reset_network_stack") =>
        new() { Id = "toolu_1", Name = name, Input = JsonDocument.Parse("{}").RootElement.Clone(), Risk = RiskLevel.Critical };

    [Fact]
    public void Aprovacao_normal()
    {
        var p = Pending();
        FixService.ApplyDecision(p, approved: true, withoutRestorePoint: false);
        Assert.True(p.Approved);
        Assert.False(p.ConsentWithoutRecovery);
    }

    [Fact]
    public void Nao_aprova_duas_vezes()
    {
        var p = Pending();
        FixService.ApplyDecision(p, true, false);
        Assert.Equal("already_decided", Assert.Throws<ServiceException>(() => FixService.ApplyDecision(p, false, false)).Code);
    }

    [Fact]
    public void Sem_ponto_de_restauracao_aprovar_simples_nao_basta()
    {
        var p = Pending();
        p.Approved = true;
        p.NeedsRecoveryConsent = true;
        var ex = Assert.Throws<ServiceException>(() => FixService.ApplyDecision(p, approved: true, withoutRestorePoint: false));
        Assert.Equal("consent_required", ex.Code);
        Assert.False(p.ConsentWithoutRecovery);
        Assert.True(p.NeedsRecoveryConsent);
    }

    [Fact]
    public void Consentimento_explicito_libera_a_acao_critica()
    {
        var p = Pending();
        p.Approved = true;
        p.NeedsRecoveryConsent = true;
        FixService.ApplyDecision(p, approved: true, withoutRestorePoint: true);
        Assert.True(p.ConsentWithoutRecovery);
        Assert.False(p.NeedsRecoveryConsent);
        Assert.Equal(RecoveryGate.Proceed, RiskPolicy.Gate(p.Risk, true, RecoveryStatus.Failed, true, p.ConsentWithoutRecovery));
    }

    [Fact]
    public void Recusar_sem_ponto_recusa_a_acao()
    {
        var p = Pending();
        p.Approved = true;
        p.NeedsRecoveryConsent = true;
        FixService.ApplyDecision(p, approved: false, withoutRestorePoint: false);
        Assert.False(p.Approved);
        Assert.False(p.ConsentWithoutRecovery);
    }

    [Fact]
    public void Consentimento_sem_ponto_fora_de_hora_e_rejeitado()
    {
        var p = Pending();
        Assert.Equal("invalid_params", Assert.Throws<ServiceException>(() => FixService.ApplyDecision(p, true, withoutRestorePoint: true)).Code);
    }

    [Fact]
    public void Ponto_reaproveitado_exige_consentimento_separado_antes_de_continuar()
    {
        var p = Pending();
        p.Approved = true;
        p.NeedsRecentRestoreConsent = true;
        var ex = Assert.Throws<ServiceException>(() => FixService.ApplyDecision(p, true, false));
        Assert.Equal("consent_required", ex.Code);
        Assert.False(p.AcceptRecentRestorePoint);
        FixService.ApplyDecision(p, true, false, acceptRecentRestorePoint: true);
        Assert.True(p.AcceptRecentRestorePoint);
        Assert.False(p.NeedsRecentRestoreConsent);
    }

    [Fact]
    public void Recusa_de_ponto_reaproveitado_bloqueia_a_acao()
    {
        var p = Pending();
        p.Approved = true;
        p.NeedsRecentRestoreConsent = true;
        FixService.ApplyDecision(p, false, false);
        Assert.False(p.AcceptRecentRestorePoint);
        Assert.False(p.Approved);
    }

    [Fact]
    public void Acao_ja_iniciada_nao_aceita_nova_decisao()
    {
        var p = Pending();
        p.Approved = true;
        p.StartedAt = DateTime.UtcNow;
        p.NeedsRecoveryConsent = true;
        Assert.Equal("already_decided", Assert.Throws<ServiceException>(() => FixService.ApplyDecision(p, true, true)).Code);
    }

    [Fact]
    public void Estado_antigo_sem_risco_salvo_vira_critico()
    {
        // Execuções gravadas por versões anteriores não têm "risk": o pior caso é assumido.
        var p = JsonSerializer.Deserialize<PendingTool>("""{"id":"a","name":"run_sfc","input":{}}""", Json.Options)!;
        Assert.Equal(RiskLevel.Critical, p.Risk);
        Assert.Null(p.StartedAt);
    }

    [Fact]
    public void Resultado_de_acao_interrompida_avisa_para_nao_repetir()
    {
        Assert.Contains("NÃO foi repetida", FixService.InterruptedResult);
    }

    // ------------------------------------------------------------------ DDU / Modo Seguro

    private static string Script() => DduScript.Build(new DduScript.Options(@"C:\Zeno\DDU\Display Driver Uninstaller.exe", new[] { "-silent", "-cleanamd" },
        @"C:\Zeno\ddu\ran.txt", @"C:\Zeno\ddu\ddu-run.log", @"C:\Windows\System32"));

    [Fact]
    public void Script_sai_do_modo_seguro_antes_de_qualquer_outra_coisa()
    {
        var s = Script();
        int safeboot = s.IndexOf("/deletevalue {current} safeboot", StringComparison.Ordinal);
        int ddu = s.IndexOf("Display Driver Uninstaller.exe", StringComparison.Ordinal);
        int reboot = s.LastIndexOf("shutdown.exe", StringComparison.Ordinal);
        Assert.True(safeboot > 0 && safeboot < ddu && ddu < reboot);
    }

    [Fact]
    public void Script_guarda_o_codigo_do_DDU_no_marcador()
    {
        var lines = Script().Split("\r\n");
        int start = Array.FindIndex(lines, l => l.StartsWith("start ", StringComparison.Ordinal));
        Assert.Equal("set ZENO_RC=%errorlevel%", lines[start + 1]);
        Assert.Contains(lines, l => l.StartsWith(">", StringComparison.Ordinal) && l.Contains("ran.txt") && l.EndsWith("echo rc=%ZENO_RC%", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("rc=0\r\n", 0)]
    [InlineData("rc=3", 3)]
    [InlineData("rc=-1", -1)]
    [InlineData("ok", null)]
    [InlineData("", null)]
    [InlineData("rc=abc", null)]
    public void Marcador_do_DDU(string content, int? expected)
    {
        Assert.Equal(expected, DduScript.ParseRanMarker(content));
    }

    [Theory]
    [InlineData("C:\\x\"&calc")]
    [InlineData("C:\\x%PATH%")]
    [InlineData("C:\\x|y")]
    public void Caminho_perigoso_no_script_e_recusado(string path)
    {
        Assert.Throws<ArgumentException>(() => DduScript.Quote(path));
    }

    [Fact]
    public void Argumento_do_DDU_com_shell_e_recusado()
    {
        Assert.Throws<ArgumentException>(() => DduScript.Build(new DduScript.Options("C:\\d.exe", new[] { "-silent & calc" }, "C:\\r", "C:\\l", "C:\\Windows\\System32")));
    }

    [Fact]
    public void Deteccao_de_safeboot_no_BCD()
    {
        const string withSafe = "Carregador de Inicialização do Windows\r\n-------------------\r\nidentificador           {current}\r\nsafeboot                Minimal\r\n";
        const string without = "identificador           {current}\r\nrecoveryenabled         Yes\r\n";
        const string altShell = "identificador           {current}\r\nsafebootalternateshell  No\r\n";
        Assert.True(GpuDriverService.SafeBootListed(withSafe));
        Assert.False(GpuDriverService.SafeBootListed(without));
        Assert.False(GpuDriverService.SafeBootListed(altShell));
    }

    [Fact]
    public void Ajuda_para_sair_do_modo_seguro_existe()
    {
        Assert.Contains("msconfig", DduScript.ManualExitHelp);
        Assert.Contains("Inicialização segura", DduScript.ManualExitHelp);
    }
}
