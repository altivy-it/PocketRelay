using System.Security.Cryptography;
using Altivy.PocketRelay.Channels.Teams;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Host.Diagnostics;
using Altivy.PocketRelay.Tests.EndToEnd;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Diagnostics;

/// <summary>Prova <c>--probe-teams</c> pelo composition root real contra o Teams Workflow simulado.</summary>
[Trait("Category", "Integration")]
public sealed class TeamsProbeCommandTest : IDisposable
{
    private const string BearerToken = "workflow-bearer-probe";
    private const string ObjectId = "11111111-1111-1111-1111-111111111111";
    private const string TenantId = "22222222-2222-2222-2222-222222222222";

    private readonly FakeTeamsWorkflow _workflow = new();
    private readonly DirectoryInfo _secrets = Directory.CreateTempSubdirectory("relay-probe-");
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    public void Dispose()
    {
        _workflow.Dispose();
        _output.Dispose();
        _error.Dispose();
        _secrets.Delete(recursive: true);
    }

    [Fact]
    public async Task ApprovalFromAuthorizedResponderCompletesProbeWithoutAgentHost()
    {
        _workflow.Respond = card => FakeTeamsWorkflow.Submit(card, CardDecisions.Approve, ObjectId, TenantId);

        var exitCode = await RunAsync(dryRun: false);

        exitCode.ShouldBe(0);
        _workflow.Cards.Count.ShouldBe(1);
        _workflow.Authorizations.ShouldBe([$"Bearer {BearerToken}"]);
        _output.ToString().ShouldContain("Aprovar");
    }

    [Fact]
    public async Task DenyIsReportedAsValidResponse()
    {
        _workflow.Respond = card => FakeTeamsWorkflow.Submit(card, CardDecisions.Deny, ObjectId, TenantId);

        var exitCode = await RunAsync(dryRun: false);

        exitCode.ShouldBe(0);
        _output.ToString().ShouldContain("Negar");
    }

    [Fact]
    public async Task ResponseFromAnotherUserIsRefused()
    {
        _workflow.Respond = card => FakeTeamsWorkflow.Submit(card, CardDecisions.Approve, "33333333-3333-3333-3333-333333333333", TenantId);

        var exitCode = await RunAsync(dryRun: false);

        exitCode.ShouldBe(1);
        _output.ToString().ShouldContain("respondente nao e o autorizado");
    }

    [Fact]
    public async Task DryRunBuildsCardWithoutPublishing()
    {
        var exitCode = await RunAsync(dryRun: true);

        exitCode.ShouldBe(0);
        _workflow.Cards.ShouldBeEmpty();
        _output.ToString().ShouldContain("DryRun");
    }

    [Fact]
    public async Task MissingResponderConfigurationIsReportedAsInvalid()
    {
        var builder = TeamsProbeCommand.CreateBuilder(
        [
            TeamsProbeCommand.Switch,
            "--Relay:DryRun=false",
            $"--Relay:CorrelationKeyFile={WriteSecret("correlation.key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))}",
        ]);
        using var host = builder.Build();

        var exitCode = await TeamsProbeCommand.RunAsync(host.Services, _output, _error, CancellationToken.None);

        exitCode.ShouldBe(2);
        _error.ToString().ShouldContain("Responder:AllowedObjectId");
        _workflow.Cards.ShouldBeEmpty();
    }

    [Fact]
    public void ProbeInteractionIsPublishableToolConfirmation()
    {
        var interaction = TeamsProbeCommand.CreateInteraction(DateTimeOffset.UnixEpoch);

        interaction.Kind.ShouldBe(InteractionKind.ToolConfirmation);
        interaction.TurnId.ShouldBe(TeamsProbeCommand.ProbeTurnId);
        AdaptiveCardBuilder.CanPublish(interaction).ShouldBeTrue();
    }

    private async Task<int> RunAsync(bool dryRun)
    {
        var settings = new Dictionary<string, string>
        {
            ["DryRun"] = dryRun ? "true" : "false",
            ["CorrelationKeyFile"] = WriteSecret("correlation.key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
            ["RequestTimeToLive"] = "00:05:00",
            ["Workflow:WebhookUrlFile"] = WriteSecret("workflow.url", FakeTeamsWorkflow.TriggerUrl),
            ["Workflow:AllowedHost"] = FakeTeamsWorkflow.TriggerHost,
            ["Workflow:AuthMode"] = "bearer",
            ["Workflow:BearerTokenFile"] = WriteSecret("workflow.bearer", BearerToken),
            ["Workflow:PollInterval"] = "00:00:02",
            ["Responder:AllowedObjectId"] = ObjectId,
            ["Responder:AllowedTenantId"] = TenantId,
        };

        var builder = TeamsProbeCommand.CreateBuilder(
            [TeamsProbeCommand.Switch, .. settings.Select(item => $"--Relay:{item.Key}={item.Value}")]);
        _ = builder.Logging.ClearProviders();
        _ = builder.Services.AddHttpClient(WorkflowWebhookClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _workflow);
        using var host = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await TeamsProbeCommand.RunAsync(host.Services, _output, _error, timeout.Token);
    }

    private string WriteSecret(string name, string value)
    {
        var path = Path.Combine(_secrets.FullName, name);
        File.WriteAllText(path, value);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        return path;
    }
}
