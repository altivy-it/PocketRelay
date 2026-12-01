using Altivy.PocketRelay.Channels.Teams;
using Altivy.PocketRelay.Host.Diagnostics;
using Altivy.PocketRelay.Persistence.Sqlite;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Diagnostics;

[Trait("Category", "Unit")]
public sealed class NewCardCommandTest : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pocketrelay-card-");

    private string Database => Path.Combine(_folder.FullName, "relay.db");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public async Task DiscardsOpenComposerRecord()
    {
        using var store = new SqliteSessionStore(TestData.Wrap(TestData.Options(options => options.Persistence.DatabaseFile = Database)));
        await store.SetStateAsync("teams", TeamsComposerService.StateKey, "{}", CancellationToken.None);
        using var output = new StringWriter();
        using var error = new StringWriter();

        NewCardCommand.IsRequested(["--novo-cartao"]).ShouldBeTrue();
        (await NewCardCommand.RunAsync(Args(), output, error, CancellationToken.None)).ShouldBe(0);
        output.ToString().ShouldContain("descartado");
        (await store.GetStateAsync("teams", TeamsComposerService.StateKey, CancellationToken.None)).ShouldBeNull();

        using var again = new StringWriter();
        (await NewCardCommand.RunAsync(Args(), again, error, CancellationToken.None)).ShouldBe(0);
        again.ToString().ShouldContain("Nenhum cartão de composição aberto");
    }

    private string[] Args() =>
    [
        "--novo-cartao",
        "--Relay:CorrelationKeyFile=/secrets/correlation.key",
        "--Relay:Agents:0:Name=claude",
        "--Relay:Agents:0:Type=claude-code",
        $"--Relay:Persistence:DatabaseFile={Database}",
    ];
}
