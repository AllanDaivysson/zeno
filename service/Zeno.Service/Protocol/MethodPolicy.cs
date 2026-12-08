namespace Zeno.Service.Protocol;

/// <summary>Como o processo do serviço foi iniciado (ver docs/ARQUITETURA-PRIVILEGIOS.md).</summary>
public enum ServiceMode
{
    /// <summary>Legado/administrador: interface elevada, todos os métodos no mesmo processo (stdio).</summary>
    Full,

    /// <summary>
    /// Monitor contínuo (tarefa agendada elevada via named pipe, ou filho sem elevação via stdio). Só leitura e
    /// operações sem risco: qualquer programa da conta consegue falar com o pipe, então nada aqui altera o Windows.
    /// </summary>
    Monitor,

    /// <summary>Auxiliar de UMA operação, aberto pela interface com UAC e confirmado numa janela nativa.</summary>
    Operation,
}

/// <summary>
/// Quais métodos alteram o Windows e por isso só rodam no auxiliar elevado (UAC + confirmação nativa).
/// Espelhado em <c>app/src-tauri/src/privilege.rs</c> (PRIVILEGED_METHODS); um teste confere que as listas batem.
/// </summary>
public static class MethodPolicy
{
    public static readonly IReadOnlySet<string> Privileged = new HashSet<string>(StringComparer.Ordinal)
    {
        "drivers.install",
        "gpu.installVersion",
        "gpu.ddu.prepare",
        "gpu.ddu.run",
        "system.restart",
        "health.memtest.schedule",
        "gamemode.apply",
        "gamemode.revert",
        "startup.setEnabled",
        "net.dns.set",
        "actions.undo",
        "fix.approve",
        "app.installMonitor",
    };

    public static bool IsAllowed(ServiceMode mode, string method) => mode switch
    {
        ServiceMode.Full => true,
        ServiceMode.Monitor => !Privileged.Contains(method),
        ServiceMode.Operation => Privileged.Contains(method),
        _ => false,
    };

    public static ServiceMode Parse(string[] args)
    {
        int i = Array.IndexOf(args, "--mode");
        if (i < 0 || i + 1 >= args.Length) return ServiceMode.Full;
        return args[i + 1] switch
        {
            "monitor" => ServiceMode.Monitor,
            "op" => ServiceMode.Operation,
            "full" => ServiceMode.Full,
            _ => throw new ArgumentException("Modo desconhecido: " + args[i + 1]),
        };
    }
}
