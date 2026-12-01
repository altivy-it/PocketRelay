using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Altivy.PocketRelay.Application.Agents;

/// <summary>Como iniciar o CLI de um agente: executavel, pasta de trabalho e argumentos (sem shell).</summary>
internal sealed record AgentLaunch(string Executable, string Folder, IReadOnlyList<string> Arguments);

/// <summary>Processo de um agente visto pelo conector: linhas JSON na entrada e na saida (stdio).</summary>
internal interface IAgentProcess : IAsyncDisposable
{
    /// <summary>Linhas da saida padrao ate o processo fechar a saida.</summary>
    IAsyncEnumerable<string> ReadLinesAsync(CancellationToken cancellationToken);

    Task WriteLineAsync(string line, CancellationToken cancellationToken);

    /// <summary>Fecha a entrada padrao; o CLI termina o turno atual e sai.</summary>
    void CloseInput();

    /// <summary>Aguarda a saida do processo; <see langword="false"/> quando o prazo acaba antes.</summary>
    Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>Encerra o processo e seus filhos.</summary>
    void Kill();

    int? ExitCode { get; }
}

internal interface IAgentProcessFactory
{
    IAgentProcess Start(AgentLaunch launch);
}

internal sealed partial class AgentProcessFactory(ILoggerFactory loggers) : IAgentProcessFactory
{
    public IAgentProcess Start(AgentLaunch launch)
    {
        var info = new ProcessStartInfo(launch.Executable)
        {
            WorkingDirectory = launch.Folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in launch.Arguments)
            info.ArgumentList.Add(argument);

        var process = Process.Start(info) ?? throw new InvalidOperationException($"O processo {launch.Executable} nao iniciou.");
        return new AgentProcess(process, loggers.CreateLogger<AgentProcess>());
    }
}

/// <summary>Processo real; a saida de erro e drenada para o log (nivel Debug) para nao bloquear o CLI.</summary>
internal sealed partial class AgentProcess : IAgentProcess
{
    private readonly Process _process;
    private readonly ILogger<AgentProcess> _logger;
    private readonly Task _stderr;

    public AgentProcess(Process process, ILogger<AgentProcess> logger)
    {
        _process = process;
        _logger = logger;
        _stderr = Task.Run(DrainErrorsAsync);
    }

    public int? ExitCode => _process.HasExited ? _process.ExitCode : null;

    public async IAsyncEnumerable<string> ReadLinesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (await _process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
            yield return line;
    }

    public async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        await _process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken);
        await _process.StandardInput.FlushAsync(cancellationToken);
    }

    public void CloseInput() => _process.StandardInput.Close();

    public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await _process.WaitForExitAsync(deadline.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public void Kill()
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Ja terminou.
        }
    }

    public async ValueTask DisposeAsync()
    {
        Kill();
        await _stderr.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _process.Dispose();
    }

    private async Task DrainErrorsAsync()
    {
        while (await _process.StandardError.ReadLineAsync() is { } line)
            LogStandardError(line);
    }

    [LoggerMessage(EventId = 3101, Level = LogLevel.Debug, Message = "stderr do agente: {Line}")]
    private partial void LogStandardError(string line);
}
