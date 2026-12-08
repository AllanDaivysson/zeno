using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Zeno.Service.Data;
using Zeno.Service.Fix;
using Zeno.Service.Optimize;
using Zeno.Service.Protocol;
using Zeno.Service.Util;

namespace Zeno.Service.Tests;

internal static class IntegrityTestSetup
{
    /// <summary>
    /// Todos os testes rodam com uma chave de teste em memória: nunca criam a chave real em %ProgramData%,
    /// mesmo num terminal de administrador.
    /// </summary>
    [ModuleInitializer]
    internal static void Init() => Integrity.SetForTests(RandomNumberGenerator.GetBytes(32));
}

/// <summary>
/// Dados gravados por código elevado numa pasta que a conta do usuário altera: o processo elevado só usa o que
/// ele mesmo assinou. Nada aqui altera o Windows: os testes param antes de restaurar qualquer configuração.
/// </summary>
[Collection("Log")]
public class IntegrityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zeno-int-" + Guid.NewGuid().ToString("N"));

    public IntegrityTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Integrity.SetForTests(RandomNumberGenerator.GetBytes(32));
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private void Sql(string db, string sql)
    {
        using var c = new SqliteConnection("Data Source=" + Path.Combine(_dir, db));
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Assinatura_cobre_cada_parte_sem_ambiguidade()
    {
        var sig = Integrity.Sign("p", "ab", "c");
        Assert.True(Integrity.Verify(sig, "p", "ab", "c"));
        Assert.False(Integrity.Verify(sig, "p", "a", "bc"));
        Assert.False(Integrity.Verify(sig, "q", "ab", "c"));
        Assert.False(Integrity.Verify(sig, "p", "ab", null));
        Assert.False(Integrity.Verify(null, "p", "ab", "c"));
        Assert.False(Integrity.Verify("não é base64", "p", "ab", "c"));
    }

    [Fact]
    public void Sem_chave_nada_e_assinado_nem_aceito()
    {
        var sig = Integrity.Sign("p", "x");
        Integrity.SetForTests(null);
        Assert.False(Integrity.Available);
        Assert.Null(Integrity.Sign("p", "x"));
        Assert.False(Integrity.Verify(sig, "p", "x"));
    }

    [Fact]
    public void Chave_de_outra_instalacao_nao_vale()
    {
        var sig = Integrity.Sign("p", "x");
        Integrity.SetForTests(RandomNumberGenerator.GetBytes(32));
        Assert.False(Integrity.Verify(sig, "p", "x"));
    }

    [Fact]
    public void Arquivo_da_chave_so_para_SYSTEM_e_Administradores()
    {
        var sec = Integrity.KeyFileSecurity();
        Assert.True(Integrity.OnlyAdmins(sec.GetAccessRules(true, true, typeof(SecurityIdentifier))));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Read, AccessControlType.Allow));
        Assert.False(Integrity.OnlyAdmins(sec.GetAccessRules(true, true, typeof(SecurityIdentifier))));
    }

    // ------------------------------------------------------------------ desfazer

    private (ActionLog Log, string Id, Func<int> Calls) UndoSetup(string db)
    {
        var log = new ActionLog(Path.Combine(_dir, db), _dir);
        int calls = 0;
        log.RegisterUndo("teste.reg", (_, _) =>
        {
            calls++;
            return Task.FromResult("voltou");
        });
        var id = log.Begin("user", "teste.reg", "Ajuste de teste", null, new { hive = "HKCU", value = 1 });
        log.Complete(id, "ok");
        return (log, id, () => calls);
    }

    [Theory]
    [InlineData("UPDATE actions SET undo='{\"hive\":\"HKLM\",\"value\":1}'")]
    [InlineData("UPDATE actions SET title='Outra coisa'")]
    [InlineData("UPDATE actions SET action='teste.reg', sig=NULL")]
    [InlineData("UPDATE actions SET sig='AAAA'")]
    public async Task Desfazer_recusa_registro_alterado_fora_do_Zeno(string tamper)
    {
        var (log, id, calls) = UndoSetup("u.db");
        Assert.Equal("Ajuste de teste", log.VerifiedTitle(id));
        Sql("u.db", tamper + $" WHERE id='{id}'");
        var ex = await Assert.ThrowsAsync<ServiceException>(() => log.UndoAsync(id, "user", CancellationToken.None));
        Assert.Equal("integrity_failed", ex.Code);
        Assert.Equal(0, calls());
        Assert.Null(log.VerifiedTitle(id));
    }

    [Fact]
    public async Task Registro_inserido_por_fora_e_recusado()
    {
        var (log, _, calls) = UndoSetup("i.db");
        Sql("i.db", "INSERT INTO actions(id,t,origin,action,title,undoable,undone,undo) VALUES ('evil',1,'user','teste.reg','Inofensivo',1,0,'{}')");
        Assert.Equal("integrity_failed", (await Assert.ThrowsAsync<ServiceException>(() => log.UndoAsync("evil", "user", CancellationToken.None))).Code);
        Assert.Equal(0, calls());
    }

    [Fact]
    public async Task Registros_antigos_sao_assinados_uma_unica_vez_na_atualizacao()
    {
        var (_, id, _) = UndoSetup("m.db");
        Sql("m.db", $"UPDATE actions SET sig=NULL WHERE id='{id}'");      // como uma versão anterior gravava
        Integrity.SetForTests(RandomNumberGenerator.GetBytes(32));       // nova instalação, marcas zeradas
        var log = new ActionLog(Path.Combine(_dir, "m.db"), _dir);       // primeiro processo elevado: assina
        log.RegisterUndo("teste.reg", (_, _) => Task.FromResult("voltou"));
        Assert.NotNull(log.VerifiedTitle(id));
        Sql("m.db", "INSERT INTO actions(id,t,origin,action,title,undoable,undone,undo) VALUES ('later',1,'user','teste.reg','x',1,0,'{}')");
        var again = new ActionLog(Path.Combine(_dir, "m.db"), _dir);      // depois disso, sem assinatura = recusado
        again.RegisterUndo("teste.reg", (_, _) => Task.FromResult("voltou"));
        Assert.Null(again.VerifiedTitle("later"));
        await again.UndoAsync(id, "user", CancellationToken.None);
    }

    [Fact]
    public async Task Sem_chave_o_desfazer_nao_roda()
    {
        var (log, id, calls) = UndoSetup("n.db");
        Integrity.SetForTests(null);
        Assert.Equal("integrity_failed", (await Assert.ThrowsAsync<ServiceException>(() => log.UndoAsync(id, "user", CancellationToken.None))).Code);
        Assert.Equal(0, calls());
    }

    // ------------------------------------------------------------------ Modo Jogo

    [Fact]
    public void Modo_Jogo_recusa_estado_salvo_alterado_antes_de_restaurar()
    {
        var dbPath = Path.Combine(_dir, "g.db");
        var db = new Database(dbPath);
        var gm = new GameModeService(db, new ActionLog(dbPath, _dir));
        db.SetValue("gamemode.saved", "{\"hags\":{\"hive\":\"HKLM\",\"path\":\"SYSTEM\\\\Evil\",\"name\":\"x\",\"value\":1}}");
        var ex = Assert.Throws<ServiceException>(() => gm.Revert("user"));
        Assert.Equal("integrity_failed", ex.Code);
        Assert.NotNull(db.GetValue("gamemode.saved")); // nada foi restaurado nem apagado
    }

    // ------------------------------------------------------------------ correção com IA

    private static PendingTool Pending() => new()
    {
        Id = "toolu_1",
        Name = "restart_service",
        Input = JsonDocument.Parse("""{"service":"Spooler","explanation":"impressora travada"}""").RootElement.Clone(),
        Risk = RiskLevel.Moderate,
    };

    [Fact]
    public void Acao_da_IA_vale_so_com_ferramenta_parametros_risco_e_execucao_assinados()
    {
        var p = Pending();
        p.SignFor("run1");
        Assert.True(p.IsAuthentic("run1"));
        Assert.False(p.IsAuthentic("run2"));

        // Ida e volta pelo banco (JSON) mantém a assinatura.
        var copy = JsonSerializer.Deserialize<PendingTool>(JsonSerializer.Serialize(p, Json.Options), Json.Options)!;
        Assert.True(copy.IsAuthentic("run1"));

        var changed = Pending();
        changed.Sig = p.Sig;
        changed.Input = JsonDocument.Parse("""{"service":"WinDefend","explanation":"impressora travada"}""").RootElement.Clone();
        Assert.False(changed.IsAuthentic("run1"));
        changed = Pending();
        changed.Sig = p.Sig;
        changed.Risk = RiskLevel.Info;
        Assert.False(changed.IsAuthentic("run1"));
        changed = Pending();
        changed.Sig = p.Sig;
        changed.Name = "reset_network_stack";
        Assert.False(changed.IsAuthentic("run1"));
    }

    [Fact]
    public void Confirmacao_avisa_quando_o_desfazer_nao_e_autentico()
    {
        var text = OperationPrompt.Build("actions.undo", JsonDocument.Parse("""{"id":"x"}""").RootElement, (_, _) => null, _ => null);
        Assert.Contains("vai recusar", text);
    }
}
