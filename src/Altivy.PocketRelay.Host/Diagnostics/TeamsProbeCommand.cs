using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Interactions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Host.Diagnostics;

/// <summary>
/// Modo <c>--probe-teams</c>: publica um pedido de aprovacao sintetico pelo fluxo real
/// (cartao, HMAC, Workflow, resposta assincrona e validacao do respondente) e encerra.
/// O pedido pertence a uma fonte propria da prova: nenhum agente e contatado e nada e executado.
/// </summary>
internal static class TeamsProbeCommand
{
    public const string Switch = "--probe-teams";
    internal const string ProbeChatChannel = "ahp-chat:/relay-probe";
    internal const string ProbeTurnId = "relay-probe-turn";

    public static bool IsRequested(string[] args) => args.Contains(Switch, StringComparer.Ordinal);

    /// <summary>Monta o host com a configuracao do worker e registra a fonte da prova.</summary>
    /// <param name="args">Argumentos do processo, incluindo <see cref="Switch"/>.</param>
    /// <returns>Builder pronto para <c>Build()</c>; o host nao precisa ser iniciado.</returns>
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = PocketRelayServiceRegistration.CreateBuilder([.. args.Where(arg => !string.Equals(arg, Switch, StringComparison.Ordinal))]);

        // A prova nao contata o Agent Host; preenche com valores inertes o que estiver vazio ou com o exemplo <...> do appsettings.
        var agentHost = builder.Configuration.GetSection($"{RelayOptions.SectionName}:AgentHost");
        var defaults = new Dictionary<string, string?>();
        AddIfUnset(agentHost, "Endpoint", "ws://127.0.0.1:9/", defaults);
        AddIfUnset(agentHost, "TokenFile", "/dev/null", defaults);
        AddIfUnset(agentHost, "ChatChannel", ProbeChatChannel, defaults);
        if (defaults.Count > 0)
            _ = builder.Configuration.AddInMemoryCollection(defaults);

        _ = builder.Services.AddSingleton<ProbeSource>();
        _ = builder.Services.AddSingleton<IAgentConnector>(services => services.GetRequiredService<ProbeSource>());
        return builder;
    }

    /// <summary>Executa a prova e escreve o resultado.</summary>
    /// <param name="services">Servicos do host criado por <see cref="CreateBuilder"/>.</param>
    /// <param name="output">Saida do resultado.</param>
    /// <param name="error">Saida de erros de configuracao.</param>
    /// <param name="cancellationToken">Token de cancelamento (Ctrl+C).</param>
    /// <returns><c>0</c> com resposta aceita ou em DryRun, <c>1</c> com outro resultado e <c>2</c> com configuracao invalida.</returns>
    public static async Task<int> RunAsync(IServiceProvider services, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        RelayOptions options;
        try
        {
            options = services.GetRequiredService<IOptions<RelayOptions>>().Value;
        }
        catch (OptionsValidationException exception)
        {
            await error.WriteLineAsync("Configuracao invalida para a prova:");
            foreach (var failure in exception.Failures)
                await error.WriteLineAsync($"  - {failure}");

            return 2;
        }

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var interaction = CreateInteraction(now);
        await output.WriteLineAsync(options.DryRun
            ? "DryRun ativo: o cartao sera montado e validado, sem envio ao Teams."
            : $"Cartao de prova enviado ao Workflow. Responda no Teams em ate {options.RequestTimeToLive:hh\\:mm\\:ss} (Ctrl+C cancela).");

        var outcome = await services.GetRequiredService<IInteractionBridge>().ProcessAsync(interaction, cancellationToken);
        var decision = services.GetRequiredService<ProbeSource>().Decision;
        await output.WriteLineAsync(Describe(outcome, decision));
        return outcome is InteractionOutcome.Accepted or InteractionOutcome.DryRun ? 0 : 1;
    }

    private static void AddIfUnset(IConfigurationSection section, string key, string value, Dictionary<string, string?> defaults)
    {
        var current = section[key];
        if (string.IsNullOrWhiteSpace(current) || current.Contains('<', StringComparison.Ordinal))
            defaults[$"{section.Path}:{key}"] = value;
    }

    internal static PendingInteraction CreateInteraction(DateTimeOffset now) => new(
        InteractionKind.ToolConfirmation,
        $"relay-probe-{Guid.NewGuid():N}",
        ProbeTurnId,
        "Relay: teste de ida e volta",
        $"Cartao sintetico enviado por relay {Switch} em {now:yyyy-MM-dd HH:mm:ss} UTC. "
        + "Responda Aprovar ou Negar; nenhuma acao sera executada.",
        [],
        RequiresExternalUrl: false)
    {
        Origin = new InteractionOrigin(ProbeSource.SourceName, "relay", "diagnostico", ProbeChatChannel),
    };

    internal static string Describe(InteractionOutcome outcome, string? decision) => outcome switch
    {
        InteractionOutcome.Accepted => $"Resultado: resposta valida recebida do respondente autorizado ({(decision == InteractionDecisions.Approve ? "Aprovar" : "Negar")}).",
        InteractionOutcome.DryRun => "Resultado: DryRun. Configure --Relay:DryRun=false para enviar ao Teams.",
        InteractionOutcome.Forbidden => "Resultado: resposta recusada; o respondente nao e o autorizado (Responder:AllowedObjectId/AllowedTenantId).",
        InteractionOutcome.Expired => "Resultado: sem resposta antes da expiracao do cartao.",
        InteractionOutcome.DeliveryUnavailable => "Resultado: o Workflow nao aceitou o cartao ou nao devolveu resposta assincrona (202 + Location).",
        _ => $"Resultado: {outcome}.",
    };
}

/// <summary>Fonte da prova: o pedido sintetico fica pendente ate a resposta, que so e registrada.</summary>
internal sealed class ProbeSource : IInteractionSource
{
    public const string SourceName = RelayOptionsValidator.ReservedSourceName;

    public string Name => SourceName;

    public string Type => "probe";

    public AgentCapabilities Capabilities => AgentCapabilities.Approvals;

    /// <summary>Decisao recebida (<c>approve</c>/<c>deny</c>), ou <c>null</c> sem resposta aceita.</summary>
    public string? Decision { get; private set; }

    public bool IsPending(PendingInteraction interaction) => true;

    public Task<DispatchStatus> ResolveAsync(PendingInteraction interaction, InteractionAnswer answer, CancellationToken cancellationToken)
    {
        Decision = answer.Decision;
        return Task.FromResult(DispatchStatus.Accepted);
    }
}
