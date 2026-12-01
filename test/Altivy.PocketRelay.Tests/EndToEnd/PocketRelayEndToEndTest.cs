using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Altivy.PocketRelay.Channels.Teams;
using Altivy.PocketRelay.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.EndToEnd;

/// <summary>
/// Ciclo completo do worker pelo composition root real: secrets em arquivos <c>chmod 600</c>,
/// Agent Host AHP via WebSocket em loopback e Teams Workflow simulado na camada HTTP.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PocketRelayEndToEndTest : IAsyncDisposable
{
    private const string ChatChannel = "ahp-chat:/e2e-chat";
    private const string AgentHostToken = "agent-host-token-e2e";
    private const string BearerToken = "workflow-bearer-e2e";
    private const string ObjectId = "11111111-1111-1111-1111-111111111111";
    private const string TenantId = "22222222-2222-2222-2222-222222222222";
    private const string QuestionText = "Qual ambiente deve receber o deploy de teste?";

    private const string InputRequested = """
        {"type":"chat/inputRequested","request":{"id":"req-1","message":"Escolha o ambiente","questions":[
          {"id":"env","kind":"single-select","title":"Ambiente","message":"Qual ambiente deve receber o deploy de teste?","required":true,
           "options":[{"id":"dev","label":"Desenvolvimento"},{"id":"prod","label":"Producao"}]}]}}
        """;

    private readonly FakeAgentHost _agentHost = new(AgentHostToken, ChatChannel);
    private readonly FakeTeamsWorkflow _workflow = new();
    private readonly CapturingLoggerProvider _logs = new();
    private readonly DirectoryInfo _secrets = Directory.CreateTempSubdirectory("relay-e2e-");
    private IHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await _agentHost.DisposeAsync();
        _workflow.Dispose();
        _logs.Dispose();
        _secrets.Delete(recursive: true);
    }

    [Fact]
    public async Task InputRequestAnsweredInTeamsCompletesOriginalRequestInAgentHost()
    {
        _workflow.Respond = card => FakeTeamsWorkflow.Submit(card, CardDecisions.Accept, ObjectId, TenantId, new JsonObject { ["env"] = "prod" });
        await StartWorkerAsync();

        await _agentHost.PushActionAsync("""{"type":"chat/turnStarted","turnId":"turn-1"}""");
        await _agentHost.PushActionAsync(InputRequested);
        await WaitForOutcomeAsync("Accepted");

        _workflow.Authorizations.ShouldBe([$"Bearer {BearerToken}"]);
        var dispatch = _agentHost.Dispatched.ShouldHaveSingleItem();
        dispatch["channel"]!.GetValue<string>().ShouldBe(ChatChannel);
        var action = dispatch["action"]!;
        action["type"]!.GetValue<string>().ShouldBe("chat/inputCompleted");
        action["requestId"]!.GetValue<string>().ShouldBe("req-1");
        action["response"]!.GetValue<string>().ShouldBe("accept");
        action["answers"]!["env"]!["value"]!["value"]!.GetValue<string>().ShouldBe("prod");
        AssertLogsAreSanitized();
    }

    [Fact]
    public async Task ToolConfirmationPendingInSnapshotIsApprovedInTeams()
    {
        _agentHost.SnapshotState = PendingToolSnapshot();
        _workflow.Respond = card => FakeTeamsWorkflow.Submit(card, CardDecisions.Approve, ObjectId, TenantId);
        await StartWorkerAsync();

        await WaitForOutcomeAsync("Accepted");

        var action = _agentHost.Dispatched.ShouldHaveSingleItem()["action"]!;
        action["type"]!.GetValue<string>().ShouldBe("chat/toolCallConfirmed");
        action["turnId"]!.GetValue<string>().ShouldBe("turn-1");
        action["toolCallId"]!.GetValue<string>().ShouldBe("tool-1");
        action["approved"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task ResponseFromAnotherUserIsRefusedWithoutDispatch()
    {
        _agentHost.SnapshotState = PendingToolSnapshot();
        _workflow.Respond = card => FakeTeamsWorkflow.Submit(card, CardDecisions.Approve, "33333333-3333-3333-3333-333333333333", TenantId);
        await StartWorkerAsync();

        await WaitForOutcomeAsync("Forbidden");

        _agentHost.Dispatched.ShouldBeEmpty();
    }

    [Fact]
    public async Task RequestResolvedInVsCodeWhileCardIsOpenIsNotAnsweredByTeams()
    {
        await StartWorkerAsync();
        await _agentHost.PushActionAsync("""{"type":"chat/turnStarted","turnId":"turn-1"}""");
        await _agentHost.PushActionAsync(InputRequested);
        await WaitUntilAsync(() => _workflow.Cards.Count == 1);

        await _agentHost.PushActionAsync("""{"type":"chat/inputCompleted","requestId":"req-1","response":"accept"}""");
        _workflow.Respond = card => FakeTeamsWorkflow.Submit(card, CardDecisions.Decline, ObjectId, TenantId);
        await WaitForOutcomeAsync("RuntimeRequestGone");

        _agentHost.Dispatched.ShouldBeEmpty();
    }

    [Fact]
    public async Task DryRunObservesPendingRequestWithoutPublishing()
    {
        _agentHost.SnapshotState = PendingToolSnapshot();
        await StartWorkerAsync(dryRun: true);

        await WaitForOutcomeAsync("DryRun");

        _workflow.Cards.ShouldBeEmpty();
        _agentHost.Dispatched.ShouldBeEmpty();
    }

    [Fact]
    public async Task ReconnectsAfterAgentHostRestartAndRecoversPendingRequestFromSnapshot()
    {
        await StartWorkerAsync(dryRun: true);
        _agentHost.SnapshotState = PendingToolSnapshot();

        _agentHost.Abort();
        await _agentHost.WaitSubscribedAsync();
        await WaitForOutcomeAsync("DryRun");

        _agentHost.Connections.ShouldBe(2);
    }

    private async Task StartWorkerAsync(bool dryRun = false)
    {
        await _agentHost.StartAsync();
        var settings = new Dictionary<string, string>
        {
            ["DryRun"] = dryRun ? "true" : "false",
            ["CorrelationKeyFile"] = WriteSecret("correlation.key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
            ["RequestTimeToLive"] = "00:05:00",
            ["AgentHost:Endpoint"] = _agentHost.Endpoint!.ToString(),
            ["AgentHost:TokenFile"] = WriteSecret("agent-host.token", AgentHostToken),
            ["AgentHost:ChatChannel"] = ChatChannel,
            ["AgentHost:EchoTimeout"] = "00:00:05",
            ["AgentHost:ReconnectDelay"] = "00:00:00.200",
            ["Workflow:WebhookUrlFile"] = WriteSecret("workflow.url", FakeTeamsWorkflow.TriggerUrl),
            ["Workflow:AllowedHost"] = FakeTeamsWorkflow.TriggerHost,
            ["Workflow:AuthMode"] = "bearer",
            ["Workflow:BearerTokenFile"] = WriteSecret("workflow.bearer", BearerToken),
            ["Workflow:PollInterval"] = "00:00:02",
            ["Responder:AllowedObjectId"] = ObjectId,
            ["Responder:AllowedTenantId"] = TenantId,
        };

        var builder = PocketRelayServiceRegistration.CreateBuilder([.. settings.Select(item => $"--Relay:{item.Key}={item.Value}")]);
        _ = builder.Logging.ClearProviders().AddProvider(_logs);
        _ = builder.Services.AddHttpClient(WorkflowWebhookClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _workflow);
        _host = builder.Build();
        await _host.StartAsync();
        await _agentHost.WaitSubscribedAsync();
    }

    private string WriteSecret(string name, string value)
    {
        var path = Path.Combine(_secrets.FullName, name);
        File.WriteAllText(path, value);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        return path;
    }

    private static JsonObject PendingToolSnapshot() => JsonNode.Parse("""
        {"activeTurn":{"id":"turn-1","responseParts":[
          {"kind":"toolCall","toolCall":{"status":"pending-confirmation","toolCallId":"tool-1","displayName":"Terminal",
           "invocationMessage":"Executar dotnet test no workspace de teste"}}]}}
        """)!.AsObject();

    private Task WaitForOutcomeAsync(string outcome) =>
        WaitUntilAsync(() => _logs.Messages.Any(message => message.EndsWith($"finalizado com resultado {outcome}.", StringComparison.Ordinal)));

    private async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
        {
            if (timeout.IsCancellationRequested)
                throw new TimeoutException($"Condicao nao atingida. Logs:{Environment.NewLine}{string.Join(Environment.NewLine, _logs.Messages)}");

            await Task.Delay(50);
        }
    }

    private void AssertLogsAreSanitized()
    {
        var all = string.Join('\n', _logs.Messages);
        foreach (var secret in new[] { AgentHostToken, BearerToken, FakeTeamsWorkflow.TriggerUrl, "sig=secret", QuestionText, "req-1" })
            all.ShouldNotContain(secret);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => [.. _messages];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                messages.Enqueue(formatter(state, exception));
        }
    }
}
