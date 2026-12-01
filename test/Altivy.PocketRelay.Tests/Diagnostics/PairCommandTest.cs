using Altivy.PocketRelay.Host.Diagnostics;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Diagnostics;

[Trait("Category", "Unit")]
public sealed class PairCommandTest : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pocketrelay-pair-");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public async Task IssuesCodeForDefaultChannelAndRefusesUnknownChannel()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        PairCommand.IsRequested(["--pair"]).ShouldBeTrue();
        (await PairCommand.RunAsync(Args("--pair"), output, error, CancellationToken.None)).ShouldBe(0);
        output.ToString().ShouldMatch(@"Código de pareamento do canal teams: \d{8}");
        output.ToString().ShouldContain("/parear ");

        (await PairCommand.RunAsync(Args("--pair", "telegram"), output, error, CancellationToken.None)).ShouldBe(2);
        error.ToString().ShouldContain("Canais habilitados: teams");
    }

    private string[] Args(params string[] command) =>
    [
        .. command,
        "--Relay:CorrelationKeyFile=/secrets/correlation.key",
        "--Relay:Agents:0:Name=claude",
        "--Relay:Agents:0:Type=claude-code",
        $"--Relay:Persistence:DatabaseFile={Path.Combine(_folder.FullName, "relay.db")}",
    ];
}
