using Altivy.PocketRelay.Domain.Sessions;
using Altivy.PocketRelay.Persistence.Sqlite;
using Microsoft.Data.Sqlite;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Persistence;

[Trait("Category", "Unit")]
public sealed class SqliteSessionStoreTest : IDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pocketrelay-db-");
    private readonly string _file;

    public SqliteSessionStoreTest() => _file = Path.Combine(_root.FullName, "dados", "pocketrelay.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }

    [Fact]
    public async Task CreatesPrivateDirectoryAndFileBeforeUse()
    {
        using var store = Store();

        _ = await store.ListAsync(CancellationToken.None);

        File.Exists(_file).ShouldBeTrue();
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(_file).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(Path.GetDirectoryName(_file)!)
                .ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task SavesUpdatesAndReadsSessions()
    {
        using var store = Store();
        var session = AgentSession.Create("claude", "/home/u/projetos/api", s_now);

        await store.SaveAsync(session, CancellationToken.None);
        var updated = session with { Status = SessionStatus.Busy, AgentSessionId = "claude-abc", UpdatedAt = s_now.AddMinutes(1) };
        await store.SaveAsync(updated, CancellationToken.None);

        (await store.GetAsync(session.Id, CancellationToken.None)).ShouldBe(updated);
        (await store.GetAsync("nao-existe", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task FindsByShortIdButNotWhenAmbiguousOrInvalid()
    {
        using var store = Store();
        var first = AgentSession.Create("claude", "/a", s_now) with { Id = "abcd1111" + new string('0', 24) };
        var second = AgentSession.Create("claude", "/b", s_now) with { Id = "abcd2222" + new string('0', 24) };
        await store.SaveAsync(first, CancellationToken.None);
        await store.SaveAsync(second, CancellationToken.None);

        (await store.FindAsync("ABCD1111", CancellationToken.None))!.Id.ShouldBe(first.Id);
        (await store.FindAsync(first.Id, CancellationToken.None))!.Id.ShouldBe(first.Id);
        (await store.FindAsync("abcd", CancellationToken.None)).ShouldBeNull();
        (await store.FindAsync("ab", CancellationToken.None)).ShouldBeNull();
        (await store.FindAsync("abcd%", CancellationToken.None)).ShouldBeNull();
        (await store.FindAsync("' OR 1=1 --", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task ListsMostRecentFirst()
    {
        using var store = Store();
        var old = AgentSession.Create("claude", "/a", s_now);
        var recent = AgentSession.Create("claude", "/b", s_now) with { UpdatedAt = s_now.AddHours(1) };
        await store.SaveAsync(old, CancellationToken.None);
        await store.SaveAsync(recent, CancellationToken.None);

        (await store.ListAsync(CancellationToken.None)).Select(session => session.Id).ShouldBe([recent.Id, old.Id]);
    }

    [Fact]
    public async Task BindingReplacesActiveSessionOfConversation()
    {
        using var store = Store();
        var first = AgentSession.Create("claude", "/a", s_now);
        var second = AgentSession.Create("claude", "/b", s_now);
        await store.SaveAsync(first, CancellationToken.None);
        await store.SaveAsync(second, CancellationToken.None);

        await store.BindAsync(new ConversationBinding("teams", "chat-1", first.Id, s_now), CancellationToken.None);
        await store.BindAsync(new ConversationBinding("teams", "chat-1", second.Id, s_now.AddMinutes(5)), CancellationToken.None);

        (await store.GetBindingAsync("teams", "chat-1", CancellationToken.None))
            .ShouldBe(new ConversationBinding("teams", "chat-1", second.Id, s_now.AddMinutes(5)));
        (await store.GetBindingAsync("teams", "chat-2", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task BindingsAreListedBySession()
    {
        using var store = Store();
        var first = AgentSession.Create("claude", "/a", s_now);
        var second = AgentSession.Create("claude", "/b", s_now);
        await store.SaveAsync(first, CancellationToken.None);
        await store.SaveAsync(second, CancellationToken.None);
        await store.BindAsync(new ConversationBinding("teams", "chat-2", first.Id, s_now), CancellationToken.None);
        await store.BindAsync(new ConversationBinding("teams", "chat-1", first.Id, s_now), CancellationToken.None);
        await store.BindAsync(new ConversationBinding("teams", "chat-3", second.Id, s_now), CancellationToken.None);

        (await store.GetBindingsAsync(first.Id, CancellationToken.None)).Select(binding => binding.ConversationId).ShouldBe(["chat-1", "chat-2"]);
        (await store.GetBindingsAsync("nenhuma", CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task BindingToUnknownSessionIsRejected()
    {
        using var store = Store();

        _ = await Should.ThrowAsync<SqliteException>(() =>
            store.BindAsync(new ConversationBinding("teams", "chat-1", "inexistente", s_now), CancellationToken.None));
    }

    [Fact]
    public async Task DataSurvivesReopeningTheDatabase()
    {
        var session = AgentSession.Create("claude", "/a", s_now);
        using (var store = Store())
        {
            await store.SaveAsync(session, CancellationToken.None);
            await store.BindAsync(new ConversationBinding("teams", "chat-1", session.Id, s_now), CancellationToken.None);
        }

        SqliteConnection.ClearAllPools();
        using var reopened = Store();

        (await reopened.GetAsync(session.Id, CancellationToken.None)).ShouldBe(session);
        (await reopened.GetBindingAsync("teams", "chat-1", CancellationToken.None))!.SessionId.ShouldBe(session.Id);
    }

    [Fact]
    public async Task ChannelStateIsSetReplacedReadAndDeleted()
    {
        using var store = Store();

        await store.SetStateAsync("teams", "composer", "um", CancellationToken.None);
        await store.SetStateAsync("teams", "composer", "dois", CancellationToken.None);

        (await store.GetStateAsync("teams", "composer", CancellationToken.None)).ShouldBe("dois");
        (await store.GetStateAsync("teams", "outro", CancellationToken.None)).ShouldBeNull();
        await store.DeleteStateAsync("teams", "composer", CancellationToken.None);
        (await store.GetStateAsync("teams", "composer", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task VersionOneDatabaseIsUpgradedKeepingSessions()
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        await using (var connection = new SqliteConnection($"Data Source={_file}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE sessions (id TEXT PRIMARY KEY, agent TEXT NOT NULL, folder TEXT NOT NULL, owner INTEGER NOT NULL,
                  status INTEGER NOT NULL, agent_session_id TEXT, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
                CREATE TABLE bindings (channel TEXT NOT NULL, conversation_id TEXT NOT NULL, session_id TEXT NOT NULL REFERENCES sessions (id),
                  updated_at TEXT NOT NULL, PRIMARY KEY (channel, conversation_id));
                INSERT INTO sessions VALUES ('aaaabbbbccccddddeeeeffff00001111', 'claude', '/a', 1, 2, NULL,
                  '2026-11-30T12:00:00.0000000Z', '2026-11-30T12:00:00.0000000Z');
                PRAGMA user_version = 1;
                """;
            _ = await command.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        using var store = Store();

        var upgraded = (await store.GetAsync("aaaabbbbccccddddeeeeffff00001111", CancellationToken.None))!;
        upgraded.Agent.ShouldBe("claude");
        upgraded.MirrorAll.ShouldBeFalse();
        await store.SetStateAsync("teams", "composer", "x", CancellationToken.None);
        (await store.GetStateAsync("teams", "composer", CancellationToken.None)).ShouldBe("x");
    }

    [Fact]
    public async Task MirrorModeIsSavedAndUpdated()
    {
        using var store = Store();
        var session = AgentSession.Create("vscode", "/a", DateTimeOffset.UnixEpoch) with { AgentSessionId = "ahp-chat:/x", MirrorAll = true };

        await store.SaveAsync(session, CancellationToken.None);
        (await store.GetAsync(session.Id, CancellationToken.None))!.MirrorAll.ShouldBeTrue();

        await store.SaveAsync(session with { MirrorAll = false }, CancellationToken.None);
        (await store.GetAsync(session.Id, CancellationToken.None)).ShouldBe(session with { MirrorAll = false });
    }

    [Fact]
    public async Task VersionFourDowngradedToThreeUpgradesAgainKeepingMirror()
    {
        var session = AgentSession.Create("vscode", "/a", DateTimeOffset.UnixEpoch) with { MirrorAll = true };
        using (var store = Store())
            await store.SaveAsync(session, CancellationToken.None);

        await using (var connection = new SqliteConnection($"Data Source={_file}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 3";
            _ = await command.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        using var reopened = Store();
        (await reopened.GetAsync(session.Id, CancellationToken.None))!.MirrorAll.ShouldBeTrue();
    }

    [Fact]
    public async Task NewerSchemaIsRefused()
    {
        using (var store = Store())
            _ = await store.ListAsync(CancellationToken.None);

        await using (var connection = new SqliteConnection($"Data Source={_file}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 99";
            _ = await command.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        using var reopened = Store();
        _ = await Should.ThrowAsync<InvalidOperationException>(() => reopened.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ConversationKeepsFollowingSessionsAfterAnotherBecomesActive()
    {
        using var store = Store();
        var api = AgentSession.Create("claude", "/home/u/projetos/api", s_now);
        var web = AgentSession.Create("copilot", "/home/u/projetos/web/", s_now);
        var other = AgentSession.Create("claude", "/home/u/projetos/docs", s_now);
        foreach (var session in new[] { api, web, other })
            await store.SaveAsync(session, CancellationToken.None);

        await store.BindAsync(new ConversationBinding("teams", "chat-1", api.Id, s_now), CancellationToken.None);
        await store.BindAsync(new ConversationBinding("teams", "chat-1", web.Id, s_now.AddMinutes(1)), CancellationToken.None);
        await store.FollowAsync(new ConversationBinding("teams", "chat-2", api.Id, s_now.AddMinutes(2)), CancellationToken.None);

        (await store.GetBindingAsync("teams", "chat-1", CancellationToken.None))!.SessionId.ShouldBe(web.Id);
        (await store.GetBindingsAsync(api.Id, CancellationToken.None)).Select(binding => binding.ConversationId).ShouldBe(["chat-1", "chat-2"]);
        (await store.GetFollowedAsync("teams", "chat-1", CancellationToken.None)).ShouldBe([web.Id, api.Id]);
        (await store.GetFollowedAsync("teams", "chat-2", CancellationToken.None)).ShouldBe([api.Id]);
        (await store.GetBindingAsync("teams", "chat-2", CancellationToken.None)).ShouldBeNull();

        store.Describe(web.Id).ShouldBe($"web · copilot · {web.ShortId}");
        using var reopened = Store();
        reopened.Describe(api.Id).ShouldBe($"api · claude · {api.ShortId}");
        reopened.Describe("ffffffff0000").ShouldBe("ffffffff");
    }

    [Fact]
    public async Task DeleteRemovesTheSessionWithItsBindingsAndFollows()
    {
        using var store = Store();
        var api = AgentSession.Create("claude", "/home/u/projetos/api", s_now);
        var web = AgentSession.Create("claude", "/home/u/projetos/web", s_now);
        await store.SaveAsync(api, CancellationToken.None);
        await store.SaveAsync(web, CancellationToken.None);
        await store.BindAsync(new ConversationBinding("teams", "chat-1", web.Id, s_now), CancellationToken.None);
        await store.BindAsync(new ConversationBinding("teams", "chat-1", api.Id, s_now.AddMinutes(1)), CancellationToken.None);
        await store.FollowAsync(new ConversationBinding("teams", "chat-2", api.Id, s_now), CancellationToken.None);
        _ = store.Describe(api.Id);

        (await store.DeleteAsync(api.Id, CancellationToken.None)).ShouldBeTrue();
        (await store.DeleteAsync(api.Id, CancellationToken.None)).ShouldBeFalse();

        (await store.GetAsync(api.Id, CancellationToken.None)).ShouldBeNull();
        (await store.GetBindingAsync("teams", "chat-1", CancellationToken.None)).ShouldBeNull();
        (await store.GetBindingsAsync(api.Id, CancellationToken.None)).ShouldBeEmpty();
        (await store.GetFollowedAsync("teams", "chat-1", CancellationToken.None)).ShouldBe([web.Id]);
        (await store.GetFollowedAsync("teams", "chat-2", CancellationToken.None)).ShouldBeEmpty();
        store.Describe(api.Id).ShouldBe(api.ShortId);
    }

    private SqliteSessionStore Store() =>
        new(TestData.Wrap(TestData.Options(options => options.Persistence.DatabaseFile = _file)));
}
