using System.Net;
using Altivy.PocketRelay.Agents.Acp;
using Altivy.PocketRelay.Agents.AgentHost;
using Altivy.PocketRelay.Agents.AgentHost.Discovery;
using Altivy.PocketRelay.Agents.ClaudeCode;
using Altivy.PocketRelay.Agents.Hooks;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Interactions;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Application.Routing;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Application.Sessions;
using Altivy.PocketRelay.Channels.Teams;
using Altivy.PocketRelay.Persistence.Sqlite;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Host;

/// <summary>Composition root do adaptador Teams do Agent Host.</summary>
internal static class PocketRelayServiceRegistration
{
    public const string EnvironmentPrefix = "RELAY_";

    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        // appsettings.json acompanha o binario; o diretorio atual do processo nao e confiavel.
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });
        _ = builder.Configuration.AddEnvironmentVariables(EnvironmentPrefix);
        _ = builder.Services.AddRelay();
        return builder;
    }

    public static IServiceCollection AddRelay(this IServiceCollection services)
    {
        _ = services.AddOptions<RelayOptions>()
            .BindConfiguration(RelayOptions.SectionName)
            .ValidateOnStart();
        _ = services.AddSingleton<IValidateOptions<RelayOptions>, RelayOptionsValidator>();

        // Validacao TLS padrao do sistema; o proxy vem de HTTPS_PROXY/NO_PROXY do processo.
        _ = services.AddHttpClient(WorkflowWebhookClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler())
            .ConfigurePrimaryHttpMessageHandler((handler, _) => DisableRedirects(handler));

        _ = services.AddSingleton(TimeProvider.System);
        _ = services.AddSingleton<ISecretFileReader, SecretFileReader>();
        _ = services.AddSingleton<ICorrelationTokenService>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<RelayOptions>>().Value;
            var key = CorrelationKey.Parse(provider.GetRequiredService<ISecretFileReader>().ReadText(options.CorrelationKeyFile));
            return new CorrelationTokenService(key, provider.GetRequiredService<TimeProvider>());
        });
        _ = services.AddAgents();
        _ = services.AddSingleton<IConversationBus, ConversationBus>();
        _ = services.AddChannels();
        _ = services.AddSingleton<IdentityRegistry>();
        _ = services.AddSingleton<IIdentityPolicy>(provider => provider.GetRequiredService<IdentityRegistry>());
        _ = services.AddSingleton<PairingService>();
        _ = services.AddHostedService<IdentityLoader>();
        _ = services.AddSingleton<IPresenceState, PresenceState>();
        _ = services.AddSingleton<IReplyValidator, ReplyValidator>();
        _ = services.AddSingleton<IInteractionBridge, InteractionCoordinator>();
        _ = services.AddSingleton<IInteractionQueue, InteractionQueue>();
        _ = services.AddSingleton<SqliteSessionStore>();
        _ = services.AddSingleton<ISessionStore>(provider => provider.GetRequiredService<SqliteSessionStore>());
        _ = services.AddSingleton<IChannelStateStore>(provider => provider.GetRequiredService<SqliteSessionStore>());
        _ = services.AddSingleton<IIdentityStore>(provider => provider.GetRequiredService<SqliteSessionStore>());
        _ = services.AddHostedService<InteractionDispatcher>();
        _ = services.AddSingleton<IChannelInputQueue, ChannelInputQueue>();
        _ = services.AddHostedService<ConversationRouter>();
        _ = services.AddHostedService<AgentHostWorker>();
        return services;
    }

    /// <summary>Conectores de agente: Agent Host (fonte unica) e um conector por fonte <c>claude-code</c>.</summary>
    private static IServiceCollection AddAgents(this IServiceCollection services)
    {
        _ = services.AddSingleton<IAhpConnectionFactory, AhpConnectionFactory>();
        _ = services.AddSingleton<IChatDiscovery, ChatDiscovery>();
        _ = services.AddSingleton<IAgentHostSession, AgentHostSession>();
        _ = services.AddSingleton<IPendingInteractionTracker, PendingInteractionTracker>();
        _ = services.AddSingleton<AgentHostSource>();
        _ = services.AddSingleton<IAgentConnector>(provider => provider.GetRequiredService<AgentHostSource>());
        _ = services.AddSingleton<IAgentProcessFactory, AgentProcessFactory>();
        _ = services.AddSingleton<ClaudeCodeConnectors>();
        _ = services.AddSingleton<AcpConnectors>();
        _ = services.AddSingleton<TerminalHookSources>();
        _ = services.AddHostedService<HookSocketServer>();
        return services.AddSingleton<IAgentCatalog>(provider => new AgentCatalog(
            provider.GetServices<IAgentConnector>()
                .Concat(provider.GetRequiredService<ClaudeCodeConnectors>().All)
                .Concat(provider.GetRequiredService<AcpConnectors>().All)
                .Concat(provider.GetRequiredService<TerminalHookSources>().Source is { } hooks ? [hooks] : [])));
    }

    /// <summary>Conectores de canal; somente os habilitados em <c>Relay:Channels</c> entram no catalogo.</summary>
    private static IServiceCollection AddChannels(this IServiceCollection services)
    {
        _ = services.AddSingleton<IAdaptiveCardBuilder, AdaptiveCardBuilder>();
        _ = services.AddSingleton<IWorkflowWebhookClient, WorkflowWebhookClient>();
        _ = services.AddSingleton<WorkflowPoller>();
        _ = services.AddSingleton<IChannelConnector, TeamsChannelConnector>();
        _ = services.AddHostedService<TeamsComposerService>();
        return services.AddSingleton<IChannelCatalog>(provider =>
        {
            var enabled = provider.GetRequiredService<IOptions<RelayOptions>>().Value.EffectiveChannels()
                .Where(channel => channel.Enabled).Select(channel => channel.Name).ToHashSet(StringComparer.Ordinal);
            return new ChannelCatalog(provider.GetServices<IChannelConnector>().Where(channel => enabled.Contains(channel.Name)));
        });
    }

    /// <summary>A URL de acompanhamento e validada pelo cliente; redirects nunca sao seguidos.</summary>
    internal static void DisableRedirects(HttpMessageHandler handler)
    {
        switch (handler)
        {
            case HttpClientHandler clientHandler:
                clientHandler.AllowAutoRedirect = false;
                clientHandler.UseCookies = false;
                clientHandler.AutomaticDecompression = DecompressionMethods.None;
                break;
            case SocketsHttpHandler socketsHandler:
                socketsHandler.AllowAutoRedirect = false;
                socketsHandler.UseCookies = false;
                break;
            default:
                throw new InvalidOperationException("Handler HTTP sem controle de redirect.");
        }
    }
}
