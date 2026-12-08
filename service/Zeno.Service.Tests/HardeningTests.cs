using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Zeno.Service.Data;
using Zeno.Service.Fix;
using Zeno.Service.Gpu;
using Zeno.Service.Protocol;
using Zeno.Service.SystemOps;
using Zeno.Service.Util;

namespace Zeno.Service.Tests;

/// <summary>Auditoria complementar: BCD sem depender de idioma, pasta protegida, reparos, rede, migração e restauração.</summary>
[Collection("Log")]
public sealed class HardeningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zeno-hard-" + Guid.NewGuid().ToString("N"));

    public HardeningTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        RepairSlot.RunningRepairs = () => [];
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ BCD / Modo Seguro

    [Theory]
    [InlineData(0, false, null, null, true)]           // WMI: sem safeboot → limpo
    [InlineData(0, true, null, null, false)]           // WMI manda, mesmo com /deletevalue ok
    [InlineData(1, false, null, null, true)]           // valor já não existia
    [InlineData(0, null, 1, null, false)]              // sem WMI e /enum falhou → NÃO dá como limpo
    [InlineData(0, null, null, null, false)]           // nenhuma conferência → NÃO dá como limpo
    public void Decisao_de_safeboot_limpo_nunca_supoe_sucesso(int del, bool? wmi, int? enumExit, string? enumOut, bool expected)
    {
        Assert.Equal(expected, GpuDriverService.SafeBootCleared(del, wmi, enumExit, enumOut));
    }

    [Theory]
    [InlineData("Windows Boot Loader\r\nidentifier              {current}\r\nsafeboot                Minimal\r\n", false)]
    [InlineData("Carregador de Inicialização do Windows\r\nidentificador           {current}\r\nrecoveryenabled         Yes\r\n", true)]
    [InlineData("Windows-Startladeprogramm\r\nBezeichner              {current}\r\nsafeboot                Minimal\r\n", false)]
    [InlineData("Chargeur de démarrage Windows\r\nidentificateur          {current}\r\nsafebootalternateshell  No\r\n", true)]
    public void Fallback_do_bcdedit_usa_so_o_nome_invariante_do_elemento(string enumOutput, bool cleared)
    {
        Assert.Equal(cleared, GpuDriverService.SafeBootCleared(0, null, 0, enumOutput));
    }

    [Fact]
    public void Fallback_recusa_saida_que_nao_e_do_carregador_atual()
    {
        // Sem "{current}" na saída, não há como saber qual objeto foi lido.
        Assert.False(GpuDriverService.SafeBootCleared(0, null, 0, "identifier {fa926493-6f1c-4193-a414-58f0b2456d1e}\r\nrecoveryenabled Yes"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Leitura_estruturada_do_BCD_sem_admin_e_indeterminada_e_nao_falsa()
    {
        // Chamada REAL ao provedor WMI do BCD. Sem admin, o Windows nega: tem que voltar null (desconhecido), nunca false.
        if (Native.IsAdministrator()) return;
        Assert.Null(GpuDriverService.SafeBootConfiguredViaWmi(GpuDriverService.BcdCurrentGuid));
    }

    [AdminFact]
    [Trait("Category", "Integration")]
    public void Leitura_estruturada_do_BCD_como_admin_responde_num_boot_normal()
    {
        Assert.False(GpuDriverService.SafeBootConfiguredViaWmi(GpuDriverService.BcdCurrentGuid));
    }

    // ------------------------------------------------------------------ pasta protegida

    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private static AuthorizationRuleCollection Rules(params (SecurityIdentifier Sid, FileSystemRights Rights)[] rules)
    {
        var sec = new DirectorySecurity();
        foreach (var (sid, r) in rules) sec.AddAccessRule(new FileSystemAccessRule(sid, r, AccessControlType.Allow));
        return sec.GetAccessRules(true, false, typeof(SecurityIdentifier));
    }

    [Fact]
    public void Pasta_que_usuario_comum_pode_alterar_nao_e_confiavel()
    {
        Assert.True(SecureDir.GrantsWriteToUntrusted(Rules((Users, FileSystemRights.Modify))));
        Assert.True(SecureDir.GrantsWriteToUntrusted(Rules((Users, FileSystemRights.WriteData))));
        Assert.True(SecureDir.GrantsWriteToUntrusted(Rules((Users, FileSystemRights.ChangePermissions))));
        Assert.False(SecureDir.GrantsWriteToUntrusted(Rules((Users, FileSystemRights.ReadAndExecute), (Admins, FileSystemRights.FullControl))));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Pasta_do_perfil_do_usuario_e_rejeitada_como_pasta_de_execucao_elevada()
    {
        // Pasta REAL criada por este usuário (dono = usuário): é exatamente o caso de %LOCALAPPDATA%.
        Assert.False(SecureDir.IsTrusted(new DirectoryInfo(_dir)));
    }

    [Fact]
    public void Sem_admin_a_pasta_protegida_nao_e_criada()
    {
        if (Native.IsAdministrator()) return;
        Assert.Equal("not_admin", Assert.Throws<ServiceException>(() => SecureDir.Ensure("ddu")).Code);
    }

    [AdminFact]
    [Trait("Category", "Integration")]
    public void Como_admin_cria_pasta_protegida_e_poe_de_lado_a_pre_criada()
    {
        var old = SecureDir.Root;
        try
        {
            SecureDir.Root = Path.Combine(_dir, "secure");
            Directory.CreateDirectory(Path.Combine(SecureDir.Root, "ddu"));   // pré-criada com herança do usuário
            var d = SecureDir.Ensure("ddu");
            Assert.True(SecureDir.IsTrusted(new DirectoryInfo(d)));
            Assert.Contains(Directory.GetDirectories(SecureDir.Root), x => x.Contains(".untrusted-", StringComparison.Ordinal));
        }
        finally
        {
            SecureDir.Root = old;
        }
    }

    // ------------------------------------------------------------------ reparos

    [Fact]
    public async Task Dois_reparos_ao_mesmo_tempo_sao_recusados()
    {
        RepairSlot.RunningRepairs = () => [];
        using (await RepairSlot.EnterAsync("SFC", CancellationToken.None))
        {
            var ex = await Assert.ThrowsAsync<ServiceException>(() => RepairSlot.EnterAsync("DISM", CancellationToken.None));
            Assert.Equal("busy", ex.Code);
        }
        using (await RepairSlot.EnterAsync("DISM", CancellationToken.None)) { }   // liberou
    }

    [Fact]
    public async Task Reparo_ja_rodando_no_Windows_bloqueia_e_nao_prende_a_vaga()
    {
        RepairSlot.RunningRepairs = () => ["dism"];
        var ex = await Assert.ThrowsAsync<ServiceException>(() => RepairSlot.EnterAsync("SFC", CancellationToken.None));
        Assert.Contains("DISM", ex.Message);
        RepairSlot.RunningRepairs = () => [];
        using (await RepairSlot.EnterAsync("SFC", CancellationToken.None)) { }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Processo_real_que_falha_ou_estoura_o_tempo_nao_vira_sucesso()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var fail = await Proc.RunAsync(cmd, ["/c", "exit 5"], TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal("command_failed", Assert.Throws<ServiceException>(() => FixTools.RepairResult("DISM", fail)).Code);

        var slow = await Proc.RunAsync(powershell, ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"], TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.True(slow.TimedOut);
        Assert.True(slow.ProcessStopped);
        Assert.Equal("timeout", Assert.Throws<ServiceException>(() => FixTools.RepairResult("SFC", slow)).Code);

        var ok = await Proc.RunAsync(cmd, ["/c", "exit 0"], TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Contains("código 0", FixTools.RepairResult("SFC", ok));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Cancelamento_real_encerra_o_processo_e_informa_saida_parcial()
    {
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var ex = await Assert.ThrowsAsync<Proc.ProcessCancelledException>(() =>
            Proc.RunAsync(powershell, ["-NoProfile", "-Command", "Write-Output partial; Start-Sleep -Seconds 30"], TimeSpan.FromMinutes(1), cts.Token));
        Assert.True(ex.ProcessStopped);
    }

    // ------------------------------------------------------------------ rede

    [Fact]
    public void IP_fixo_e_descrito_para_ser_refeito_depois_do_reset()
    {
        var cfg = new StaticNetConfig("Ethernet", ["192.168.0.50"], ["255.255.255.0"], ["192.168.0.1"], ["1.1.1.1"], DhcpEnabled: false);
        Assert.True(NetConfigSnapshot.IsStatic(cfg));
        var text = NetConfigSnapshot.Describe([cfg]);
        Assert.Contains("192.168.0.50", text);
        Assert.Contains("1.1.1.1", text);
        Assert.Contains("DHCP", text);
        Assert.Equal("", NetConfigSnapshot.Describe([]));
        Assert.False(NetConfigSnapshot.IsStatic(cfg with { DhcpEnabled = true }));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Leitura_real_da_configuracao_de_rede_nao_lanca()
    {
        var list = NetConfigSnapshot.CaptureStatic();
        Assert.All(list, c => Assert.False(c.DhcpEnabled));
    }

    // ------------------------------------------------------------------ migração das configurações

    [Fact]
    public void Permissao_antiga_e_revogada_com_aviso_e_registro()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{"theme":"dark","aiAutoSafeActions":true}""");
        var store = new SettingsStore(_dir);
        Assert.False(store.Get().AiAutoSafeActions);
        Assert.True(store.Get().AiAutoSafeActionsRevokedNotice);
        Assert.True(JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("aiAutoSafeActionsRevokedNotice").GetBoolean());
        // Reabrir não repete a migração nem some com o aviso.
        Assert.True(new SettingsStore(_dir).Get().AiAutoSafeActionsRevokedNotice);
    }

    [Fact]
    public void Quem_nao_tinha_a_permissao_nao_recebe_aviso()
    {
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{"theme":"dark","aiAutoSafeActions":false}""");
        Assert.False(new SettingsStore(_dir).Get().AiAutoSafeActionsRevokedNotice);
    }

    [Theory]
    [InlineData("""{"aiAutoSafeActions":true}""", true)]
    [InlineData("""{"aiAutoSafeActions":false}""", false)]
    [InlineData("""{"aiAutoSafeActionsRevokedNotice":false}""", false)]
    public void Decisao_da_pessoa_encerra_o_aviso(string patch, bool autoAfter)
    {
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{"aiAutoSafeActions":true}""");
        var store = new SettingsStore(_dir);
        store.Apply(JsonDocument.Parse(patch).RootElement.Clone());
        Assert.False(store.Get().AiAutoSafeActionsRevokedNotice);
        Assert.Equal(autoAfter, store.Get().AiAutoSafeActions);
    }

    [Fact]
    public void Patch_nao_consegue_religar_o_aviso_nem_a_permissao_por_tabela()
    {
        var store = new SettingsStore(_dir);
        store.Apply(JsonDocument.Parse("""{"aiAutoSafeActionsRevokedNotice":true}""").RootElement.Clone());
        Assert.False(store.Get().AiAutoSafeActionsRevokedNotice);
        Assert.False(store.Get().AiAutoSafeActions);
    }

    // ------------------------------------------------------------------ ponto de restauração

    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Ponto_criado_mostra_data_e_impacto()
    {
        var r = RestorePoint.Evaluate(0, Now.AddDays(-3), Now.AddSeconds(-5), Now);
        Assert.Equal(RecoveryStatus.Created, r.Status);
        Assert.Contains("08/12/2026", r.Message);
        Assert.Contains(RestorePoint.Impact, r.Message);
    }

    [Fact]
    public void Ponto_reaproveitado_mostra_data_e_impacto()
    {
        var r = RestorePoint.Evaluate(0, Now.AddHours(-3), Now.AddHours(-3), Now);
        Assert.Equal(RecoveryStatus.RecentExists, r.Status);
        Assert.Contains(RestorePoint.Impact, r.Message);
        Assert.Contains("arquivos pessoais não são afetados", RestorePoint.Impact);
    }

    [Fact]
    public void Falha_nao_promete_restauracao()
    {
        var r = RestorePoint.Evaluate(1058, Now.AddHours(-1), null, Now);
        Assert.DoesNotContain(RestorePoint.Impact, r.Message);
    }

    // ------------------------------------------------------------------ marcador do DDU

    [Fact]
    public void Marcador_de_safeboot_nao_removido_e_reconhecido()
    {
        Assert.True(DduScript.IsSafeBootFailedMarker("safeboot_failed \r\n"));
        Assert.False(DduScript.IsSafeBootFailedMarker("rc=0"));
        Assert.Null(DduScript.ParseRanMarker("safeboot_failed"));
    }
}
