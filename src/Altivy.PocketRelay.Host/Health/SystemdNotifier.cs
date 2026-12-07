using System.Net.Sockets;
using System.Text;

namespace Altivy.PocketRelay.Host.Health;

/// <summary>Envia mensagens ao systemd (<c>sd_notify</c>), ou não faz nada fora de uma unidade <c>Type=notify</c>.</summary>
internal interface ISystemdNotifier
{
    /// <summary>Há um gerente para avisar (<c>NOTIFY_SOCKET</c>).</summary>
    bool Enabled { get; }

    /// <summary>Intervalo do watchdog pedido pela unidade (<c>WatchdogSec</c>), se houver.</summary>
    TimeSpan? WatchdogInterval { get; }

    void Notify(string state);
}

/// <summary>
/// <c>sd_notify</c> sem libsystemd: um datagrama no socket Unix de <c>NOTIFY_SOCKET</c> (caminho ou,
/// com <c>@</c>, espaço abstrato). Usado com <c>Type=notify</c> e <c>WatchdogSec</c> na unidade.
/// </summary>
internal sealed class SystemdNotifier : ISystemdNotifier
{
    private readonly string? _socket;

    public SystemdNotifier()
        : this(Environment.GetEnvironmentVariable("NOTIFY_SOCKET"), Environment.GetEnvironmentVariable("WATCHDOG_USEC"), Environment.GetEnvironmentVariable("WATCHDOG_PID"))
    {
    }

    internal SystemdNotifier(string? socket, string? watchdogMicroseconds, string? watchdogPid)
    {
        _socket = socket is { Length: > 0 } ? socket : null;
        var forThisProcess = watchdogPid is not { Length: > 0 } || watchdogPid == Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        WatchdogInterval = forThisProcess && long.TryParse(watchdogMicroseconds, out var microseconds) && microseconds > 0
            ? TimeSpan.FromMicroseconds(microseconds)
            : null;
    }

    public bool Enabled => _socket is not null;

    public TimeSpan? WatchdogInterval { get; }

    public void Notify(string state)
    {
        if (_socket is null)
            return;

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            var path = _socket.StartsWith('@') ? "\0" + _socket[1..] : _socket;
            _ = socket.SendTo(Encoding.UTF8.GetBytes(state), new UnixDomainSocketEndPoint(path));
        }
        catch (SocketException)
        {
            // O systemd é só avisado; a falha do aviso não para o Relay (o watchdog, se houver, reinicia).
        }
    }
}
