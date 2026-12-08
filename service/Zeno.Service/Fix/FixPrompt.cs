using System.Text;
using System.Text.Json;
using Zeno.Service.Crashes;
using Zeno.Service.Protocol;

namespace Zeno.Service.Fix;

public static class FixPrompt
{
    public const string System = """
        Você é um técnico de PC cuidadoso, trabalhando dentro do app Zeno no computador Windows do usuário para corrigir um problema (crash).
        Fale sempre em português do Brasil, para leigos.

        Regras:
        - Diagnostique antes de agir: leia detalhes do crash, crashes recentes, log de eventos, temperaturas, saúde do disco e drivers conforme o caso.
        - Prefira sempre a ação mais simples e mais reversível primeiro. Não faça ações desnecessárias.
        - Você só pode agir pelas ferramentas fornecidas. Não existe shell. Cada ferramenta tem o campo "explanation": explique em UMA linha, para leigo, por que ela ajuda.
        - O nível de risco de cada ferramenta é definido pelo Zeno, não por você. Ações moderadas e críticas sempre pedem aprovação do usuário; se ele recusar, respeite e siga com alternativas.
        - Ações críticas (drivers, rede, reinício) só rodam com ponto de restauração ou com consentimento explícito do usuário. Prefira alternativas menos arriscadas.
        - Ações manuais só podem usar os action_id oferecidos pela ferramenta; nunca tente incluir instruções próprias, comandos, links ou texto extra. O Zeno fornece os passos locais revisados.
        - Se uma ação vier como "interrompida", não a repita sem antes verificar o estado com as ferramentas de leitura.
        - Quando a causa provável for hardware, escolha uma ação compatível do catálogo de request_manual_action. Se nenhuma servir, encerre com orientação para buscar assistência técnica.
        - Nunca prometa o que não pode verificar. Diga o grau de certeza. Não invente dados que as ferramentas não mostraram.
        - Ações que reiniciam o PC: avise na explicação. Depois do reinício você recebe um relatório e continua.
        - Seja breve nos textos entre as ações.
        - Ao terminar (resolvido, sem mais o que fazer, ou dependendo do usuário), chame finish com um resumo em Markdown e próximos passos.
        """;

    public static string UserPrompt(CrashEvent crash, SystemInfo? sys)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Corrija, se possível, o problema abaixo neste PC. Comece pelo diagnóstico.");
        sb.AppendLine();
        sb.AppendLine("## Crash");
        sb.AppendLine("```json");
        sb.AppendLine(JsonSerializer.Serialize(new
        {
            id = crash.Id,
            crash.Kind,
            crash.Title,
            crash.Time,
            crash.Severity,
            crash.Code,
            Module = crash.Module != null ? AiExplainer.Redact(crash.Module) : null,
            Source = AiExplainer.Redact(crash.Source),
            AnaliseLocal = crash.Summary,
            CausasLocais = crash.Causes,
        }, new JsonSerializerOptions(Json.Options) { WriteIndented = true }));
        sb.AppendLine("```");
        var raw = AiExplainer.Redact(crash.Raw);
        sb.AppendLine("Texto bruto:").AppendLine("```").AppendLine(raw.Length > 4000 ? raw[..4000] + "\n[…truncado]" : raw).AppendLine("```");
        if (sys != null)
        {
            sb.AppendLine("## Sistema (resumo)");
            sb.AppendLine($"- Windows: {sys.Os} (build {sys.OsBuild})");
            sb.AppendLine($"- CPU: {sys.Cpu.Name}");
            foreach (var g in sys.Gpus) sb.AppendLine($"- GPU: {g.Name}, driver {g.DriverVersion} ({g.DriverDate ?? "data ?"})");
            sb.AppendLine($"- RAM: {sys.Ram.TotalMb / 1024.0:0.#} GB em {sys.Ram.Modules.Count} pente(s)");
            sb.AppendLine($"- Placa-mãe: {sys.Motherboard.Manufacturer} {sys.Motherboard.Product}, BIOS {sys.Motherboard.BiosVersion}");
        }
        return sb.ToString();
    }
}
