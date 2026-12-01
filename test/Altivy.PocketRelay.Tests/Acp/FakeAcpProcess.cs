using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Altivy.PocketRelay.Application.Agents;

namespace Altivy.PocketRelay.Tests.Acp;

/// <summary>
/// Agente ACP falso: responde sozinho a <c>initialize</c>, <c>session/new</c> e <c>session/load</c>
/// (com replay do histórico); o teste controla o turno (Emit, Update e Respond).
/// </summary>
internal sealed class FakeAcpProcess : IAgentProcess
{
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
    private readonly Channel<JsonObject> _written = Channel.CreateUnbounded<JsonObject>();

    public bool LoadSession { get; init; } = true;

    public bool InputClosed { get; private set; }

    public int? ExitCode { get; private set; }

    public long? PromptId { get; private set; }

    /// <summary>Métodos recebidos, na ordem.</summary>
    public List<string> Methods { get; } = [];

    public void Emit(string line) => _ = _output.Writer.TryWrite(line);

    public void Emit(JsonObject message) => Emit(message.ToJsonString());

    public void Update(JsonObject update) => Emit(new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["method"] = "session/update",
        ["params"] = new JsonObject { ["sessionId"] = "s-1", ["update"] = update },
    });

    public void Respond(long id, JsonObject result) =>
        Emit(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });

    public void Exit(int code)
    {
        ExitCode = code;
        _ = _output.Writer.TryComplete();
    }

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
        var method = message["method"]?.GetValue<string>();
        var id = message["id"] is JsonValue value && value.TryGetValue<long>(out var number) ? number : (long?)null;
        if (method is not null)
        {
            lock (Methods)
                Methods.Add(method);
        }

        switch (method)
        {
            case "initialize":
                Respond(id!.Value, new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["agentCapabilities"] = new JsonObject { ["loadSession"] = LoadSession },
                    ["agentInfo"] = new JsonObject { ["name"] = "Copilot", ["title"] = "Copilot", ["version"] = "1.0.110" },
                });
                return Task.CompletedTask;
            case "session/new":
                Respond(id!.Value, new JsonObject { ["sessionId"] = "s-1" });
                return Task.CompletedTask;
            case "session/load":
                Update(new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "pedido antigo" } });
                Update(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "resposta antiga" } });
                Respond(id!.Value, []);
                return Task.CompletedTask;
            case "session/prompt":
                PromptId = id;
                break;
            default:
                break;
        }

        _ = _written.Writer.TryWrite(message);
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
        if (ExitCode is null)
            Exit(137);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeAcpProcessFactory : IAgentProcessFactory
{
    public List<AgentLaunch> Launches { get; } = [];

    public List<FakeAcpProcess> Processes { get; } = [];

    public bool LoadSession { get; set; } = true;

    public IAgentProcess Start(AgentLaunch launch)
    {
        var process = new FakeAcpProcess { LoadSession = LoadSession };
        Launches.Add(launch);
        Processes.Add(process);
        return process;
    }
}
