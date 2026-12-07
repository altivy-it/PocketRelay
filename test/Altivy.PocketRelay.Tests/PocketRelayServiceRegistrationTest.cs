using Altivy.PocketRelay.Agents.AgentHost;
using Altivy.PocketRelay.Agents.AgentHost.Chats;
using Altivy.PocketRelay.Agents.Hooks;
using Altivy.PocketRelay.Application.Agents;
using Altivy.PocketRelay.Application.Bridge;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Routing;
using Altivy.PocketRelay.Channels.Teams;
using Altivy.PocketRelay.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests;

[Trait("Category", "Unit")]
public sealed class PocketRelayServiceRegistrationTest
{
    [Fact]
    public void RegistersWorkersAndHttpClientWithoutRedirects()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "UnitTest" });
        _ = builder.Services.AddRelay();
        using var provider = builder.Services.BuildServiceProvider();

        var hosted = builder.Services.Where(item => item.ServiceType == typeof(IHostedService)).Select(item => item.ImplementationType);
        hosted.ShouldBe([typeof(InteractionDispatcher), typeof(ConversationRouter), typeof(TeamsComposerService), typeof(AgentHostWorker), typeof(AgentHostChatRecovery), typeof(HookSocketServer), typeof(IdentityLoader), typeof(Altivy.PocketRelay.Host.Health.HealthWorker)], ignoreOrder: true);
        var handlers = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(WorkflowWebhookClient.HttpClientName);
        FindPrimary(handlers).AllowAutoRedirect.ShouldBeFalse();
    }

    [Fact]
    public async Task CatalogHasOneConversationalConnectorPerClaudeCodeSource()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "UnitTest" });
        builder.Configuration["Relay:CorrelationKeyFile"] = "/secrets/correlation.key";
        builder.Configuration["Relay:Sources:0:Name"] = "claude";
        builder.Configuration["Relay:Sources:0:Type"] = SourceTypes.ClaudeCode;
        builder.Configuration["Relay:Sources:1:Name"] = "claude-off";
        builder.Configuration["Relay:Sources:1:Type"] = SourceTypes.ClaudeCode;
        builder.Configuration["Relay:Sources:1:Enabled"] = "false";
        _ = builder.Services.AddRelay();
        await using var provider = builder.Services.BuildServiceProvider();

        var catalog = provider.GetRequiredService<IAgentCatalog>();
        catalog.TryGet<IConversationalAgent>("claude", out var claude).ShouldBeTrue();
        claude!.Type.ShouldBe(SourceTypes.ClaudeCode);
        catalog.TryGet<IInteractionSource>("claude", out _).ShouldBeTrue();
        catalog.TryGet<IAgentConnector>("claude-off", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ChannelCatalogUsesConfiguredTeamsName()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "UnitTest" });
        builder.Configuration["Relay:CorrelationKeyFile"] = "/secrets/correlation.key";
        builder.Configuration["Relay:Agents:0:Name"] = "claude";
        builder.Configuration["Relay:Agents:0:Type"] = SourceTypes.ClaudeCode;
        builder.Configuration["Relay:Channels:0:Name"] = "chat";
        builder.Configuration["Relay:Channels:0:Type"] = ChannelTypes.TeamsWorkflow;
        _ = builder.Services.AddRelay();
        await using var provider = builder.Services.BuildServiceProvider();

        var catalog = provider.GetRequiredService<Altivy.PocketRelay.Application.Channels.IChannelCatalog>();
        catalog.Default!.Name.ShouldBe("chat");
        catalog.TryGet("teams", out _).ShouldBeFalse();
        provider.GetRequiredService<IAgentCatalog>().TryGet<IConversationalAgent>("claude", out _).ShouldBeTrue();
    }

    [Fact]
    public void InvalidConfigurationFailsOnStart()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "UnitTest" });
        builder.Configuration["Relay:AgentHost:Endpoint"] = "ws://10.0.0.5:1/";
        _ = builder.Services.AddRelay();
        using var provider = builder.Services.BuildServiceProvider();

        _ = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<RelayOptions>>().Value);
    }

    [Fact]
    public void DisableRedirectsRejectsUnknownHandlers()
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = true };
        PocketRelayServiceRegistration.DisableRedirects(handler);
        handler.AllowAutoRedirect.ShouldBeFalse();

        _ = Should.Throw<InvalidOperationException>(() => PocketRelayServiceRegistration.DisableRedirects(new UnknownHandler()));
    }

    private static HttpClientHandler FindPrimary(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler delegating)
            handler = delegating.InnerHandler!;

        return handler.ShouldBeAssignableTo<HttpClientHandler>()!;
    }

    private sealed class UnknownHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
