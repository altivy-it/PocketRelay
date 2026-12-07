using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Health;
using Altivy.PocketRelay.Application.Presence;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Agents.Hooks;

/// <summary>A fonte <c>claude-hooks</c> habilitada em <c>Relay:Sources</c>, se houver.</summary>
internal sealed class TerminalHookSources : IDisposable
{
    public TerminalHookSources(
        IPresenceState presence,
        IConversationBus bus,
        TimeProvider timeProvider,
        IOptions<RelayOptions> options,
        ILoggerFactory loggers,
        IChannelSupportProbe? channelSupport = null)
    {
        var relay = options.Value;
        var source = relay.EffectiveAgents()
            .FirstOrDefault(item => item.Enabled && string.Equals(item.Type, SourceTypes.ClaudeHooks, StringComparison.Ordinal));
        if (source is not null)
        {
            if (channelSupport is null)
            {
                _ownedProbe = new ClaudeChannelSupportProbe(
                    relay.ClaudeCode.Executable,
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    timeProvider,
                    loggers.CreateLogger<ClaudeChannelSupportProbe>());
            }

            Source = new TerminalHookSource(
                source.Name, presence, bus, timeProvider, relay.RequestTimeToLive, loggers.CreateLogger<TerminalHookSource>(), channelSupport ?? _ownedProbe!);
        }

        SocketPath = relay.Hooks.ResolveSocketPath();
    }

    private readonly ClaudeChannelSupportProbe? _ownedProbe;

    public TerminalHookSource? Source { get; }

    public string SocketPath { get; }

    public void Dispose() => _ownedProbe?.Dispose();
}

/// <summary>
/// Socket Unix dos hooks: pasta <c>0700</c>, socket <c>0600</c> e somente clientes do mesmo usuário
/// (<c>SO_PEERCRED</c>). Uma linha JSON por conexão; a resposta sai quando a fonte decide.
/// </summary>
internal sealed partial class HookSocketServer(TerminalHookSources sources, ILogger<HookSocketServer> logger, IHealthReporter? health = null) : BackgroundService
{
    private readonly ILogger<HookSocketServer> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Socket Unix com permissões POSIX: somente Linux/macOS.
        if (sources.Source is not { } source || OperatingSystem.IsWindows())
            return;

        using var listener = Bind(sources.SocketPath);
        LogListening(sources.SocketPath);
        health?.Report("hooks", HealthState.Healthy, "socket dos hooks do terminal aberto");
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptAsync(stoppingToken);
                _ = Task.Run(() => ServeAsync(client, source, stoppingToken), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Encerramento do Relay.
        }
        finally
        {
            TryDelete(sources.SocketPath);
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static Socket Bind(string path)
    {
        var folder = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("Hooks:SocketPath sem pasta.");
        _ = Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        TryDelete(path);

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            socket.Listen(16);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Atende um cliente; qualquer falha devolve <c>none</c> ou fecha a conexão (o terminal segue normal).</summary>
    internal async Task ServeAsync(Socket client, TerminalHookSource source, CancellationToken stoppingToken)
    {
        using (client)
        {
            if (!IsSameUser(client))
            {
                LogForeignPeer();
                return;
            }

            await using var stream = new NetworkStream(client, ownsSocket: false);
            var lines = new SocketLines(stream);
            var line = await lines.ReadLineAsync(TimeSpan.FromSeconds(10), stoppingToken);
            var request = line is null ? null : HookProtocol.ParseRequest(line);
            if (request is null)
            {
                LogInvalidRequest();
                await WriteAsync(stream, HookResponse.None, stoppingToken);
                return;
            }

            if (request.Event == HookEvents.ChannelOpen)
            {
                await ServeChannelAsync(source, request, stream, lines, stoppingToken);
                return;
            }

            // Fechar a conexão do lado do cliente cancela a espera pela decisão.
            using var closed = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var watch = WatchCloseAsync(stream, closed);
            var response = await source.HandleAsync(request, closed.Token);
            if (!closed.IsCancellationRequested)
                await WriteAsync(stream, response, stoppingToken);

            await closed.CancelAsync();
            await watch;
        }
    }

    /// <summary>Conexão longa do <c>pocket-relay-hook channel</c>: linhas JSON nos dois sentidos.</summary>
    private static async Task ServeChannelAsync(TerminalHookSource source, HookRequest open, NetworkStream stream, SocketLines lines, CancellationToken stoppingToken)
    {
        using var writeLock = new SemaphoreSlim(1, 1);
        async Task WriteLineAsync(System.Text.Json.Nodes.JsonObject line, CancellationToken cancellationToken)
        {
            await writeLock.WaitAsync(cancellationToken);
            try
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(line.ToJsonString() + "\n"), cancellationToken);
            }
            finally
            {
                _ = writeLock.Release();
            }
        }

        await source.ServeChannelAsync(open, cancellationToken => lines.ReadLineAsync(null, cancellationToken), WriteLineAsync, stoppingToken);
    }

    private static async Task WatchCloseAsync(NetworkStream stream, CancellationTokenSource closed)
    {
        var buffer = new byte[1];
        try
        {
            while (await stream.ReadAsync(buffer, closed.Token) > 0)
            {
                // O cliente não envia nada depois do pedido; bytes extras são ignorados.
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Conexão encerrada.
        }

        if (!closed.IsCancellationRequested)
            await closed.CancelAsync();
    }

    private static async Task WriteAsync(NetworkStream stream, HookResponse response, CancellationToken cancellationToken)
    {
        try
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(HookProtocol.FormatResponse(response) + "\n"), cancellationToken);
        }
        catch (IOException)
        {
            // O cliente já saiu.
        }
    }

    /// <summary>Confere pelo <c>SO_PEERCRED</c> que o cliente roda com o mesmo UID do Relay.</summary>
    internal static bool IsSameUser(Socket client)
    {
        const int solSocket = 1;
        const int soPeerCred = 17;
        Span<byte> credentials = stackalloc byte[12];
        try
        {
            return client.GetRawSocketOption(solSocket, soPeerCred, credentials) == 12
                && BitConverter.ToUInt32(credentials[4..8]) == NativeMethods.GetUid();
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Sem socket antigo.
        }
    }

    [LoggerMessage(EventId = 3211, Level = LogLevel.Information, Message = "Hooks do terminal ouvindo em {SocketPath}.")]
    private partial void LogListening(string socketPath);

    [LoggerMessage(EventId = 3212, Level = LogLevel.Warning, Message = "Conexão de hook de outro usuário recusada.")]
    private partial void LogForeignPeer();

    [LoggerMessage(EventId = 3213, Level = LogLevel.Warning, Message = "Pedido de hook inválido ignorado.")]
    private partial void LogInvalidRequest();
}

/// <summary>Linhas de um socket, guardando o que sobrar depois da quebra para a próxima leitura.</summary>
internal sealed class SocketLines(Stream stream)
{
    private readonly byte[] _chunk = new byte[64 * 1024];
    private byte[] _pending = new byte[64 * 1024];
    private int _length;

    /// <summary>Próxima linha (sem a quebra), ou <see langword="null"/> no fim da conexão ou acima do limite.</summary>
    /// <param name="idle">Prazo de cada leitura; <see langword="null"/> espera sem prazo.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    public async Task<string?> ReadLineAsync(TimeSpan? idle, CancellationToken cancellationToken)
    {
        while (true)
        {
            var newline = Array.IndexOf(_pending, (byte)'\n', 0, _length);
            if (newline >= 0)
            {
                var line = Encoding.UTF8.GetString(_pending, 0, newline);
                _length -= newline + 1;
                Array.Copy(_pending, newline + 1, _pending, 0, _length);
                return line;
            }

            if (_length >= HookProtocol.MaxRequestBytes)
                return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (idle is { } limit)
                timeout.CancelAfter(limit);

            var read = await stream.ReadAsync(_chunk, timeout.Token);
            if (read == 0)
                return null;

            if (_length + read > _pending.Length)
                Array.Resize(ref _pending, Math.Max(_pending.Length * 2, _length + read));

            Array.Copy(_chunk, 0, _pending, _length, read);
            _length += read;
        }
    }
}

internal static partial class NativeMethods
{
    [LibraryImport("libc", EntryPoint = "getuid")]
    internal static partial uint GetUid();
}
