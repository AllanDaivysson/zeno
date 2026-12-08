using System.Text.Json;
using Zeno.Service.Data;
using Zeno.Service.Protocol;
using Zeno.Service.Util;

namespace Zeno.Service.Tests;

[Collection("Log")]
public class SecretsAndSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zeno-sec-" + Guid.NewGuid().ToString("N"));

    public SecretsAndSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Log.Init(null);
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private const string FakeKey = "sk-ant-api03-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-zzzzzz";

    // ------------------------------------------------------------------ redação

    [Theory]
    [InlineData("Erro com a chave " + FakeKey + " na requisição")]
    [InlineData("x-api-key: " + FakeKey)]
    [InlineData("{\"aiKey\":\"" + FakeKey + "\"}")]
    [InlineData("Authorization: Bearer abcdefghijklmnop.qrstuvwxyz")]
    [InlineData("api_key=minha-chave-secreta-123")]
    public void Segredos_sao_mascarados(string text)
    {
        var r = Secrets.Redact(text);
        Assert.DoesNotContain(FakeKey, r);
        Assert.DoesNotContain("abcdefghijklmnop", r);
        Assert.DoesNotContain("minha-chave-secreta", r);
        Assert.Contains(Secrets.Mask, r);
    }

    [Fact]
    public void Texto_comum_nao_e_alterado()
    {
        const string t = "Driver AMD 25.9.1 instalado. Código de saída 0. Temperatura 61 °C.";
        Assert.Equal(t, Secrets.Redact(t));
    }

    [Fact]
    public void Caminho_do_perfil_vira_variavel()
    {
        Assert.Equal(@"Log em %USERPROFILE%\AppData\Local\Zeno", Secrets.RedactProfile(@"Log em C:\Users\Fulano\AppData\Local\Zeno", @"C:\Users\Fulano"));
        Assert.Equal("nada aqui", Secrets.RedactProfile("nada aqui", ""));
    }

    [Fact]
    public void Log_em_arquivo_nunca_grava_a_chave()
    {
        var logs = Path.Combine(_dir, "logs");
        Log.Init(logs, stderr: false);
        Log.Info("teste com " + FakeKey);
        Log.Error("falha", new InvalidOperationException("x-api-key: " + FakeKey));
        var text = string.Concat(Directory.GetFiles(logs).Select(File.ReadAllText));
        Assert.Contains("teste com sk-ant-***", text);
        Assert.DoesNotContain(FakeKey, text);
        Assert.DoesNotContain("AbCdEfGhIj", text);
    }

    [Fact]
    public void Logs_legados_sao_anonymizados_sem_apagar_evidencias()
    {
        var logs = Path.Combine(_dir, "logs");
        Directory.CreateDirectory(logs);
        var path = Path.Combine(logs, "service-20260101.log");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        File.WriteAllText(path, $"erro preservado em {profile}\\AppData\\Local\\Zeno\\dump.dmp{Environment.NewLine}");
        Log.Init(logs, stderr: false);
        var text = File.ReadAllText(path);
        Assert.Contains("erro preservado", text);
        Assert.Contains("%USERPROFILE%", text);
        Assert.DoesNotContain(profile, text, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(path));
    }

    // ------------------------------------------------------------------ configurações e chave

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Execucao_automatica_da_IA_vem_desligada_em_instalacao_nova()
    {
        var store = new SettingsStore(_dir);
        Assert.False(store.Get().AiAutoSafeActions);
    }

    [Fact]
    public void Settings_antigo_sem_o_campo_fica_desligado()
    {
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{"theme":"dark"}""");
        Assert.False(new SettingsStore(_dir).Get().AiAutoSafeActions);
    }

    [Fact]
    public void Migracao_revoga_execucao_automatica_antiga_e_persiste_a_revogacao()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{"theme":"dark","aiAutoSafeActions":true}""");
        var store = new SettingsStore(_dir);
        Assert.False(store.Get().AiAutoSafeActions);
        Assert.True(store.Get().AiAutoSafeActionsConsentRecorded);
        var saved = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        Assert.False(saved.GetProperty("aiAutoSafeActions").GetBoolean());
        Assert.True(saved.GetProperty("aiAutoSafeActionsConsentRecorded").GetBoolean());
    }

    [Fact]
    public void Quem_ligou_explicitamente_continua_ligado()
    {
        var store = new SettingsStore(_dir);
        store.Apply(J("""{"aiAutoSafeActions":true}"""));
        Assert.True(new SettingsStore(_dir).Get().AiAutoSafeActions);
    }

    [Fact]
    public void Chave_e_protegida_com_DPAPI_e_nunca_volta_nas_configuracoes()
    {
        var store = new SettingsStore(_dir);
        store.Apply(J("{\"aiKey\":\"" + FakeKey + "\"}"));
        var raw = File.ReadAllBytes(Path.Combine(_dir, "aikey.bin"));
        Assert.DoesNotContain("sk-ant", System.Text.Encoding.UTF8.GetString(raw));
        Assert.DoesNotContain("sk-ant", System.Text.Encoding.Unicode.GetString(raw));
        Assert.Equal(FakeKey, store.GetAiKey());
        Assert.DoesNotContain(FakeKey, Json.Serialize(store.Get()));
        Assert.False(File.Exists(Path.Combine(_dir, "aikey.bin.tmp")));
    }

    [Theory]
    [InlineData("curta")]
    [InlineData("sk-ant-com espaço no meio 0123456789")]
    public void Chave_com_formato_invalido_e_recusada_sem_apagar_a_atual(string bad)
    {
        var store = new SettingsStore(_dir);
        store.Apply(J("{\"aiKey\":\"" + FakeKey + "\"}"));
        Assert.Equal("invalid_params", Assert.Throws<ServiceException>(() => store.Apply(J("{\"aiKey\":\"" + bad + "\"}"))).Code);
        Assert.Equal(FakeKey, store.GetAiKey());
    }

    // ------------------------------------------------------------------ histórico de ações / desfazer

    [Fact]
    public async Task Desfazer_que_falha_fica_registrado_e_a_acao_continua_desfazivel()
    {
        var log = new ActionLog(Path.Combine(_dir, "a.db"), _dir);
        log.RegisterUndo("teste.x", (_, _) => throw new ServiceException("boom", "não deu"));
        var id = log.Begin("ai", "teste.x", "Teste", null, new { previous = 1 });
        log.Complete(id, "ok");
        await Assert.ThrowsAsync<ServiceException>(() => log.UndoAsync(id, "user", CancellationToken.None));
        var list = log.List();
        Assert.Contains(list, a => a.Action == "undo" && a.Result!.StartsWith("Falhou", StringComparison.Ordinal));
        Assert.True(log.Find(id)!.Undoable);
    }

    [Fact]
    public async Task Desfazer_restaura_o_estado_anterior_gravado_antes_da_alteracao()
    {
        var log = new ActionLog(Path.Combine(_dir, "b.db"), _dir);
        int restored = -1;
        log.RegisterUndo("teste.y", (d, _) =>
        {
            restored = d.GetProperty("previous").GetInt32();
            return Task.FromResult("voltou");
        });
        var id = log.Begin("user", "teste.y", "Teste", null, new { previous = 42 });
        Assert.True(File.Exists(Path.Combine(_dir, "undo", id + ".json")));
        log.Complete(id, "ok");
        await log.UndoAsync(id, "user", CancellationToken.None);
        Assert.Equal(42, restored);
        Assert.True(log.Find(id)!.Undone);
        Assert.Equal("already_undone", (await Assert.ThrowsAsync<ServiceException>(() => log.UndoAsync(id, "user", CancellationToken.None))).Code);
    }

    [Fact]
    public void Acao_sem_estado_anterior_nao_e_desfazivel()
    {
        var log = new ActionLog(Path.Combine(_dir, "c.db"), _dir);
        log.RegisterUndo("teste.z", (_, _) => Task.FromResult(""));
        var id = log.Begin("user", "teste.z", "Teste", null, null);
        Assert.False(log.Find(id)!.Undoable);
    }
}
