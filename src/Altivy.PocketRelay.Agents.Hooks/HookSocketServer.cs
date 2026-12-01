using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Altivy.PocketRelay.Application.Configuration;
using Altivy.PocketRelay.Application.Conversation;
using Altivy.PocketRelay.Application.Presence;
using Microsoft.Extensions.Options;

namespace Altivy.PocketRelay.Agents.Hooks;

/// <summary>A fonte <c>claude-hooks</c> habilitada em <c>Relay:Sources</c>, se houver.</summary>
internal sealed class TerminalHookSources
{
    public TerminalHookSources(
        IPresenceState presence,
        IConversationBus bus,
        TimeProvider timeProvider,
        IOptions<RelayOptions> options,
        ILoggerFactory loggers)
    {
        var relay = options.Value;
        var source = relay.EffectiveAgents()
            .FirstOrDefault(item => item.Enabled && string.Equals(item.Type, SourceTypes.ClaudeHooks, StringComparison.Ordinal));
        Source = source is null
            ? null
            : new TerminalHookSource(source.Name, presence, bus, timeProvider, relay.RequestTimeToLive, loggers.CreateLogger<TerminalHookSource>());
        SocketPath = relay.Hooks.ResolveSocketPath();
    }

    public TerminalHookSource? Source { get; }

    public string SocketPath { get; }
}

/// <summary>
/// Socket Unix dos hooks: pasta <c>0700</c>, socket <c>0600</c> e somente clientes do mesmo usuário
/// (<c>SO_PEERCRED</c>). Uma linha JSON por conexão; a resposta sai quando a fonte decide.
/// </summary>
internal sealed partial class HookSocketServer(TerminalHookSources sources, ILogger<HookSocketServer> logger) : BackgroundService
{
    private readonly ILogger<HookSocketServer> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Socket Unix com permissões POSIX: somente Linux/macOS.
        if (sources.Source is not { } source || OperatingSystem.IsWindows())
            return;

        using var listener = Bind(sources.SocketPath);
        LogListening(sources.SocketPath);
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
            var line = await ReadLineAsync(stream, stoppingToken);
            var request = line is null ? null : HookProtocol.ParseRequest(line);
            if (request is null)
            {
                LogInvalidRequest();
                await WriteAsync(stream, HookResponse.None, stoppingToken);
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

    private static async Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        while (buffer.Length < HookProtocol.MaxRequestBytes)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var read = await stream.ReadAsync(chunk, timeout.Token);
            if (read == 0)
                return null;

            var newline = Array.IndexOf(chunk, (byte)'\n', 0, read);
            await buffer.WriteAsync(chunk.AsMemory(0, newline >= 0 ? newline : read), cancellationToken);
            if (newline >= 0)
                return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }

        return null;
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

internal static partial class NativeMethods
{
    [LibraryImport("libc", EntryPoint = "getuid")]
    internal static partial uint GetUid();
}
