using System.Globalization;
using System.Text.RegularExpressions;
using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Sessions;
using Altivy.PocketRelay.Domain.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Persistence.Sqlite;

/// <summary>
/// Sessoes e vinculos em SQLite, num arquivo privado do usuario (pasta <c>0700</c>, arquivo <c>0600</c>).
/// O esquema e versionado por <c>PRAGMA user_version</c> e aplicado na primeira abertura.
/// </summary>
internal sealed partial class SqliteSessionStore(IOptions<RelayOptions> options) : ISessionStore, ISessionLabels, IChannelStateStore, IIdentityStore, IDisposable
{
    internal const int SchemaVersion = 4;

    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const string Columns = "id, agent, folder, owner, status, agent_session_id, created_at, updated_at, mirror_all";

    private readonly string _path = options.Value.Persistence.ResolveDatabaseFile();
    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _labels = new(StringComparer.Ordinal);
    private bool _schemaReady;

    internal string DatabaseFile => _path;

    public void Dispose() => _schemaGate.Dispose();

    public async Task SaveAsync(AgentSession session, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO sessions ({Columns})
            VALUES ($id, $agent, $folder, $owner, $status, $agentSessionId, $createdAt, $updatedAt, $mirrorAll)
            ON CONFLICT(id) DO UPDATE SET
              agent = excluded.agent, folder = excluded.folder, owner = excluded.owner, status = excluded.status,
              agent_session_id = excluded.agent_session_id, updated_at = excluded.updated_at, mirror_all = excluded.mirror_all
            """;
        _ = command.Parameters.AddWithValue("$id", session.Id);
        _ = command.Parameters.AddWithValue("$agent", session.Agent);
        _ = command.Parameters.AddWithValue("$folder", session.Folder);
        _ = command.Parameters.AddWithValue("$owner", (int)session.Owner);
        _ = command.Parameters.AddWithValue("$status", (int)session.Status);
        _ = command.Parameters.AddWithValue("$agentSessionId", (object?)session.AgentSessionId ?? DBNull.Value);
        _ = command.Parameters.AddWithValue("$createdAt", Format(session.CreatedAt));
        _ = command.Parameters.AddWithValue("$updatedAt", Format(session.UpdatedAt));
        _ = command.Parameters.AddWithValue("$mirrorAll", session.MirrorAll ? 1 : 0);
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
        _labels[session.Id] = session.Label;
    }

    public string Describe(string sessionId)
    {
        if (_labels.TryGetValue(sessionId, out var label))
            return label;

        var session = GetAsync(sessionId, CancellationToken.None).GetAwaiter().GetResult();
        return session is null
            ? sessionId[..Math.Min(sessionId.Length, AgentSession.ShortIdLength)]
            : _labels.GetOrAdd(sessionId, session.Label);
    }

    public async Task<AgentSession?> GetAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM sessions WHERE id = $id";
        _ = command.Parameters.AddWithValue("$id", id);
        var sessions = await ReadSessionsAsync(command, cancellationToken);
        return sessions.Count == 1 ? sessions[0] : null;
    }

    public async Task<AgentSession?> FindAsync(string idOrPrefix, CancellationToken cancellationToken)
    {
        var prefix = idOrPrefix.Trim().ToLowerInvariant();
        if (!IdPrefixPattern().IsMatch(prefix))
            return null;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // O padrao ja garante somente [0-9a-f]; LIMIT 2 basta para detectar ambiguidade.
        command.CommandText = $"SELECT {Columns} FROM sessions WHERE id LIKE $prefix || '%' LIMIT 2";
        _ = command.Parameters.AddWithValue("$prefix", prefix);
        var sessions = await ReadSessionsAsync(command, cancellationToken);
        return sessions.Count == 1 ? sessions[0] : null;
    }

    public async Task<IReadOnlyList<AgentSession>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM sessions ORDER BY updated_at DESC";
        return await ReadSessionsAsync(command, cancellationToken);
    }

    public async Task BindAsync(ConversationBinding binding, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO bindings (channel, conversation_id, session_id, updated_at)
            VALUES ($channel, $conversationId, $sessionId, $updatedAt)
            ON CONFLICT(channel, conversation_id) DO UPDATE SET
              session_id = excluded.session_id, updated_at = excluded.updated_at;
            INSERT INTO follows (channel, conversation_id, session_id, updated_at)
            VALUES ($channel, $conversationId, $sessionId, $updatedAt)
            ON CONFLICT(channel, conversation_id, session_id) DO UPDATE SET updated_at = excluded.updated_at;
            """;
        _ = command.Parameters.AddWithValue("$channel", binding.Channel);
        _ = command.Parameters.AddWithValue("$conversationId", binding.ConversationId);
        _ = command.Parameters.AddWithValue("$sessionId", binding.SessionId);
        _ = command.Parameters.AddWithValue("$updatedAt", Format(binding.UpdatedAt));
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task FollowAsync(ConversationBinding binding, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO follows (channel, conversation_id, session_id, updated_at)
            VALUES ($channel, $conversationId, $sessionId, $updatedAt)
            ON CONFLICT(channel, conversation_id, session_id) DO UPDATE SET updated_at = excluded.updated_at
            """;
        _ = command.Parameters.AddWithValue("$channel", binding.Channel);
        _ = command.Parameters.AddWithValue("$conversationId", binding.ConversationId);
        _ = command.Parameters.AddWithValue("$sessionId", binding.SessionId);
        _ = command.Parameters.AddWithValue("$updatedAt", Format(binding.UpdatedAt));
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM follows WHERE session_id = $sessionId;
            DELETE FROM bindings WHERE session_id = $sessionId;
            DELETE FROM sessions WHERE id = $sessionId;
            SELECT changes();
            """;
        _ = command.Parameters.AddWithValue("$sessionId", sessionId);
        var deleted = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) > 0;
        await transaction.CommitAsync(cancellationToken);
        _ = _labels.TryRemove(sessionId, out _);
        return deleted;
    }

    public async Task<ConversationBinding?> GetBindingAsync(string channel, string conversationId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT channel, conversation_id, session_id, updated_at FROM bindings
            WHERE channel = $channel AND conversation_id = $conversationId
            """;
        _ = command.Parameters.AddWithValue("$channel", channel);
        _ = command.Parameters.AddWithValue("$conversationId", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ConversationBinding(reader.GetString(0), reader.GetString(1), reader.GetString(2), Parse(reader.GetString(3)))
            : null;
    }

    public async Task<IReadOnlyList<ConversationBinding>> GetBindingsAsync(string sessionId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT channel, conversation_id, session_id, MAX(updated_at) FROM (
              SELECT channel, conversation_id, session_id, updated_at FROM bindings WHERE session_id = $sessionId
              UNION ALL
              SELECT channel, conversation_id, session_id, updated_at FROM follows WHERE session_id = $sessionId)
            GROUP BY channel, conversation_id ORDER BY channel, conversation_id
            """;
        _ = command.Parameters.AddWithValue("$sessionId", sessionId);
        var bindings = new List<ConversationBinding>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            bindings.Add(new ConversationBinding(reader.GetString(0), reader.GetString(1), reader.GetString(2), Parse(reader.GetString(3))));

        return bindings;
    }

    public async Task<IReadOnlyList<string>> GetFollowedAsync(string channel, string conversationId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT session_id FROM (
              SELECT session_id, updated_at FROM follows WHERE channel = $channel AND conversation_id = $conversationId
              UNION ALL
              SELECT session_id, updated_at FROM bindings WHERE channel = $channel AND conversation_id = $conversationId)
            GROUP BY session_id ORDER BY MAX(updated_at) DESC
            """;
        _ = command.Parameters.AddWithValue("$channel", channel);
        _ = command.Parameters.AddWithValue("$conversationId", conversationId);
        var sessions = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            sessions.Add(reader.GetString(0));

        return sessions;
    }

    public async Task<string?> GetStateAsync(string channel, string key, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM channel_state WHERE channel = $channel AND key = $key";
        _ = command.Parameters.AddWithValue("$channel", channel);
        _ = command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task SetStateAsync(string channel, string key, string value, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO channel_state (channel, key, value, updated_at) VALUES ($channel, $key, $value, $updatedAt)
            ON CONFLICT(channel, key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at
            """;
        _ = command.Parameters.AddWithValue("$channel", channel);
        _ = command.Parameters.AddWithValue("$key", key);
        _ = command.Parameters.AddWithValue("$value", value);
        _ = command.Parameters.AddWithValue("$updatedAt", Format(DateTimeOffset.UtcNow));
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteStateAsync(string channel, string key, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM channel_state WHERE channel = $channel AND key = $key";
        _ = command.Parameters.AddWithValue("$channel", channel);
        _ = command.Parameters.AddWithValue("$key", key);
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PairedIdentity>> ListIdentitiesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT channel, user_id, tenant_id, paired_at FROM identities ORDER BY paired_at";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var identities = new List<PairedIdentity>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var tenant = reader.GetString(2);
            identities.Add(new PairedIdentity(
                new ChannelIdentity(reader.GetString(0), reader.GetString(1), tenant.Length == 0 ? null : tenant),
                Parse(reader.GetString(3))));
        }

        return identities;
    }

    public async Task AddIdentityAsync(PairedIdentity identity, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO identities (channel, user_id, tenant_id, paired_at) VALUES ($channel, $userId, $tenantId, $pairedAt)
            ON CONFLICT(channel, user_id, tenant_id) DO UPDATE SET paired_at = excluded.paired_at
            """;
        AddIdentity(command, identity.Identity);
        _ = command.Parameters.AddWithValue("$pairedAt", Format(identity.PairedAt));
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> RemoveIdentityAsync(ChannelIdentity identity, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM identities WHERE channel = $channel AND user_id = $userId AND tenant_id = $tenantId";
        AddIdentity(command, identity);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static void AddIdentity(SqliteCommand command, ChannelIdentity identity)
    {
        _ = command.Parameters.AddWithValue("$channel", identity.Channel);
        _ = command.Parameters.AddWithValue("$userId", identity.UserId.Trim().ToLowerInvariant());
        _ = command.Parameters.AddWithValue("$tenantId", identity.TenantId?.Trim().ToLowerInvariant() ?? string.Empty);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        EnsurePrivateFile();
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        return connection;
    }

    // O arquivo nasce 0600 antes de o SQLite abri-lo; o SQLite cria o journal com as mesmas permissoes.
    private void EnsurePrivateFile()
    {
        var directory = Path.GetDirectoryName(_path)!;
        if (!Directory.Exists(directory))
        {
            _ = OperatingSystem.IsWindows()
                ? Directory.CreateDirectory(directory)
                : Directory.CreateDirectory(directory, PrivateDirectory);
        }

        if (File.Exists(_path))
            return;

        var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            create.UnixCreateMode = PrivateFile;

        try
        {
            using var _ = new FileStream(_path, create);
        }
        catch (IOException) when (File.Exists(_path))
        {
            // Criado em paralelo por outra operacao.
        }
    }

    private async Task EnsureSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (_schemaReady)
            return;

        await _schemaGate.WaitAsync(cancellationToken);
        try
        {
            if (_schemaReady)
                return;

            await using var version = connection.CreateCommand();
            version.CommandText = "PRAGMA user_version";
            var current = Convert.ToInt32(await version.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            if (current > SchemaVersion)
                throw new InvalidOperationException($"Banco do Relay na versao {current}, mais nova que a suportada ({SchemaVersion}).");

            if (current < 1)
            {
                await using var create = connection.CreateCommand();
                create.CommandText = """
                    CREATE TABLE sessions (
                      id TEXT PRIMARY KEY,
                      agent TEXT NOT NULL,
                      folder TEXT NOT NULL,
                      owner INTEGER NOT NULL,
                      status INTEGER NOT NULL,
                      agent_session_id TEXT,
                      created_at TEXT NOT NULL,
                      updated_at TEXT NOT NULL);
                    CREATE INDEX sessions_updated_at ON sessions (updated_at);
                    CREATE TABLE bindings (
                      channel TEXT NOT NULL,
                      conversation_id TEXT NOT NULL,
                      session_id TEXT NOT NULL REFERENCES sessions (id),
                      updated_at TEXT NOT NULL,
                      PRIMARY KEY (channel, conversation_id));
                    PRAGMA user_version = 1;
                    """;
                _ = await create.ExecuteNonQueryAsync(cancellationToken);
            }

            if (current < 2)
            {
                await using var upgrade = connection.CreateCommand();
                upgrade.CommandText = """
                    CREATE TABLE channel_state (
                      channel TEXT NOT NULL,
                      key TEXT NOT NULL,
                      value TEXT NOT NULL,
                      updated_at TEXT NOT NULL,
                      PRIMARY KEY (channel, key));
                    PRAGMA user_version = 2;
                    """;
                _ = await upgrade.ExecuteNonQueryAsync(cancellationToken);
            }

            if (current < 3)
            {
                await using var upgrade = connection.CreateCommand();
                upgrade.CommandText = """
                    CREATE TABLE identities (
                      channel TEXT NOT NULL,
                      user_id TEXT NOT NULL,
                      tenant_id TEXT NOT NULL,
                      paired_at TEXT NOT NULL,
                      PRIMARY KEY (channel, user_id, tenant_id));
                    PRAGMA user_version = 3;
                    """;
                _ = await upgrade.ExecuteNonQueryAsync(cancellationToken);
            }

            if (current < 4)
            {
                // A coluna pode já existir: um banco v4 rebaixado para v3 (o SQLite 3.34 não tem DROP COLUMN)
                // continua legível pela versão anterior, que ignora a coluna.
                await using var probe = connection.CreateCommand();
                probe.CommandText = "SELECT COUNT(*) FROM pragma_table_info('sessions') WHERE name = 'mirror_all'";
                var exists = Convert.ToInt32(await probe.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0;
                if (!exists)
                {
                    await using var column = connection.CreateCommand();
                    column.CommandText = "ALTER TABLE sessions ADD COLUMN mirror_all INTEGER NOT NULL DEFAULT 0";
                    _ = await column.ExecuteNonQueryAsync(cancellationToken);
                }

                await using var upgrade = connection.CreateCommand();
                upgrade.CommandText = "PRAGMA user_version = 4";
                _ = await upgrade.ExecuteNonQueryAsync(cancellationToken);
            }

            // Tabela só aditiva (S7-03), sem mudar user_version: as versões anteriores a ignoram e o
            // rollback continua abrindo o banco.
            await using var follows = connection.CreateCommand();
            follows.CommandText = """
                CREATE TABLE IF NOT EXISTS follows (
                  channel TEXT NOT NULL,
                  conversation_id TEXT NOT NULL,
                  session_id TEXT NOT NULL REFERENCES sessions (id),
                  updated_at TEXT NOT NULL,
                  PRIMARY KEY (channel, conversation_id, session_id))
                """;
            _ = await follows.ExecuteNonQueryAsync(cancellationToken);
            _schemaReady = true;
        }
        finally
        {
            _ = _schemaGate.Release();
        }
    }

    private static async Task<IReadOnlyList<AgentSession>> ReadSessionsAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var sessions = new List<AgentSession>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sessions.Add(new AgentSession(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                (SessionOwner)reader.GetInt32(3),
                (SessionStatus)reader.GetInt32(4),
                await reader.IsDBNullAsync(5, cancellationToken) ? null : reader.GetString(5),
                Parse(reader.GetString(6)),
                Parse(reader.GetString(7)))
            {
                MirrorAll = reader.GetInt32(8) != 0,
            });
        }

        return sessions;
    }

    // Formato ISO 8601 em UTC com precisao fixa: a ordenacao textual coincide com a temporal.
    private static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    [GeneratedRegex("^[0-9a-f]{4,32}$")]
    private static partial Regex IdPrefixPattern();
}
