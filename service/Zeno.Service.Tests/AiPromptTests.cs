using Zeno.Service.Crashes;

namespace Zeno.Service.Tests;

public class AiPromptTests
{
    [Fact]
    public void RedactsUserProfileUserNameAndMachineName()
    {
        var raw = @"Caminho do aplicativo: C:\Users\Fulano Silva\AppData\Local\Game\game.exe; usuário fulano em PC-DO-FULANO; C:\Windows\Minidump\1.dmp; amdkmdag.sys";
        var r = AiExplainer.Redact(raw, "fulano", "PC-DO-FULANO");
        Assert.DoesNotContain("Fulano", r, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Users\<usuário>\AppData\Local\Game\game.exe", r);
        Assert.Contains("<computador>", r);
        Assert.Contains(@"C:\Windows\Minidump\1.dmp", r);
        Assert.Contains("amdkmdag.sys", r);
    }

    [Fact]
    public void PromptDoesNotLeakRawUserPath()
    {
        var crash = new CrashEvent
        {
            Id = "app-1",
            Time = "2026-12-06T10:00:00.000Z",
            Kind = "app_crash",
            Title = "game.exe fechou inesperadamente",
            Severity = "warning",
            Module = "game.dll",
            Source = "EventLog Application/1000",
            Summary = "s",
            Causes = new[] { "c" },
            Solutions = new[] { "x" },
            Raw = $@"C:\Users\{Environment.UserName}\Games\game.exe",
        };
        var prompt = AiExplainer.BuildPrompt(crash, null, null, null);
        Assert.DoesNotContain($@"\Users\{Environment.UserName}\", prompt);
        Assert.Contains(@"C:\Users\<usuário>\Games\game.exe", prompt);
    }

    [Fact]
    public void Prompt_nao_pede_comandos_de_terminal_nem_envia_o_nome_do_computador()
    {
        var crash = new CrashEvent
        {
            Id = "app-2", Time = "2026-12-06T10:00:00.000Z", Kind = "app_crash", Title = "x", Severity = "warning",
            Source = "EventLog", Summary = "s", Causes = new[] { "c" }, Solutions = new[] { "x" },
            Raw = $"Falha em {Environment.MachineName}",
        };
        var prompt = AiExplainer.BuildPrompt(crash, null, null, null);
        Assert.DoesNotContain("comando exato", prompt);
        Assert.Contains("Evite comandos de terminal", prompt);
        if (Environment.MachineName.Length >= 3) Assert.DoesNotContain(Environment.MachineName, prompt, StringComparison.OrdinalIgnoreCase);
    }
}
