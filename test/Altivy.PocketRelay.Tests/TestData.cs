using System.Text.Json;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Domain.Interactions;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Tests;

internal static class TestData
{
    public const string ChatChannel = "ahp-chat:/chat-1";
    public const string ObjectId = "11111111-1111-1111-1111-111111111111";
    public const string TenantId = "22222222-2222-2222-2222-222222222222";

    public static RelayOptions Options(Action<RelayOptions>? configure = null)
    {
        var options = new RelayOptions
        {
            DryRun = false,
            CorrelationKeyFile = "/secrets/correlation.key",
            AgentHost = new AgentHostOptions
            {
                Endpoint = "ws://127.0.0.1:40179/",
                TokenFile = "/secrets/agent-host.token",
                ChatChannel = ChatChannel,
                EchoTimeout = TimeSpan.FromSeconds(2),
                ReconnectDelay = TimeSpan.FromMilliseconds(10),
            },
            Workflow = new WorkflowOptions
            {
                WebhookUrlFile = "/secrets/workflow.url",
                AllowedHost = "workflow.example.test",
                AllowedPollingHosts = ["poll.example.test"],
                AuthMode = WorkflowAuthModes.Bearer,
                BearerTokenFile = "/secrets/workflow.bearer",
                PollInterval = TimeSpan.FromSeconds(10),
            },
            Responder = new ResponderOptions { AllowedObjectId = ObjectId, AllowedTenantId = TenantId },
        };

        configure?.Invoke(options);
        return options;
    }

    public static IOptions<RelayOptions> Wrap(RelayOptions options) => Microsoft.Extensions.Options.Options.Create(options);

    public static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Origem padrao dos pedidos de teste: a fonte agent-host <c>vscode</c> no chat de teste.</summary>
    public static InteractionOrigin Origin { get; } = new(SourceOptions.DefaultAgentHostName, "agent-host", "VS Code", ChatChannel);

    public static PendingInteraction ToolConfirmation(string id = "tool-1", string message = "Executar dotnet test") =>
        new(InteractionKind.ToolConfirmation, id, "turn-1", "Executar comando", message, [], RequiresExternalUrl: false) { Origin = Origin };

    public static PendingInteraction Input(params InteractionQuestion[] questions) =>
        new(InteractionKind.InputRequest, "req-1", "turn-1", "Pergunta pendente", "Escolha o ambiente", questions, RequiresExternalUrl: false)
        {
            Origin = Origin,
        };

    public static InteractionQuestion Question(string id, QuestionKind kind, bool required = true, double? min = null, double? max = null) =>
        new(id, kind, "Titulo", "Mensagem", required, [new QuestionOption("a", "Opcao A"), new QuestionOption("b", "Opcao B")], min, max);
}

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan delta) => Now = Now.Add(delta);
}
