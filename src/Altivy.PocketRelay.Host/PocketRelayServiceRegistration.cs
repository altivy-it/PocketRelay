using System.Net;
using Altivy.PocketRelay.Agents.Acp;
using Altivy.PocketRelay.Agents.AgentHost;
using Altivy.PocketRelay.Agents.AgentHost.Chats;
using Altivy.PocketRelay.Agents.AgentHost.Discovery;
using Altivy.PocketRelay.Agents.ClaudeCode;
using Altivy.PocketRelay.Agents.Hooks;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Interactions;
using Altivy.PocketRelay.Application.Presence;
using Altivy.PocketRelay.Application.Routing;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Application.Sessions;
using Altivy.PocketRelay.Channels.Teams;
using Altivy.PocketRelay.Host.Health;
using Altivy.PocketRelay.Persistence.Sqlite;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Host;

/// <summary>Composition root do adaptador Teams do Agent Host.</summary>
internal static class PocketRelayServiceRegistration
{
    public const string EnvironmentPrefix = "RELAY_";

    public const string EnvFileSwitch = "--env-file";

    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var (rest, envFile) = ExtractEnvFile(args);

        // appsettings.json acompanha o binario; o diretorio atual do processo nao e confiavel.
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = rest,
            ContentRootPath = AppContext.BaseDirectory,
        });

        // --env-file <relay.env>: a mesma configuracao do servico, sem "set -a; . relay.env". Fica
        // logo depois do appsettings, entao variaveis de ambiente e argumentos continuam valendo mais.
        if (envFile is not null)
        {
            var sources = builder.Configuration.Sources;
            var position = sources.Select((source, index) => (source, index)).LastOrDefault(pair => pair.source is FileConfigurationSource).index + 1;
            sources.Insert(position, new MemoryConfigurationSource { InitialData = Setup.EnvFile.Load(envFile).ToConfiguration(EnvironmentPrefix) });
        }

        _ = builder.Configuration.AddEnvironmentVariables(EnvironmentPrefix);
        _ = builder.Services.AddRelay();
        return builder;
    }

    /// <summary>Separa <c>--env-file &lt;arquivo&gt;</c> dos demais argumentos.</summary>
    internal static (string[] Arguments, string? EnvFile) ExtractEnvFile(string[] args)
    {
        var index = Array.IndexOf(args, EnvFileSwitch);
        if (index < 0)
            return (args, null);

        if (index + 1 >= args.Length || !File.Exists(args[index + 1]))
            throw new ArgumentException($"{EnvFileSwitch} exige um arquivo existente (ex.: ~/.config/relay/relay.env).", nameof(args));

        return ([.. args.Where((_, position) => position != index && position != index + 1)], Path.GetFullPath(args[index + 1]));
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
        _ = services.AddSingleton<RelayMetrics>();
        _ = services.AddSingleton<HealthRegistry>();
        _ = services.AddSingleton<IHealthReporter>(provider => provider.GetRequiredService<HealthRegistry>());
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
        _ = services.AddSingleton<ISessionLabels>(provider => provider.GetRequiredService<SqliteSessionStore>());
        _ = services.AddSingleton<IChannelStateStore>(provider => provider.GetRequiredService<SqliteSessionStore>());
        _ = services.AddSingleton<IIdentityStore>(provider => provider.GetRequiredService<SqliteSessionStore>());
        _ = services.AddHostedService<InteractionDispatcher>();
        _ = services.AddSingleton<IChannelInputQueue, ChannelInputQueue>();
        _ = services.AddHostedService<ConversationRouter>();
        _ = services.AddHostedService<AgentHostWorker>();
        _ = services.AddHostedService<AgentHostChatRecovery>();
        if (!OperatingSystem.IsWindows())
        {
            _ = services.AddSingleton<ISystemdNotifier, SystemdNotifier>();
            _ = services.AddHostedService<HealthWorker>();
        }

        return services;
    }

    /// <summary>Conectores de agente: Agent Host (chat fixo e chats conectados) e um conector por fonte <c>claude-code</c> e <c>acp</c>.</summary>
    private static IServiceCollection AddAgents(this IServiceCollection services)
    {
        _ = services.AddSingleton<IAhpConnectionFactory, AhpConnectionFactory>();
        _ = services.AddSingleton<IChatDiscovery, ChatDiscovery>();
        _ = services.AddSingleton<IAgentHostSession, AgentHostSession>();
        _ = services.AddSingleton<IPendingInteractionTracker, PendingInteractionTracker>();
        _ = services.AddSingleton<AgentHostSource>();
        _ = services.AddSingleton<AgentHostConnector>();
        _ = services.AddSingleton<IAgentProcessFactory, AgentProcessFactory>();
        _ = services.AddSingleton<ClaudeCodeConnectors>();
        _ = services.AddSingleton<AcpConnectors>();
        _ = services.AddSingleton<TerminalHookSources>();
        _ = services.AddHostedService<HookSocketServer>();
        return services.AddSingleton<IAgentCatalog>(provider => new AgentCatalog(
            provider.GetServices<IAgentConnector>()
                .Concat(provider.GetRequiredService<IOptions<RelayOptions>>().Value.AgentHostSource() is null
                    ? []
                    : [provider.GetRequiredService<AgentHostConnector>()])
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
