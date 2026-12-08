using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using Zeno.Service.Data;
using Zeno.Service.Protocol;

namespace Zeno.Service.Crashes;

/// <summary>
/// Explicação de crashes com a API Claude (SDK oficial "Anthropic" para C#).
/// Usa o endpoint beta para habilitar o fallback de recusa do lado do servidor (Fallbacks = "default").
/// </summary>
public sealed partial class AiExplainer
{
    public const string Model = "claude-opus-5-5";
    private const string FallbackBeta = "server-side-fallback-2026-07-01";

    private readonly SettingsStore _settings;

    public AiExplainer(SettingsStore settings)
    {
        _settings = settings;
    }

    // Segmento logo após X:\Users\ (ou equivalentes): o nome da pasta do perfil do usuário.
    [GeneratedRegex(@"(?<=[A-Za-z]:\\(?:Users|Usuários|Documents and Settings)\\)[^\\/:*?""<>|\r\n]+", RegexOptions.IgnoreCase)]
    private static partial Regex UserProfileRegex();

    /// <summary>
    /// Remove do texto enviado à API dados pessoais desnecessários para o diagnóstico: o nome do usuário do Windows
    /// (em caminhos C:\Users\&lt;nome&gt;\... e solto) e o nome do computador.
    /// </summary>
    public static string Redact(string text, string? userName = null, string? machineName = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        userName ??= Environment.UserName;
        machineName ??= Environment.MachineName;
        var r = UserProfileRegex().Replace(text, "<usuário>");
        if (machineName.Length >= 3)
            r = Regex.Replace(r, $@"(?<![\w-]){Regex.Escape(machineName)}(?![\w-])", "<computador>", RegexOptions.IgnoreCase);
        if (userName.Length >= 3)
            r = Regex.Replace(r, $@"(?<![\w-]){Regex.Escape(userName)}(?![\w-])", "<usuário>", RegexOptions.IgnoreCase);
        return r;
    }

    public static string BuildPrompt(CrashEvent crash, SystemInfo? sys, SensorFrame? now, (double? MaxCpu, double? MaxGpu, int Count)? nearCrash)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Analise o problema abaixo, registrado no meu PC com Windows, e me explique em português do Brasil, em linguagem simples para quem não é técnico.");
        sb.AppendLine();
        sb.AppendLine("Responda em Markdown com estas seções:");
        sb.AppendLine("1. **O que aconteceu** — explicação curta e clara.");
        sb.AppendLine("2. **Causa mais provável neste PC** — considerando o hardware e as temperaturas informadas; diga o grau de certeza.");
        sb.AppendLine("3. **Como resolver** — passos numerados, do mais simples/seguro ao mais avançado, com onde clicar na interface do Windows. Evite comandos de terminal; se um for indispensável, diga o que ele faz, que exige administrador e o risco, e nunca sugira baixar ferramentas fora do site oficial do fabricante.");
        sb.AppendLine("4. **Quando procurar assistência técnica** — sinais de defeito físico.");
        sb.AppendLine("Não invente dados que não estejam abaixo. Se faltar informação para concluir, diga o que verificar.");
        sb.AppendLine();
        sb.AppendLine("## Evento");
        var crashJson = JsonSerializer.Serialize(new
        {
            crash.Kind,
            crash.Title,
            crash.Time,
            crash.Severity,
            crash.Code,
            Module = crash.Module != null ? Redact(crash.Module) : null,
            Source = Redact(crash.Source),
            AnaliseLocal = crash.Summary,
            CausasLocais = crash.Causes,
        }, new JsonSerializerOptions(Json.Options) { WriteIndented = true });
        sb.AppendLine("```json").AppendLine(crashJson).AppendLine("```");
        sb.AppendLine("Texto bruto do evento:");
        var redacted = Redact(crash.Raw);
        var raw = redacted.Length > 6000 ? redacted[..6000] + "\n[…truncado]" : redacted;
        sb.AppendLine("```").AppendLine(raw).AppendLine("```");

        if (sys != null)
        {
            sb.AppendLine("## Sistema");
            sb.AppendLine($"- Windows: {sys.Os} (build {sys.OsBuild})");
            sb.AppendLine($"- CPU: {sys.Cpu.Name} ({sys.Cpu.Cores} núcleos / {sys.Cpu.Threads} threads, base {sys.Cpu.BaseClockMhz} MHz)");
            foreach (var g in sys.Gpus)
                sb.AppendLine($"- GPU: {g.Name}, VRAM {(g.VramMb.HasValue ? g.VramMb + " MB" : "desconhecida")}, driver {g.DriverVersion} ({g.DriverDate ?? "data desconhecida"})");
            sb.AppendLine($"- RAM: {sys.Ram.TotalMb / 1024.0:0.#} GB — " + string.Join("; ", sys.Ram.Modules.Select(m => $"{m.CapacityMb / 1024.0:0.#} GB {m.SpeedMhz} MHz {m.Manufacturer}")));
            sb.AppendLine($"- Placa-mãe: {sys.Motherboard.Manufacturer} {sys.Motherboard.Product}, BIOS {sys.Motherboard.BiosVersion}");
            sb.AppendLine("- Discos: " + string.Join("; ", sys.Disks.Select(d => $"{d.Model} {d.SizeGb:0} GB {d.Type}")));
            sb.AppendLine($"- Plano de energia: {sys.PowerPlan}");
        }

        sb.AppendLine("## Temperaturas");
        if (nearCrash is { Count: > 0 } n && (n.MaxCpu != null || n.MaxGpu != null))
            sb.AppendLine($"- Máximas nos 10 min antes do evento (histórico do Zeno): CPU {Fmt(n.MaxCpu)} °C, GPU {Fmt(n.MaxGpu)} °C");
        else
            sb.AppendLine("- Sem histórico de temperatura do período do evento.");
        if (now != null)
            sb.AppendLine($"- Agora: CPU {Fmt(now.Cpu.TempC)} °C (uso {Fmt(now.Cpu.LoadPct)} %), GPU {Fmt(now.Gpu?.TempC)} °C (hotspot {Fmt(now.Gpu?.HotspotC)} °C, uso {Fmt(now.Gpu?.LoadPct)} %)");
        return sb.ToString();
    }

    private static string Fmt(double? v) => v.HasValue ? v.Value.ToString("0") : "n/d";

    public async Task<string> ExplainAsync(string prompt, CancellationToken ct)
    {
        var key = _settings.GetAiKey();
        if (string.IsNullOrWhiteSpace(key))
            throw new ServiceException("ai_not_configured", "Configure sua chave da API Claude em Ajustes para usar a explicação com IA.");

        var client = new AnthropicClient { ApiKey = key };
        BetaMessage response;
        try
        {
            response = await client.Beta.Messages.Create(new MessageCreateParams
            {
                Model = Model,
                MaxTokens = 16000,
                Betas = [FallbackBeta],
                Fallbacks = new Default(),
                System = "Você é um técnico de suporte de PCs Windows, especialista em diagnóstico de telas azuis, drivers e hardware. Seja preciso, prático e honesto sobre incertezas. Responda sempre em português do Brasil.",
                Messages = [new BetaUserMessageParam { Content = prompt }],
            }, ct).ConfigureAwait(false);
        }
        catch (AnthropicUnauthorizedException ex)
        {
            throw new ServiceException("ai_invalid_key", "A chave da API Claude é inválida ou foi revogada. Atualize-a em Ajustes.", ex);
        }
        catch (AnthropicForbiddenException ex)
        {
            throw new ServiceException("ai_invalid_key", "A chave da API Claude não tem permissão para usar este modelo.", ex);
        }
        catch (AnthropicRateLimitException ex)
        {
            throw new ServiceException("ai_rate_limited", "Limite de uso da API Claude atingido. Tente novamente em alguns minutos.", ex);
        }
        catch (AnthropicIOException ex)
        {
            throw new ServiceException("ai_network", "Não foi possível conectar à API Claude. Verifique sua conexão com a internet.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ServiceException("ai_network", "Não foi possível conectar à API Claude. Verifique sua conexão com a internet.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("ai_network", "A API Claude demorou demais para responder. Tente novamente.", ex);
        }
        catch (Anthropic4xxException ex)
        {
            throw new ServiceException("ai_error", "A API Claude recusou a requisição: " + ex.Message, ex);
        }
        catch (AnthropicServiceException ex)
        {
            throw new ServiceException("ai_error", "A API Claude está indisponível no momento. Tente novamente mais tarde.", ex);
        }
        catch (AnthropicException ex)
        {
            // Ex.: resposta inválida (AnthropicInvalidDataException) ou erro de SSE.
            Log.Warn("API Claude: " + ex.GetType().Name + ": " + ex.Message);
            throw new ServiceException("ai_error", "Não foi possível obter a explicação da API Claude. Tente novamente mais tarde.", ex);
        }

        if (response.StopReason == "refusal")
        {
            throw new ServiceException("ai_refused", "A IA não pôde analisar este evento. Use as orientações locais exibidas acima.");
        }

        var text = string.Join("\n\n", response.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text)).Trim();
        if (text.Length == 0)
            throw new ServiceException("ai_error", "A IA não retornou texto. Tente novamente.");
        if (response.StopReason == "max_tokens")
            text += "\n\n_(Resposta interrompida por atingir o limite de tamanho.)_";
        return text;
    }
}
