using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Zeno.Service.Protocol;
using Zeno.Service.SystemOps;

namespace Zeno.Service.Tests;

/// <summary>
/// Arquitetura híbrida de privilégios: monitor só leitura, auxiliar só operações confirmadas.
/// Nada aqui cria tarefa, abre UAC ou altera o Windows.
/// </summary>
public class PrivilegeTests
{
    private sealed class Sink : IMessageSink
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public void Send(object message) => Lines.Enqueue(JsonSerializer.Serialize(message, message.GetType(), Json.Options));
    }

    private static string Root => ConsentTests.FindRepo();

    private static async Task<(JsonElement Reply, bool Ran)> Call(ServiceMode mode, string method)
    {
        var sink = new Sink();
        var router = new Router(sink, default, mode);
        bool ran = false;
        router.Register(method, _ => { ran = true; return new { ok = true }; });
        await router.HandleLineAsync("{\"id\":1,\"method\":\"" + method + "\",\"params\":{\"confirmed\":true}}");
        Assert.True(sink.Lines.TryDequeue(out var line));
        return (JsonDocument.Parse(line!).RootElement.Clone(), ran);
    }

    public static TheoryData<string> PrivilegedMethods()
    {
        var d = new TheoryData<string>();
        foreach (var m in MethodPolicy.Privileged) d.Add(m);
        return d;
    }

    [Theory]
    [MemberData(nameof(PrivilegedMethods))]
    public async Task Monitor_nunca_executa_metodo_privilegiado(string method)
    {
        var (reply, ran) = await Call(ServiceMode.Monitor, method);
        Assert.False(ran);
        Assert.Equal("privileged_required", reply.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("sensors.snapshot")]
    [InlineData("settings.set")]
    [InlineData("fix.reject")]
    [InlineData("gpu.ddu.cancel")]
    public async Task Auxiliar_recusa_metodos_que_nao_sao_privilegiados(string method)
    {
        var (reply, ran) = await Call(ServiceMode.Operation, method);
        Assert.False(ran);
        Assert.Equal("not_allowed_here", reply.GetProperty("error").GetProperty("code").GetString());
        var (_, ranMonitor) = await Call(ServiceMode.Monitor, method);
        Assert.True(ranMonitor);
    }

    [Fact]
    public void Modo_full_aceita_tudo_e_parse_rejeita_modo_desconhecido()
    {
        Assert.All(MethodPolicy.Privileged, m => Assert.True(MethodPolicy.IsAllowed(ServiceMode.Full, m)));
        Assert.Equal(ServiceMode.Full, MethodPolicy.Parse([]));
        Assert.Equal(ServiceMode.Monitor, MethodPolicy.Parse(["--mode", "monitor", "--pipe"]));
        Assert.Equal(ServiceMode.Operation, MethodPolicy.Parse(["--mode", "op"]));
        Assert.Throws<ArgumentException>(() => MethodPolicy.Parse(["--mode", "admin"]));
    }

    [Fact]
    public void Todo_metodo_com_consentimento_e_privilegiado()
    {
        foreach (var m in Consent.Methods.Keys) Assert.Contains(m, MethodPolicy.Privileged);
    }

    [Fact]
    public void Todo_metodo_privilegiado_esta_registrado_no_ServiceHost()
    {
        var src = File.ReadAllText(Path.Combine(Root, "service", "Zeno.Service", "ServiceHost.cs"));
        var registered = Regex.Matches(src, "Register\\(\"([a-zA-Z.]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        foreach (var m in MethodPolicy.Privileged) Assert.Contains(m, registered);
    }

    [Fact]
    public void Lista_privilegiada_do_Rust_bate_com_a_do_servico()
    {
        var rs = File.ReadAllText(Path.Combine(Root, "app", "src-tauri", "src", "privilege.rs"));
        var block = Regex.Match(rs, @"PRIVILEGED_METHODS: &\[&str\] = &\[(.*?)\];", RegexOptions.Singleline);
        Assert.True(block.Success, "PRIVILEGED_METHODS não encontrado em privilege.rs");
        var rust = Regex.Matches(block.Groups[1].Value, "\"([a-zA-Z.]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(MethodPolicy.Privileged.OrderBy(x => x), rust.OrderBy(x => x));
    }

    // ------------------------------------------------------------------ auxiliar

    private static string B64(string json) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private const string Pipe = "Zeno.Op.0123456789abcdef0123456789abcdef";

    [Fact]
    public void Auxiliar_aceita_requisicao_privilegiada_valida()
    {
        var json = """{"id":7,"method":"net.dns.set","params":{"provider":"cloudflare","confirmed":true}}""";
        var (req, pipe, pid) = OperationMode.ParseArgs(["--mode", "op", "--request", B64(json), "--out-pipe", Pipe, "--client-pid", "4321"]);
        Assert.Equal("net.dns.set", req.Method);
        Assert.Equal(7, req.Id!.Value.GetInt32());
        Assert.Equal(json, req.Line);
        Assert.Equal(Pipe, pipe);
        Assert.Equal(4321u, pid);
    }

    [Theory]
    [InlineData("""{"id":1,"method":"settings.set","params":{}}""")]
    [InlineData("""{"id":1,"method":"sensors.snapshot"}""")]
    [InlineData("""{"id":1}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""não é json""")]
    public void Auxiliar_recusa_requisicao_invalida_ou_nao_privilegiada(string json) =>
        Assert.Throws<ArgumentException>(() => OperationMode.ParseArgs(["--request", B64(json), "--out-pipe", Pipe, "--client-pid", "1"]));

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("abc")]
    public void Auxiliar_recusa_pid_invalido(string pid) =>
        Assert.Throws<ArgumentException>(() => OperationMode.ParseArgs(["--request", B64("""{"method":"system.restart"}"""), "--out-pipe", Pipe, "--client-pid", pid]));

    [Fact]
    public void Auxiliar_recusa_requisicao_gigante() =>
        Assert.Throws<ArgumentException>(() => OperationMode.ParseArgs(["--request", new string('A', 30_000), "--out-pipe", Pipe, "--client-pid", "1"]));

    [Theory]
    [InlineData("Zeno.Monitor.S-1-5-21-1")]
    [InlineData("Zeno.Op.XYZ")]
    [InlineData("..\\Zeno.Op.0123456789abcdef0123456789abcdef")]
    public async Task Auxiliar_recusa_nome_de_pipe_fora_do_padrao(string name) =>
        await Assert.ThrowsAsync<ArgumentException>(() => PipeHost.OpenOperationOutputAsync(name, 1, TimeSpan.FromMilliseconds(10)));

    // ------------------------------------------------------------------ confirmação nativa

    private static JsonElement P(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Confirmacao_descreve_a_acao_gravada_e_nao_o_texto_da_interface()
    {
        var text = OperationPrompt.Build("fix.approve",
            P("""{"runId":"r1","actionId":"a1","approved":true,"withoutRestorePoint":true}"""),
            (run, act) => run == "r1" && act == "a1" ? ("Reiniciar a pilha de rede\u0007", "Wi-Fi caindo", "critical") : null,
            _ => null);
        Assert.Contains("Reiniciar a pilha de rede", text);
        Assert.DoesNotContain('\u0007', text.ToCharArray());
        Assert.Contains("critical", text);
        Assert.Contains("SEM ponto de restauração", text);
        Assert.Contains("clique em Não", text);
    }

    [Fact]
    public void Confirmacao_de_acao_desconhecida_avisa()
    {
        var text = OperationPrompt.Build("fix.approve", P("""{"runId":"x","actionId":"y"}"""), (_, _) => null, _ => null);
        Assert.Contains("não encontrada", text);
    }

    [Theory]
    [MemberData(nameof(PrivilegedMethods))]
    public void Toda_operacao_privilegiada_tem_texto_de_impacto_proprio(string method) =>
        Assert.NotEqual("Operação de administrador.", OperationPrompt.Impact(method));

    [Fact]
    public void Confirmacao_de_ddu_e_desfazer_mostram_detalhes()
    {
        var ddu = OperationPrompt.Build("gpu.ddu.run", P("""{"vendor":"nvidia","afterwards":"latest","restartNow":true,"createRestorePoint":false}"""), (_, _) => null, _ => null);
        Assert.Contains("NVIDIA", ddu);
        Assert.Contains("Modo Seguro", ddu);
        Assert.Contains("SEM ponto de restauração", ddu);
        var undo = OperationPrompt.Build("actions.undo", P("""{"id":"42"}"""), (_, _) => null, id => id == "42" ? "DNS alterado para Cloudflare" : null);
        Assert.Contains("DNS alterado para Cloudflare", undo);
    }

    // ------------------------------------------------------------------ tarefa e pipe

    private const string Sid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    [Fact]
    public void Xml_da_tarefa_e_valido_so_leitura_e_restrito()
    {
        var xml = MonitorTask.Xml(@"C:\Program Files\Zeno\zeno-service.exe", Sid, @"C:\Program Files\Zeno\resources\PresentMon.exe");
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("HighestAvailable", doc.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal(Sid, doc.Descendants(ns + "LogonTrigger").Single().Element(ns + "UserId")!.Value);
        var args = doc.Descendants(ns + "Arguments").Single().Value;
        Assert.StartsWith("--mode monitor --pipe", args);
        Assert.DoesNotContain("op", args.Split(' ').Take(2).Last());
        var sddl = doc.Descendants(ns + "SecurityDescriptor").Single().Value;
        Assert.StartsWith("D:P", sddl);
        Assert.Contains($"(A;;GRGX;;;{Sid})", sddl);
        Assert.DoesNotContain("WD", sddl); // Everyone
        Assert.DoesNotContain("AU", sddl); // Authenticated Users
    }

    [Theory]
    [InlineData("S-1-1-0")]
    [InlineData("S-1-5-18")]
    [InlineData("S-1-5-21-1-2-3-1001</UserId><x>")]
    [InlineData("")]
    public void Xml_recusa_sid_invalido(string sid) =>
        Assert.Throws<ArgumentException>(() => MonitorTask.Xml(@"C:\Program Files\Zeno\zeno-service.exe", sid, null));

    [Fact]
    public void Desinstalacao_so_remove_tarefas_do_monitor()
    {
        var csv = "\"\\Zeno\\Monitor-" + Sid + "\",\"N/A\",\"Pronto\"\r\n"
                  + "\"\\Zeno\\Monitor-S-1-12-1-111-222-333-444\",\"N/A\",\"Pronto\"\r\n"
                  + "\"\\Zeno\",\"N/A\",\"Pronto\"\r\n"
                  + "\"\\Microsoft\\Windows\\Defrag\\ScheduledDefrag\",\"N/A\",\"Pronto\"\r\n"
                  + "\"\\Zeno\\Monitor-S-1-5-21-1 & del\",\"N/A\",\"Pronto\"\r\n";
        var names = MonitorTask.TaskNames(csv).ToList();
        Assert.Equal(2, names.Count);
        Assert.All(names, n => Assert.StartsWith(@"\Zeno\Monitor-S-1-", n));
    }

    [Fact]
    public void Tarefa_elevada_so_de_pasta_protegida()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.True(MonitorTask.IsProtectedInstallDir(Path.Combine(pf, "Zeno")));
        Assert.False(MonitorTask.IsProtectedInstallDir(Path.Combine(Path.GetTempPath(), "Zeno")));
        Assert.False(MonitorTask.IsProtectedInstallDir(pf + " Evil\\Zeno"));
    }

    [Fact]
    public void Inicio_automatico_migrado_aponta_para_a_interface_minimizada() =>
        Assert.Equal("\"C:\\Program Files\\Zeno\\zeno.exe\" --minimized", MonitorTask.RunCommand(@"C:\Program Files\Zeno"));

    [Fact]
    public void Monitor_so_aceita_o_zeno_exe_da_mesma_pasta()
    {
        var dir = @"C:\Program Files\Zeno";
        Assert.True(PipeHost.IsTrustedUi(@"C:\Program Files\Zeno\zeno.exe", dir));
        Assert.True(PipeHost.IsTrustedUi(@"c:\program files\zeno\ZENO.EXE", dir));
        Assert.False(PipeHost.IsTrustedUi(@"C:\Users\x\AppData\Local\Temp\zeno.exe", dir));
        Assert.False(PipeHost.IsTrustedUi(@"C:\Program Files\Zeno\zeno-service.exe", dir));
        Assert.False(PipeHost.IsTrustedUi(null, dir));
    }
}
