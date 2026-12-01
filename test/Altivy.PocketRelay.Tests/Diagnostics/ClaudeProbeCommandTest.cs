using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Host.Diagnostics;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Diagnostics;

[Trait("Category", "Unit")]
public sealed class ClaudeProbeCommandTest
{
    [Fact]
    public async Task MissingOrUnknownFolderIsUsageError()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        ClaudeProbeCommand.IsRequested(["--probe-claude"]).ShouldBeTrue();
        (await ClaudeProbeCommand.RunAsync(["--probe-claude"], output, error, CancellationToken.None)).ShouldBe(2);
        (await ClaudeProbeCommand.RunAsync(["--probe-claude", "/nao/existe/pocket-relay"], output, error, CancellationToken.None)).ShouldBe(2);
        error.ToString().ShouldContain("Uso: --probe-claude");
    }

    [Fact]
    public void DescribesEventsForTheTerminal()
    {
        var at = DateTimeOffset.UnixEpoch;

        ClaudeProbeCommand.Describe(new AgentText("s", at, "feito", Final: true)).ShouldBe("[texto final] feito");
        ClaudeProbeCommand.Describe(new ToolActivity("s", at, "Write", "ok", ToolActivityStatus.Failed)).ShouldBe("[ferramenta Failed] Write: ok");
        ClaudeProbeCommand.Describe(new AgentError("s", at, "falhou")).ShouldBe("[erro] falhou");
    }
}
