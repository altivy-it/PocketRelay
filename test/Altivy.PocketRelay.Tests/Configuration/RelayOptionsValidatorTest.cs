using Altivy.PocketRelay.Application.Configuration;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Configuration;

[Trait("Category", "Unit")]
public sealed class RelayOptionsValidatorTest
{
    private readonly RelayOptionsValidator _validator = new();

    [Fact]
    public void AcceptsCompleteLoopbackConfiguration()
    {
        _validator.Validate(null, TestData.Options()).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("ws://10.0.0.5:40179/")]
    [InlineData("http://127.0.0.1:40179/")]
    [InlineData("ws://user:pass@127.0.0.1:40179/")]
    [InlineData("ws://127.0.0.1:40179/?tkn=abc")]
    [InlineData("not-a-uri")]
    public void RejectsNonLoopbackOrCredentialedEndpoints(string endpoint)
    {
        var result = _validator.Validate(null, TestData.Options(options => options.AgentHost.Endpoint = endpoint));

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldNotContain(endpoint);
    }

    [Fact]
    public void ChatChannelIsOptionalForAgentHost()
    {
        _validator.Validate(null, TestData.Options(options => options.AgentHost.ChatChannel = string.Empty))
            .Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void RejectsChatChannelOutsideAgentHostScheme()
    {
        _validator.Validate(null, TestData.Options(options => options.AgentHost.ChatChannel = "ahp-session:/x"))
            .Failed.ShouldBeTrue();
    }

    [Fact]
    public void RequiresAuthorizedResponderOutsideDryRun()
    {
        var options = TestData.Options(options => options.Responder.AllowedObjectId = "someone");

        _validator.Validate(null, options).Failed.ShouldBeTrue();

        options.DryRun = true;
        _validator.Validate(null, options).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void RequiresBearerTokenFileInBearerMode()
    {
        _validator.Validate(null, TestData.Options(options => options.Workflow.BearerTokenFile = string.Empty))
            .Failed.ShouldBeTrue();
        _validator.Validate(null, TestData.Options(options =>
        {
            options.Workflow.BearerTokenFile = string.Empty;
            options.Workflow.AuthMode = WorkflowAuthModes.UrlSecret;
        })).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0, 26000)]
    [InlineData(120, 26000)]
    [InlineData(15, 3999)]
    [InlineData(15, 27001)]
    public void RejectsOutOfRangeLimits(int ttlMinutes, int maxCardBytes)
    {
        _validator.Validate(null, TestData.Options(options =>
        {
            options.RequestTimeToLive = TimeSpan.FromMinutes(ttlMinutes);
            options.Cards.MaxCardBytes = maxCardBytes;
        })).Failed.ShouldBeTrue();
    }

    [Fact]
    public void EmptySourcesMeanDefaultAgentHostSource()
    {
        var options = TestData.Options();

        options.EffectiveAgents().ShouldHaveSingleItem().Name.ShouldBe("vscode");
        options.AgentHostSource()!.Type.ShouldBe(SourceTypes.AgentHost);
    }

    [Fact]
    public void AcceptsExplicitSourcesWithFutureTypesDisabled()
    {
        var result = _validator.Validate(null, TestData.Options(options => options.Sources =
        [
            Source("vscode", SourceTypes.AgentHost),
            Source("claude-tmux", SourceTypes.ClaudeCode, enabled: false),
            Source("codex-terminal", SourceTypes.CodexCli, enabled: false),
        ]));

        result.Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("Vscode")]
    [InlineData("com espaco")]
    [InlineData("relay-probe")]
    [InlineData("")]
    public void RejectsInvalidOrReservedSourceNames(string name)
    {
        var result = _validator.Validate(null, TestData.Options(options => options.Sources = [Source(name, SourceTypes.AgentHost)]));

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("nome");
    }

    [Fact]
    public void RejectsDuplicateNamesUnknownTypesAndSecondAgentHost()
    {
        var result = _validator.Validate(null, TestData.Options(options => options.Sources =
        [
            Source("vscode", SourceTypes.AgentHost),
            Source("vscode", SourceTypes.ClaudeCode, enabled: false),
            Source("outro", "slack-bot", enabled: false),
            Source("vscode-2", SourceTypes.AgentHost, enabled: false),
        ]));

        result.Failed.ShouldBeTrue();
        result.FailureMessage!.ShouldContain("repetido");
        result.FailureMessage.ShouldContain("desconhecido");
        result.FailureMessage.ShouldContain("somente uma fonte agent-host");
    }

    [Fact]
    public void RejectsEnabledSourceTypeNotImplementedYet()
    {
        var result = _validator.Validate(null, TestData.Options(options => options.Sources =
        [
            Source("vscode", SourceTypes.AgentHost),
            Source("copilot", SourceTypes.CopilotCli),
        ]));

        result.Failed.ShouldBeTrue();
        result.FailureMessage!.ShouldContain("ainda nao esta implementado");
    }

    [Fact]
    public void AgentsIsTheNewNameAndSourcesStillWorks()
    {
        var claude = Source("claude", SourceTypes.ClaudeCode);
        var modern = TestData.Options(options => options.Agents = [claude]);
        var legacy = TestData.Options(options => options.Sources = [claude]);

        _validator.Validate(null, modern).Succeeded.ShouldBeTrue();
        modern.UsesLegacySources.ShouldBeFalse();
        modern.EffectiveAgents().ShouldHaveSingleItem().Name.ShouldBe("claude");
        _validator.Validate(null, legacy).Succeeded.ShouldBeTrue();
        legacy.UsesLegacySources.ShouldBeTrue();
        legacy.EffectiveAgents().ShouldHaveSingleItem().Name.ShouldBe("claude");

        var both = _validator.Validate(null, TestData.Options(options =>
        {
            options.Agents = [claude];
            options.Sources = [Source("vscode", SourceTypes.AgentHost)];
        }));
        both.Failed.ShouldBeTrue();
        both.FailureMessage!.ShouldContain("Use somente Agents");

        var invalid = _validator.Validate(null, TestData.Options(options => options.Agents = [Source("Claude", SourceTypes.ClaudeCode)]));
        invalid.FailureMessage!.ShouldContain("Agents: nome 'Claude' invalido");
    }

    [Fact]
    public void ChannelsDefaultToTeamsAndAreValidated()
    {
        var options = TestData.Options();
        var channel = options.EffectiveChannels().ShouldHaveSingleItem();
        channel.Name.ShouldBe("teams");
        channel.Type.ShouldBe(ChannelTypes.TeamsWorkflow);
        _ = options.TeamsChannel().ShouldNotBeNull();

        _validator.Validate(null, TestData.Options(relay => relay.Channels =
        [
            new ChannelOptions { Name = "chat", Type = ChannelTypes.TeamsWorkflow },
            new ChannelOptions { Name = "telegram", Type = ChannelTypes.Telegram, Enabled = false },
        ])).Succeeded.ShouldBeTrue();

        var result = _validator.Validate(null, TestData.Options(relay => relay.Channels =
        [
            new ChannelOptions { Name = "teams", Type = ChannelTypes.TeamsWorkflow },
            new ChannelOptions { Name = "teams", Type = ChannelTypes.TeamsWorkflow },
            new ChannelOptions { Name = "tg", Type = ChannelTypes.Telegram },
            new ChannelOptions { Name = "x", Type = "fax" },
        ]));
        result.Failed.ShouldBeTrue();
        result.FailureMessage!.ShouldContain("Channels: nome 'teams' repetido");
        result.FailureMessage.ShouldContain("somente um canal teams-workflow");
        result.FailureMessage.ShouldContain("'telegram' ainda nao esta implementado");
        result.FailureMessage.ShouldContain("tipo 'fax' desconhecido");

        var none = _validator.Validate(null, TestData.Options(relay => relay.Channels =
            [new ChannelOptions { Name = "teams", Type = ChannelTypes.TeamsWorkflow, Enabled = false }]));
        none.FailureMessage!.ShouldContain("habilite pelo menos um canal");
    }

    [Fact]
    public void AcceptsOneClaudeHooksSourceWithAbsoluteSocket()
    {
        var hooks = Source("terminal", SourceTypes.ClaudeHooks);
        _validator.Validate(null, TestData.Options(options => options.Sources = [Source("vscode", SourceTypes.AgentHost), hooks])).Succeeded.ShouldBeTrue();

        var result = _validator.Validate(null, TestData.Options(options =>
        {
            options.Sources = [hooks, Source("terminal-2", SourceTypes.ClaudeHooks)];
            options.Hooks.SocketPath = "relativo/hooks.sock";
        }));

        result.Failed.ShouldBeTrue();
        result.FailureMessage!.ShouldContain("somente uma fonte claude-hooks");
        result.FailureMessage.ShouldContain("Hooks:SocketPath");
    }

    [Fact]
    public void AcceptsClaudeCodeSourceAndValidatesItsSection()
    {
        var sources = new[] { Source("vscode", SourceTypes.AgentHost), Source("claude", SourceTypes.ClaudeCode) };
        _validator.Validate(null, TestData.Options(options => options.Sources = [.. sources])).Succeeded.ShouldBeTrue();

        var result = _validator.Validate(null, TestData.Options(options =>
        {
            options.Sources = [.. sources];
            options.ClaudeCode.Executable = " ";
            options.ClaudeCode.SettingSources = "project,everything";
            options.ClaudeCode.StartTimeout = TimeSpan.Zero;
        }));

        result.Failed.ShouldBeTrue();
        result.FailureMessage!.ShouldContain("ClaudeCode:Executable");
        result.FailureMessage.ShouldContain("ClaudeCode:SettingSources");
        result.FailureMessage.ShouldContain("ClaudeCode:StartTimeout");
    }

    [Fact]
    public void RequiresAtLeastOneEnabledSourceAndSkipsAgentHostWhenDisabled()
    {
        var result = _validator.Validate(null, TestData.Options(options =>
        {
            options.Sources = [Source("vscode", SourceTypes.AgentHost, enabled: false)];
            options.AgentHost.Endpoint = "ws://10.0.0.5:1/";
        }));

        result.Failed.ShouldBeTrue();
        result.FailureMessage!.ShouldContain("habilite pelo menos uma fonte");
        result.FailureMessage.ShouldNotContain("AgentHost:Endpoint");
    }

    private static SourceOptions Source(string name, string type, bool enabled = true) =>
        new() { Name = name, Type = type, Enabled = enabled };

    [Fact]
    public void ContinuationRequiresInfoBranch()
    {
        var withoutBranch = _validator.Validate(null, TestData.Options(options => options.Cards.Continuation = true));
        var withBranch = _validator.Validate(null, TestData.Options(options =>
        {
            options.Cards.Continuation = true;
            options.Workflow.InfoBranch = true;
        }));

        withoutBranch.Failed.ShouldBeTrue();
        withoutBranch.FailureMessage!.ShouldContain("InfoBranch");
        withBranch.Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData(4)]
    [InlineData(60 * 24 * 8)]
    public void RejectsComposerTimeToLiveOutOfRange(int minutes)
    {
        _validator.Validate(null, TestData.Options(options => options.Workflow.ComposerTimeToLive = TimeSpan.FromMinutes(minutes)))
            .Failed.ShouldBeTrue();
    }
}
