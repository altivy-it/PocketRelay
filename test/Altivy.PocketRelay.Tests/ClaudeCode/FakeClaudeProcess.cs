using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Altivy.PocketRelay.Application.Agents;

namespace Altivy.PocketRelay.Tests.ClaudeCode;

/// <summary>Processo falso: a saida e alimentada pelo teste e cada linha escrita fica registrada.</summary>
internal sealed class FakeClaudeProcess : IAgentProcess
{
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
    private readonly Channel<JsonObject> _written = Channel.CreateUnbounded<JsonObject>();

    /// <summary>Responde sozinho ao <c>initialize</c>, como o CLI real.</summary>
    public bool AnswerInitialize { get; init; } = true;

    public bool InputClosed { get; private set; }

    public bool Killed { get; private set; }

    public int? ExitCode { get; private set; }

    public List<JsonObject> Written { get; } = [];

    public void Emit(string line) => _ = _output.Writer.TryWrite(line);

    public void Exit(int code)
    {
        ExitCode = code;
        _ = _output.Writer.TryComplete();
    }

    /// <summary>Proxima linha escrita pelo conector.</summary>
    public async Task<JsonObject> NextWrittenAsync() =>
        await _written.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    public async IAsyncEnumerable<string> ReadLinesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var line in _output.Reader.ReadAllAsync(cancellationToken))
            yield return line;
    }

    public Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        if (InputClosed)
            throw new IOException("entrada fechada");

        var message = JsonNode.Parse(line)!.AsObject();
        lock (Written)
            Written.Add(message);

        _ = _written.Writer.TryWrite(message);
        if (AnswerInitialize && message["request"]?["subtype"]?.GetValue<string>() == "initialize")
            Emit(new JsonObject
            {
                ["type"] = "control_response",
                ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = message["request_id"]!.DeepClone(), ["response"] = new JsonObject() },
            }.ToJsonString());

        return Task.CompletedTask;
    }

    public void CloseInput()
    {
        InputClosed = true;
        Exit(0);
    }

    public Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult(ExitCode is not null);

    public void Kill()
    {
        // Como o processo real: Kill depois da saida nao tem efeito.
        if (ExitCode is not null)
            return;

        Killed = true;
        Exit(137);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeClaudeProcessFactory : IAgentProcessFactory
{
    public List<AgentLaunch> Launches { get; } = [];

    public List<FakeClaudeProcess> Processes { get; } = [];

    public bool AnswerInitialize { get; set; } = true;

    public IAgentProcess Start(AgentLaunch launch)
    {
        var process = new FakeClaudeProcess { AnswerInitialize = AnswerInitialize };
        Launches.Add(launch);
        Processes.Add(process);
        return process;
    }
}
