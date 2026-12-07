using System.Globalization;

namespace Zeno.Service.Crashes;

/// <summary>Explicação local (pt-BR) de um tipo de falha.</summary>
public sealed record KbEntry(string Name, string ShortTitle, string Summary, IReadOnlyList<string> Causes, IReadOnlyList<string> Solutions);

/// <summary>
/// Base de conhecimento local em pt-BR: códigos de bugcheck (tela azul) e regras para Kernel-Power 41,
/// desligamento inesperado, TDR (4101), WHEA, LiveKernelEvent e falhas/travamentos de aplicativos.
/// </summary>
public static class KnowledgeBase
{
    // ---------------------------------------------------------------- passos reutilizados
    private const string SUpdateGpu = "Atualize o driver de vídeo pela aba Drivers do Zeno ou pelo software do fabricante (AMD Software: Adrenalin Edition, NVIDIA App ou Intel Driver & Support Assistant).";
    private const string SCleanGpu = "Se o problema começou após atualizar o driver de vídeo, faça uma instalação limpa (DDU no Modo de Segurança) e instale a versão estável mais recente.";
    private const string SUpdateDrivers = "Atualize os drivers (chipset, rede, armazenamento e vídeo) pela aba Drivers do Zeno.";
    private const string SWindowsUpdate = "Instale todas as atualizações pendentes do Windows Update e reinicie.";
    private const string SMemTest = "Teste a memória RAM: execute \"Diagnóstico de Memória do Windows\" (mdsched.exe) ou o MemTest86 por pelo menos 4 passagens.";
    private const string SXmp = "Se o XMP/DOCP (perfil de memória) estiver ativo, desative-o temporariamente na BIOS para testar a estabilidade.";
    private const string SNoOc = "Remova qualquer overclock/undervolt (CPU, GPU e memória), inclusive os aplicados pelo MSI Afterburner, Ryzen Master ou pela BIOS, e teste em configurações padrão.";
    private const string SSfc = "Abra o Prompt de Comando como administrador e execute \"sfc /scannow\" e depois \"DISM /Online /Cleanup-Image /RestoreHealth\".";
    private const string SChkdsk = "Verifique o disco: execute \"chkdsk C: /scan\" como administrador e confira a saúde SMART do SSD/HD (ex.: CrystalDiskInfo).";
    private const string STemps = "Acompanhe as temperaturas no Painel do Zeno: CPU acima de 90 °C ou GPU acima de 85 °C sob carga indica refrigeração insuficiente (limpe poeira, verifique ventoinhas e pasta térmica).";
    private const string SPsu = "Verifique a fonte de alimentação: potência suficiente para a GPU, cabos PCIe bem encaixados (sem adaptadores/divisores) e, se possível, teste com outra fonte.";
    private const string SBios = "Atualize a BIOS/UEFI da placa-mãe para a versão mais recente do fabricante.";
    private const string SUninstallRecent = "Desinstale programas ou drivers instalados pouco antes de os erros começarem (antivírus de terceiros, softwares de RGB/monitoramento, VPNs, anti-cheat).";
    private const string SRestorePoint = "Se nada resolver, use a Restauração do Sistema para voltar a um ponto anterior ao início dos erros.";
    private const string SDumpAnalysis = "Para identificar o driver exato, abra o minidump (C:\\Windows\\Minidump) no WinDbg com \"!analyze -v\" ou use o botão \"Explicar com IA\".";
    private const string SPowerPlan = "No Painel de Controle > Opções de Energia, desative a \"Inicialização Rápida\" e, no plano ativo, configure \"Gerenciamento de Energia do Estado de Link\" do PCI Express como Desativado.";
    private const string SReseat = "Desligue o PC da tomada e reencaixe os pentes de memória, a placa de vídeo e os cabos de energia.";

    private static KbEntry E(string name, string shortTitle, string summary, IReadOnlyList<string> causes, IReadOnlyList<string> solutions) =>
        new(name, shortTitle, summary, causes, solutions);

    private static readonly Dictionary<uint, KbEntry> BugChecks = new()
    {
        [0x0A] = E("IRQL_NOT_LESS_OR_EQUAL", "Acesso inválido à memória por um driver",
            "Um driver (ou o próprio Windows) tentou acessar um endereço de memória num nível de prioridade em que isso não é permitido. Quase sempre é um driver com defeito; às vezes é memória RAM instável.",
            new[] { "Driver com bug ou incompatível (rede, Wi-Fi, vídeo, antivírus são os mais comuns)", "Memória RAM com defeito ou instável (XMP/overclock)", "Arquivos de sistema corrompidos" },
            new[] { SUpdateDrivers, SUninstallRecent, SXmp, SMemTest, SSfc, SDumpAnalysis }),

        [0x1A] = E("MEMORY_MANAGEMENT", "Erro no gerenciamento de memória",
            "O Windows detectou uma inconsistência grave no gerenciamento da memória. Na maioria dos casos é RAM instável/defeituosa ou um driver corrompendo memória.",
            new[] { "Memória RAM defeituosa ou instável (XMP, overclock, pentes misturados)", "Driver corrompendo a memória", "Arquivo de paginação ou disco com erros" },
            new[] { SMemTest, SXmp, SReseat, SUpdateDrivers, SChkdsk, SSfc }),

        [0x1E] = E("KMODE_EXCEPTION_NOT_HANDLED", "Exceção não tratada em modo kernel",
            "Um componente do kernel (normalmente um driver) gerou um erro que ninguém tratou, e o Windows parou para evitar danos.",
            new[] { "Driver defeituoso ou incompatível", "Memória RAM instável", "Overclock instável" },
            new[] { SUpdateDrivers, SUninstallRecent, SNoOc, SMemTest, SDumpAnalysis }),

        [0x19] = E("BAD_POOL_HEADER", "Memória do kernel corrompida (pool)",
            "Uma área de memória do kernel (pool) foi encontrada corrompida. Geralmente um driver escreveu onde não devia.",
            new[] { "Driver corrompendo memória (antivírus, rede, armazenamento)", "Memória RAM defeituosa", "Disco com erros" },
            new[] { SUpdateDrivers, SUninstallRecent, SMemTest, SChkdsk, SSfc }),

        [0x3B] = E("SYSTEM_SERVICE_EXCEPTION", "Exceção em serviço do sistema",
            "Ocorreu um erro ao executar uma rotina do sistema chamada por um programa. Costuma envolver drivers de vídeo, antivírus ou softwares que se integram ao kernel.",
            new[] { "Driver de vídeo com problema", "Antivírus/anti-cheat ou software de monitoramento incompatível", "Arquivos de sistema corrompidos", "Memória RAM instável" },
            new[] { SUpdateGpu, SUninstallRecent, SSfc, SWindowsUpdate, SMemTest }),

        [0x50] = E("PAGE_FAULT_IN_NONPAGED_AREA", "Acesso a memória inexistente",
            "O sistema tentou ler uma área de memória que deveria estar sempre disponível, mas não estava. Causado por driver defeituoso, RAM com problema ou disco com erros.",
            new[] { "Memória RAM defeituosa", "Driver com bug (antivírus, vídeo, armazenamento)", "Disco/SSD com setores ruins", "Arquivos de sistema corrompidos" },
            new[] { SMemTest, SUpdateDrivers, SChkdsk, SSfc, SUninstallRecent }),

        [0x7E] = E("SYSTEM_THREAD_EXCEPTION_NOT_HANDLED", "Exceção não tratada em thread do sistema",
            "Uma thread do sistema (normalmente de um driver) gerou um erro não tratado. O driver culpado costuma aparecer no minidump.",
            new[] { "Driver incompatível ou desatualizado (vídeo é o mais comum)", "Atualização recente do Windows/driver com problema", "BIOS desatualizada" },
            new[] { SUpdateGpu, SUpdateDrivers, SBios, SDumpAnalysis, SRestorePoint }),

        [0x7F] = E("UNEXPECTED_KERNEL_MODE_TRAP", "Armadilha inesperada do processador",
            "O processador gerou uma exceção que o kernel não conseguiu tratar. É fortemente associado a hardware instável: overclock, RAM ou superaquecimento.",
            new[] { "Overclock/undervolt instável", "Memória RAM defeituosa", "Superaquecimento da CPU", "Driver com bug (menos comum)" },
            new[] { SNoOc, STemps, SMemTest, SUpdateDrivers, SBios }),

        [0x8E] = E("KERNEL_MODE_EXCEPTION_NOT_HANDLED", "Exceção não tratada em modo kernel",
            "Um driver ou componente do kernel causou uma exceção não tratada. Memória RAM instável também é uma causa frequente.",
            new[] { "Memória RAM defeituosa ou instável", "Driver incompatível", "Overclock instável" },
            new[] { SMemTest, SXmp, SUpdateDrivers, SNoOc, SDumpAnalysis }),

        [0x9F] = E("DRIVER_POWER_STATE_FAILURE", "Driver travou ao mudar de estado de energia",
            "Um driver não respondeu a tempo quando o PC entrou ou saiu de suspensão/hibernação ou mudou o estado de energia de um dispositivo.",
            new[] { "Driver de rede, Wi-Fi, USB ou vídeo que não lida bem com suspensão", "Inicialização Rápida do Windows", "BIOS/chipset desatualizados" },
            new[] { SUpdateDrivers, SPowerPlan, SBios, "No Gerenciador de Dispositivos, nas propriedades do adaptador de rede, desmarque \"O computador pode desligar o dispositivo para economizar energia\".", SDumpAnalysis }),

        [0xA0] = E("INTERNAL_POWER_ERROR", "Erro interno de gerenciamento de energia",
            "O gerenciador de energia do Windows encontrou um erro fatal, geralmente ao hibernar ou suspender.",
            new[] { "Arquivo de hibernação corrompido ou sem espaço", "Driver/BIOS com suporte de energia defeituoso" },
            new[] { "Recrie o arquivo de hibernação: \"powercfg /h off\" e depois \"powercfg /h on\" (Prompt como administrador).", SPowerPlan, SUpdateDrivers, SBios }),

        [0xBE] = E("ATTEMPTED_WRITE_TO_READONLY_MEMORY", "Tentativa de escrever em memória somente leitura",
            "Um driver tentou gravar numa área de memória protegida contra escrita.",
            new[] { "Driver com bug ou incompatível", "Memória RAM defeituosa" },
            new[] { SUpdateDrivers, SUninstallRecent, SMemTest, SDumpAnalysis }),

        [0xC2] = E("BAD_POOL_CALLER", "Uso incorreto da memória do kernel",
            "Um driver fez uma operação inválida de alocação/liberação de memória do kernel.",
            new[] { "Driver com bug (antivírus, VPN, rede, periféricos)", "Software de segurança de terceiros", "Memória RAM defeituosa (menos comum)" },
            new[] { SUninstallRecent, SUpdateDrivers, SDumpAnalysis, SMemTest }),

        [0xC5] = E("DRIVER_CORRUPTED_EXPOOL", "Driver corrompeu a memória do sistema",
            "Um driver corrompeu a área de memória do sistema (pool).",
            new[] { "Driver com bug", "Memória RAM defeituosa" },
            new[] { SUpdateDrivers, SUninstallRecent, SMemTest, SDumpAnalysis }),

        [0xD1] = E("DRIVER_IRQL_NOT_LESS_OR_EQUAL", "Driver acessou memória indevida",
            "Um driver acessou memória paginável num momento em que isso é proibido. É praticamente sempre um driver defeituoso — frequentemente de rede, Wi-Fi ou vídeo.",
            new[] { "Driver de rede/Wi-Fi/vídeo com bug ou desatualizado", "Software de VPN, firewall ou antivírus", "Memória RAM instável (menos comum)" },
            new[] { SUpdateDrivers, SUninstallRecent, SDumpAnalysis, SMemTest }),

        [0xEF] = E("CRITICAL_PROCESS_DIED", "Um processo essencial do Windows parou",
            "Um processo crítico do sistema (como csrss, wininit ou smss) terminou inesperadamente, e o Windows precisou parar.",
            new[] { "Arquivos de sistema corrompidos", "SSD/HD com falhas", "Driver de armazenamento com problema", "Malware ou antivírus interferindo" },
            new[] { SSfc, SChkdsk, SUpdateDrivers, SWindowsUpdate, SRestorePoint }),

        [0xFC] = E("ATTEMPTED_EXECUTE_OF_NOEXECUTE_MEMORY", "Tentativa de executar memória protegida",
            "Um driver tentou executar código numa área de memória marcada como não executável.",
            new[] { "Driver com bug ou malicioso", "Memória RAM defeituosa" },
            new[] { SUpdateDrivers, SUninstallRecent, SMemTest, SDumpAnalysis }),

        [0x101] = E("CLOCK_WATCHDOG_TIMEOUT", "Um núcleo da CPU parou de responder",
            "Um dos núcleos do processador deixou de responder às interrupções do relógio do sistema. É um sinal clássico de instabilidade de CPU: overclock, undervolt, temperatura ou BIOS.",
            new[] { "Overclock/undervolt instável da CPU", "Superaquecimento", "BIOS desatualizada (microcódigo)", "Fonte ou VRM da placa-mãe insuficientes", "Processador com defeito (raro)" },
            new[] { SNoOc, STemps, SBios, SPsu, "Se persistir com tudo em padrão, teste a CPU com OCCT/Prime95 e contate a garantia." }),

        [0x109] = E("CRITICAL_STRUCTURE_CORRUPTION", "Estrutura crítica do kernel corrompida",
            "O Windows detectou que uma estrutura crítica do kernel foi alterada — por driver defeituoso, software que modifica o kernel ou RAM defeituosa.",
            new[] { "Driver ou software que modifica o kernel (cheats, ferramentas de tuning antigas)", "Memória RAM defeituosa" },
            new[] { SUninstallRecent, SMemTest, SUpdateDrivers, SSfc }),

        [0x113] = E("VIDEO_DXGKRNL_FATAL_ERROR", "Erro fatal no subsistema gráfico",
            "O subsistema de vídeo do Windows (DirectX) encontrou um erro irrecuperável.",
            new[] { "Driver de vídeo com problema", "GPU instável (overclock, temperatura)" },
            new[] { SUpdateGpu, SCleanGpu, SNoOc, STemps }),

        [0x116] = E("VIDEO_TDR_FAILURE", "Placa de vídeo parou de responder",
            "A GPU travou e o Windows não conseguiu reiniciar o driver de vídeo a tempo (falha de TDR). Normalmente é driver de vídeo, overclock da GPU, temperatura ou energia insuficiente para a placa.",
            new[] { "Driver de vídeo com bug ou corrompido", "Overclock/undervolt da GPU instável", "GPU superaquecendo", "Fonte insuficiente ou cabo PCIe mal conectado", "Placa de vídeo com defeito" },
            new[] { SUpdateGpu, SCleanGpu, SNoOc, STemps, SPsu, "Teste a GPU em outro slot PCIe ou outro PC, se possível." }),

        [0x117] = E("VIDEO_TDR_TIMEOUT_DETECTED", "Driver de vídeo deixou de responder",
            "A placa de vídeo não respondeu dentro do tempo limite e o Windows reiniciou o driver de vídeo. Se acontece com frequência, a GPU ou o driver estão instáveis.",
            new[] { "Driver de vídeo com problema", "Overclock da GPU", "Temperatura alta na GPU", "Fonte insuficiente" },
            new[] { SUpdateGpu, SCleanGpu, SNoOc, STemps, SPsu }),

        [0x119] = E("VIDEO_SCHEDULER_INTERNAL_ERROR", "Erro no agendador de vídeo",
            "O agendador de tarefas da GPU detectou uma violação fatal.",
            new[] { "Driver de vídeo com problema", "GPU instável" },
            new[] { SUpdateGpu, SCleanGpu, SNoOc, SWindowsUpdate }),

        [0x124] = E("WHEA_UNCORRECTABLE_ERROR", "Erro de hardware não corrigível",
            "O próprio hardware reportou um erro fatal (Windows Hardware Error Architecture). Indica problema físico ou instabilidade elétrica: CPU, memória, placa-mãe, fonte — muito comum com overclock/undervolt.",
            new[] { "Overclock/undervolt instável (CPU, RAM ou GPU)", "Tensão insuficiente ou fonte de má qualidade", "Superaquecimento", "BIOS desatualizada", "Componente com defeito (CPU, RAM, placa-mãe)" },
            new[] { SNoOc, SXmp, STemps, SBios, SPsu, SMemTest }),

        [0x133] = E("DPC_WATCHDOG_VIOLATION", "Driver demorou demais para responder",
            "Um driver ficou tempo demais executando uma rotina de alta prioridade (DPC) e o Windows interrompeu tudo. Comum com drivers de armazenamento (SATA/NVMe), rede e firmware de SSD desatualizado.",
            new[] { "Driver de armazenamento (SATA AHCI/NVMe) ou firmware de SSD desatualizado", "Driver de rede ou vídeo com problema", "Dispositivo USB com defeito" },
            new[] { SUpdateDrivers, "Atualize o firmware do SSD pela ferramenta do fabricante (Samsung Magician, WD Dashboard, Crucial Storage Executive etc.).", SBios, "Desconecte periféricos USB não essenciais e teste.", SDumpAnalysis }),

        [0x139] = E("KERNEL_SECURITY_CHECK_FAILURE", "Verificação de segurança do kernel falhou",
            "O kernel detectou corrupção numa estrutura de dados crítica. Geralmente causado por driver incompatível ou memória RAM instável.",
            new[] { "Driver incompatível ou desatualizado", "Memória RAM instável", "Arquivos de sistema corrompidos" },
            new[] { SUpdateDrivers, SMemTest, SSfc, SUninstallRecent }),

        [0x154] = E("UNEXPECTED_STORE_EXCEPTION", "Erro inesperado no armazenamento de memória",
            "O componente que gerencia a memória comprimida/armazenamento falhou — geralmente por problema no SSD/HD ou no driver de armazenamento.",
            new[] { "SSD/HD com falhas ou firmware desatualizado", "Driver de armazenamento com problema", "Antivírus de terceiros", "Memória RAM instável" },
            new[] { SChkdsk, "Atualize o firmware do SSD pela ferramenta do fabricante.", SUpdateDrivers, SUninstallRecent, SMemTest }),

        [0x7A] = E("KERNEL_DATA_INPAGE_ERROR", "Falha ao ler dados do disco para a memória",
            "O Windows não conseguiu carregar da unidade de armazenamento uma página de memória do kernel. Indica problema no disco, no cabo ou no controlador.",
            new[] { "SSD/HD com setores ruins ou falhando", "Cabo SATA solto ou defeituoso", "Driver de armazenamento", "Memória RAM defeituosa" },
            new[] { SChkdsk, "Troque o cabo SATA ou a porta usada pelo disco.", SUpdateDrivers, SMemTest }),

        [0x24] = E("NTFS_FILE_SYSTEM", "Erro no sistema de arquivos NTFS",
            "O driver do sistema de arquivos NTFS encontrou um erro, normalmente por corrupção no disco.",
            new[] { "Disco com erros ou falhando", "Desligamentos inesperados corromperam o sistema de arquivos" },
            new[] { SChkdsk, SSfc, "Faça backup dos seus arquivos importantes o quanto antes." }),
    };

    static KnowledgeBase()
    {
        // Variantes "_M" (0x1000xxxx) têm o mesmo significado do código base.
        var m7e = BugChecks[0x7E];
        BugChecks[0x1000007E] = m7e with { Name = "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED_M" };
        var m8e = BugChecks[0x8E];
        BugChecks[0x1000008E] = m8e with { Name = "KERNEL_MODE_EXCEPTION_NOT_HANDLED_M" };
        BugChecks[0x1000000A] = BugChecks[0x0A] with { Name = "IRQL_NOT_LESS_OR_EQUAL_M" };
        BugChecks[0x100000D1] = BugChecks[0xD1] with { Name = "DRIVER_IRQL_NOT_LESS_OR_EQUAL_M" };
        BugChecks[0x1000001E] = BugChecks[0x1E] with { Name = "KMODE_EXCEPTION_NOT_HANDLED_M" };
        BugChecks[0x10000050] = BugChecks[0x50] with { Name = "PAGE_FAULT_IN_NONPAGED_AREA_M" };
    }

    public static IReadOnlyCollection<uint> KnownBugCheckCodes => BugChecks.Keys;

    public static string FormatCode(uint code) => "0x" + code.ToString("X8", CultureInfo.InvariantCulture);

    public static bool TryParseCode(string? s, out uint code)
    {
        code = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code);
    }

    public static KbEntry ForBugCheck(uint code)
    {
        if (BugChecks.TryGetValue(code, out var e)) return e;
        return new KbEntry($"BUGCHECK {FormatCode(code)}", "Erro crítico do Windows",
            $"O Windows parou com o código {FormatCode(code)} para evitar danos ao sistema. Esse código não está na base local do Zeno; use \"Explicar com IA\" para uma análise específica.",
            new[] { "Driver com problema", "Instabilidade de hardware (RAM, overclock, temperatura)", "Arquivos de sistema corrompidos" },
            new[] { SUpdateDrivers, SWindowsUpdate, SNoOc, SMemTest, SSfc, SDumpAnalysis });
    }

    /// <summary>Kernel-Power 41 sem bugcheck: o PC perdeu energia ou foi desligado à força.</summary>
    public static readonly KbEntry KernelPowerNoBugcheck = E("KERNEL_POWER_41", "Desligamento inesperado (perda de energia)",
        "O computador desligou ou reiniciou sem passar pelo processo normal e sem gerar tela azul. Isso acontece quando a energia é cortada de repente: queda de luz, botão de energia pressionado, fonte desarmando por sobrecarga ou proteção térmica.",
        new[] { "Fonte de alimentação insuficiente ou com defeito (desarma sob carga, ex.: em jogos)", "Superaquecimento da CPU/GPU acionando a proteção térmica", "Queda de energia, régua/filtro de linha ou tomada com mau contato", "Overclock/undervolt instável travando o sistema", "Desligamento forçado pelo botão de energia" },
        new[] { "Se aconteceu durante jogos ou carga pesada, suspeite primeiro da fonte e da temperatura.", STemps, SPsu, "Ligue o PC direto na tomada (sem régua) ou use um nobreak para descartar problemas na rede elétrica.", SNoOc, SBios });

    /// <summary>EventLog 6008 isolado.</summary>
    public static readonly KbEntry UnexpectedShutdown = E("EVENTLOG_6008", "Desligamento inesperado",
        "O Windows registrou que o desligamento anterior não foi normal: o sistema parou sem encerrar corretamente.",
        new[] { "Perda de energia ou desligamento forçado", "Travamento total seguido de reinício manual", "Fonte ou temperatura (se ocorreu sob carga)" },
        new[] { STemps, SPsu, SNoOc, "Verifique se há outros eventos (tela azul, reset de driver) no mesmo horário nesta lista." });

    /// <summary>Display 4101 — TDR: o driver de vídeo parou de responder e foi recuperado.</summary>
    public static readonly KbEntry Tdr = E("DISPLAY_4101", "Driver de vídeo parou e foi recuperado",
        "A placa de vídeo deixou de responder por alguns segundos e o Windows reiniciou o driver de vídeo (TDR). Normalmente a tela pisca ou fica preta e o jogo pode travar ou fechar.",
        new[] { "Driver de vídeo com bug ou corrompido", "Overclock/undervolt da GPU instável", "GPU superaquecendo", "Fonte insuficiente ou cabo PCIe mal conectado", "Jogo/aplicativo exigindo além do limite (raro)" },
        new[] { SUpdateGpu, SCleanGpu, SNoOc, STemps, SPsu });

    public static KbEntry Whea(int eventId)
    {
        bool fatal = eventId == 18;
        return E($"WHEA_{eventId}", fatal ? "Erro de hardware fatal" : "Erro de hardware corrigido",
            fatal
                ? "O hardware reportou um erro fatal (WHEA) — normalmente acompanhado de tela azul 0x124. Aponta para instabilidade elétrica ou componente com defeito."
                : "O hardware detectou e corrigiu um erro (WHEA). Um evento isolado não é grave, mas repetições indicam instabilidade (overclock, tensão, PCIe ou memória).",
            new[] { "Overclock/undervolt instável (CPU, RAM ou GPU)", "Tensão insuficiente ou fonte de má qualidade", "Problema de link PCIe (GPU/SSD NVMe mal encaixados, risers)", "BIOS desatualizada", "Componente com defeito" },
            new[] { SNoOc, SXmp, SBios, SReseat, SPsu, STemps });
    }

    /// <summary>LiveKernelEvent (WER): o kernel gerou um dump "ao vivo" sem tela azul.</summary>
    public static KbEntry LiveKernel(string code)
    {
        var c = code.Trim().TrimStart('0').ToLowerInvariant();
        return c switch
        {
            "141" => E("LIVE_KERNEL_141", "Travamento da GPU recuperado (LiveKernelEvent 141)",
                "O motor da placa de vídeo travou (VIDEO_ENGINE_TIMEOUT_DETECTED) e o Windows o reiniciou sem tela azul. A tela pode ter ficado preta ou o jogo fechado.",
                Tdr.Causes, Tdr.Solutions),
            "117" => E("LIVE_KERNEL_117", "Driver de vídeo reiniciado (LiveKernelEvent 117)",
                "A placa de vídeo não respondeu a tempo (VIDEO_TDR_TIMEOUT_DETECTED) e o driver foi reiniciado.",
                Tdr.Causes, Tdr.Solutions),
            "1a8" => E("LIVE_KERNEL_1A8", "Falha ao iniciar a GPU após suspensão (LiveKernelEvent 1A8)",
                "A placa de vídeo demorou a reinicializar ao sair da suspensão/ligar o monitor.",
                new[] { "Driver de vídeo", "Monitor/cabo com problema de sincronização", "Gerenciamento de energia PCIe" },
                new[] { SUpdateGpu, SPowerPlan, "Teste outro cabo/porta de vídeo." }),
            "144" => E("LIVE_KERNEL_144", "Erro no controlador USB 3 (LiveKernelEvent 144)",
                "O controlador USB 3 encontrou um erro e foi recuperado. Pode causar desconexão de periféricos.",
                new[] { "Driver de chipset/USB desatualizado", "Dispositivo USB ou hub com defeito", "Economia de energia USB" },
                new[] { SUpdateDrivers, "Desconecte hubs e dispositivos USB e reconecte um por vez.", "Em Opções de Energia, desative a \"Suspensão seletiva de USB\"." }),
            "193" => E("LIVE_KERNEL_193", "Diagnóstico do subsistema gráfico (LiveKernelEvent 193)",
                "O kernel gráfico gerou um diagnóstico após um problema com o driver de vídeo.",
                Tdr.Causes, Tdr.Solutions),
            _ => E($"LIVE_KERNEL_{code.ToUpperInvariant()}", $"Evento de kernel recuperado ({code.ToUpperInvariant()})",
                $"O Windows registrou um problema grave em um componente do kernel (código {code.ToUpperInvariant()}) e conseguiu se recuperar sem tela azul.",
                new[] { "Driver com problema", "Instabilidade de hardware" },
                new[] { SUpdateDrivers, SWindowsUpdate, SDumpAnalysis }),
        };
    }

    /// <summary>Retorna true se o LiveKernelEvent indica reset da GPU.</summary>
    public static bool IsGpuLiveKernel(string code)
    {
        var c = code.Trim().TrimStart('0').ToLowerInvariant();
        return c is "141" or "117" or "193" or "1a8" or "116" or "113";
    }

    private static readonly string[] GpuDriverModules =
    {
        // AMD
        "amdkmdag.sys", "atikmdag.sys", "atikmpag.sys", "amdxx64.dll", "amdxc64.dll", "atiumd64.dll", "atidxx64.dll", "atiumdag.dll",
        "amdvlk64.dll", "atio6axx.dll", "amdihk64.dll", "amdenc64.dll",
        // NVIDIA
        "nvlddmkm.sys", "nvwgf2umx.dll", "nvd3dumx.dll", "nvoglv64.dll", "nvgpucomp64.dll", "nvuddi64.dll", "nvcuda64.dll", "nvapi64.dll",
        "nvwgf2um.dll", "nvldumdx.dll",
        // Intel
        "igdkmd64.sys", "igdkmdn64.sys", "igdumdim64.dll", "igd10iumd64.dll", "igd12umd64.dll", "igc64.dll", "igxelpicd64.dll", "igvk64.dll",
        // Componentes gráficos do Windows frequentemente culpados por drivers
        "dxgkrnl.sys", "dxgmms2.sys",
    };

    public static bool IsGpuDriverModule(string? module) =>
        !string.IsNullOrEmpty(module) && GpuDriverModules.Contains(module.Trim(), StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<uint, string> ExceptionCodes = new()
    {
        [0xC0000005] = "violação de acesso (o programa tentou usar memória inválida)",
        [0xC0000409] = "estouro de buffer na pilha / término rápido por erro interno",
        [0xC0000374] = "corrupção do heap (memória do programa corrompida)",
        [0xC00000FD] = "estouro de pilha",
        [0xC000001D] = "instrução inválida para o processador",
        [0xC0000096] = "instrução privilegiada",
        [0x80000003] = "ponto de parada (breakpoint) — o programa se encerrou por uma verificação interna",
        [0xE0434352] = "exceção .NET não tratada",
        [0xE06D7363] = "exceção C++ não tratada",
        [0xC0000142] = "falha ao inicializar a DLL",
        [0xC0000417] = "parâmetro inválido em função da biblioteca C",
        [0xC0000602] = "término imediato solicitado pelo próprio programa",
        [0xC0000135] = "DLL necessária não encontrada",
    };

    public static string? DescribeException(string? code)
    {
        if (!TryParseCode(code, out var c)) return null;
        return ExceptionCodes.TryGetValue(c, out var d) ? d : null;
    }

    /// <summary>Application Error 1000.</summary>
    public static KbEntry AppCrash(string app, string? module, string? exceptionCode)
    {
        var exDesc = DescribeException(exceptionCode);
        bool gpu = IsGpuDriverModule(module);
        bool selfModule = !string.IsNullOrEmpty(module) && string.Equals(module, app, StringComparison.OrdinalIgnoreCase);
        bool systemModule = !string.IsNullOrEmpty(module) && (module.Equals("ntdll.dll", StringComparison.OrdinalIgnoreCase)
                                                             || module.Equals("kernelbase.dll", StringComparison.OrdinalIgnoreCase)
                                                             || module.Equals("ucrtbase.dll", StringComparison.OrdinalIgnoreCase)
                                                             || module.StartsWith("vcruntime", StringComparison.OrdinalIgnoreCase)
                                                             || module.StartsWith("msvcp", StringComparison.OrdinalIgnoreCase));

        var summary = $"O aplicativo {app} fechou inesperadamente";
        if (!string.IsNullOrEmpty(module)) summary += $"; o erro ocorreu no módulo {module}";
        if (exDesc != null) summary += $" ({exDesc})";
        summary += ".";

        var causes = new List<string>();
        var sol = new List<string>();
        if (gpu)
        {
            summary += " Esse módulo pertence ao driver de vídeo, então o problema provavelmente está no driver ou na estabilidade da GPU.";
            causes.Add("Driver de vídeo com bug, desatualizado ou corrompido");
            causes.Add("Overclock/undervolt da GPU instável ou temperatura alta");
            sol.Add(SUpdateGpu);
            sol.Add(SCleanGpu);
            sol.Add(SNoOc);
            sol.Add(STemps);
        }
        else if (selfModule)
        {
            causes.Add("Bug no próprio aplicativo");
            causes.Add("Arquivos do aplicativo/jogo corrompidos");
            causes.Add("Mods, plugins ou configurações incompatíveis");
            sol.Add($"Atualize o {app} para a versão mais recente.");
            sol.Add("Se for um jogo, verifique a integridade dos arquivos na loja (Steam, Epic, Xbox etc.).");
            sol.Add("Remova mods/plugins e restaure as configurações padrão do aplicativo.");
        }
        else if (systemModule)
        {
            causes.Add("Erro interno do aplicativo detectado por uma biblioteca do sistema");
            causes.Add("Bibliotecas Visual C++ ou .NET corrompidas/desatualizadas");
            causes.Add("Memória RAM instável (se vários programas diferentes falham)");
            sol.Add($"Atualize ou reinstale o {app}.");
            sol.Add("Reinstale os pacotes \"Microsoft Visual C++ Redistributable\" (x64 e x86) mais recentes.");
            sol.Add(SSfc);
            sol.Add("Se vários programas diferentes estão falhando, teste a memória RAM (mdsched.exe) e desative o XMP para testar.");
        }
        else
        {
            causes.Add(string.IsNullOrEmpty(module) ? "Erro interno do aplicativo" : $"Componente {module} com problema (pode ser de um plugin, overlay ou software de terceiros)");
            causes.Add("Overlays e injetores (Discord, RivaTuner, gravação, anti-cheat) conflitando");
            causes.Add("Arquivos do aplicativo corrompidos");
            sol.Add($"Atualize ou reinstale o {app}.");
            if (!string.IsNullOrEmpty(module)) sol.Add($"Pesquise de qual programa é o módulo {module} e atualize ou desinstale esse programa.");
            sol.Add("Desative overlays (Discord, Steam, Xbox Game Bar, RivaTuner) e teste novamente.");
            sol.Add(SSfc);
        }
        return new KbEntry("APP_CRASH", $"{app} fechou inesperadamente", summary, causes, sol);
    }

    /// <summary>Application Hang 1002.</summary>
    public static KbEntry AppHang(string app) => new("APP_HANG", $"{app} parou de responder",
        $"O aplicativo {app} parou de responder e foi fechado (pelo usuário ou pelo Windows).",
        new[] { "Aplicativo esperando disco, rede ou outro processo", "Bug no aplicativo", "Disco lento ou com erros", "Pouca memória livre" },
        new[] { $"Atualize o {app}.", "Verifique no Painel do Zeno se a RAM ou o disco estavam no limite.", SChkdsk, "Desative extensões/plugins do aplicativo e teste novamente." });
}
