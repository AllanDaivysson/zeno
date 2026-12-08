using System.Collections.Concurrent;
using System.Text.Json;
using Zeno.Service.Protocol;

namespace Zeno.Service.Tests;

/// <summary>Contrato de consentimento: verificado pelo Router real, antes de o handler rodar.</summary>
public class ConsentTests
{
    private sealed class Sink : IMessageSink
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public void Send(object message) => Lines.Enqueue(JsonSerializer.Serialize(message, message.GetType(), Json.Options));
    }

    private static async Task<(JsonElement Reply, bool Ran)> Call(string method, string paramsJson)
    {
        var sink = new Sink();
        var router = new Router(sink);
        bool ran = false;
        router.Register(method, _ => { ran = true; return new { ok = true }; });
        await router.HandleLineAsync($$"""{"id":1,"method":"{{method}}","params":{{paramsJson}}}""");
        Assert.True(sink.Lines.TryDequeue(out var line));
        return (JsonDocument.Parse(line!).RootElement.Clone(), ran);
    }

    public static TheoryData<string> Sensitive()
    {
        var d = new TheoryData<string>();
        foreach (var m in Consent.Methods.Keys) d.Add(m);
        return d;
    }

    [Theory]
    [MemberData(nameof(Sensitive))]
    public async Task Sem_confirmed_o_handler_nao_roda(string method)
    {
        foreach (var p in new[] { "{}", """{"confirmed":false}""", """{"confirmed":"true"}""", """{"confirmed":1}""" })
        {
            var (reply, ran) = await Call(method, p);
            Assert.False(ran, $"{method} rodou com {p}");
            Assert.Equal("consent_required", reply.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Theory]
    [MemberData(nameof(Sensitive))]
    public async Task Com_confirmed_true_o_handler_roda(string method)
    {
        var (reply, ran) = await Call(method, """{"confirmed":true}""");
        Assert.True(ran);
        Assert.True(reply.GetProperty("result").GetProperty("ok").GetBoolean());
    }

    [Theory]
    [InlineData("drivers.install")]
    [InlineData("gpu.installVersion")]
    [InlineData("gpu.ddu.run")]
    public async Task Sem_ponto_de_restauracao_exige_opt_out_explicito(string method)
    {
        var (blocked, ran) = await Call(method, """{"confirmed":true,"createRestorePoint":false}""");
        Assert.False(ran);
        Assert.Contains("withoutRestorePoint", blocked.GetProperty("error").GetProperty("message").GetString());

        var (_, ran2) = await Call(method, """{"confirmed":true,"createRestorePoint":false,"withoutRestorePoint":true}""");
        Assert.True(ran2);

        var (bad, ran3) = await Call(method, """{"confirmed":true,"createRestorePoint":"no"}""");
        Assert.False(ran3);
        Assert.Equal("invalid_params", bad.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Metodos_de_leitura_nao_exigem_consentimento()
    {
        var (_, ran) = await Call("drivers.scan", "{}");
        Assert.True(ran);
    }

    [Fact]
    public void Todo_metodo_que_altera_o_sistema_esta_no_contrato()
    {
        // Lista revisada à mão: se um método novo que altera o Windows for registrado, ele precisa entrar aqui
        // (e em Consent.Methods) ou ser justificado como exceção.
        var src = File.ReadAllText(Path.Combine(FindRepo(), "service", "Zeno.Service", "ServiceHost.cs"));
        var registered = System.Text.RegularExpressions.Regex.Matches(src, @"r\.Register\(""([a-zA-Z.]+)""").Select(m => m.Groups[1].Value).ToHashSet();
        string[] mutating = ["drivers.install", "gpu.installVersion", "gpu.ddu.run", "system.restart", "health.memtest.schedule", "gamemode.apply", "net.dns.set", "actions.undo", "app.installMonitor"];
        // Exceções justificadas: reversíveis e de efeito local pequeno, já confirmadas pela interface ou pelo fluxo próprio.
        string[] exempt = ["startup.setEnabled", "rtss.setEnabled", "gamemode.revert", "gpu.ddu.cancel", "gpu.ddu.prepare", "settings.set", "fix.approve", "fix.start", "fix.cancel", "fix.manualDone", "fix.reject", "fix.resume", "routes.forget", "games.start", "games.stop"];
        foreach (var m in mutating)
        {
            Assert.Contains(m, registered);
            Assert.True(Consent.Methods.ContainsKey(m), m);
        }
        var unknown = registered.Except(mutating).Except(exempt)
            .Where(m => !System.Text.RegularExpressions.Regex.IsMatch(m, @"\.(get|list|status|results|history|snapshot|info|scan|versions|sessions|art|ping|disks|servers|trace|benchmark|speedtest|explainAi)$|^app\.ping$"))
            .ToList();
        Assert.True(unknown.Count == 0, "Métodos sem classificação de consentimento: " + string.Join(", ", unknown));
    }

    internal static string FindRepo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "service", "Zeno.Service"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("raiz do repositório");
    }
}
