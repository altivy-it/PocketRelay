using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Altivy.PocketRelay.Tests.EndToEnd;

/// <summary>
/// Agent Host AHP simulado em loopback: responde <c>initialize</c>/<c>subscribe</c>, permite empurrar
/// acoes do chat e ecoa cada <c>dispatchAction</c> com a origem do cliente, como o host real.
/// </summary>
internal sealed class FakeAgentHost(string token, string chatChannel) : IAsyncDisposable
{
    private readonly ConcurrentQueue<JsonObject> _dispatched = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private WebApplication? _server;
    private WebSocket? _socket;
    private TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _connections;

    public Uri? Endpoint { get; private set; }

    /// <summary>Estado do chat devolvido no snapshot do <c>subscribe</c>.</summary>
    public JsonObject SnapshotState { get; set; } = new() { ["activeTurn"] = null };

    /// <summary>Quando definido, o eco do <c>dispatchAction</c> traz esta rejeicao.</summary>
    public string? RejectionReason { get; set; }

    public string? ClientId { get; private set; }

    public int Connections => Volatile.Read(ref _connections);

    public IReadOnlyList<JsonObject> Dispatched => [.. _dispatched];

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.Logging.ClearProviders();
        _ = builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _server = builder.Build();
        _ = _server.UseWebSockets();
        _server.Run(HandleAsync);
        await _server.StartAsync();

        var address = _server.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single();
        Endpoint = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/");
    }

    public Task WaitSubscribedAsync() => _subscribed.Task.WaitAsync(TimeSpan.FromSeconds(15));

    /// <summary>Publica uma acao no chat observado, como se o agente a tivesse produzido.</summary>
    public Task PushActionAsync(string actionJson) => SendAsync(new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["method"] = "action",
        ["params"] = new JsonObject { ["channel"] = chatChannel, ["action"] = JsonNode.Parse(actionJson) },
    });

    /// <summary>Derruba a conexao atual, simulando restart do Agent Host.</summary>
    public void Abort()
    {
        _subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _socket?.Abort();
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync();

        _sendLock.Dispose();
    }

    private async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest || context.Request.Query["tkn"] != token)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        _ = Interlocked.Increment(ref _connections);
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        _socket = socket;
        var buffer = new byte[64 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;

                    await message.WriteAsync(buffer.AsMemory(0, result.Count));
                }
                while (!result.EndOfMessage);

                await HandleMessageAsync(JsonNode.Parse(message.ToArray())!.AsObject());
            }
        }
        catch (WebSocketException)
        {
            // Conexao abortada pelo teste ou pelo cliente.
        }
    }

    private async Task HandleMessageAsync(JsonObject message)
    {
        var parameters = message["params"]!.AsObject();
        switch (message["method"]!.GetValue<string>())
        {
            case "initialize":
                ClientId = parameters["clientId"]!.GetValue<string>();
                await ReplyAsync(message, new JsonObject { ["protocolVersion"] = "1.0.0" });
                break;
            case "subscribe":
                await ReplyAsync(message, new JsonObject
                {
                    ["snapshot"] = new JsonObject
                    {
                        ["resource"] = parameters["channel"]!.GetValue<string>(),
                        ["fromSeq"] = 1,
                        ["state"] = SnapshotState.DeepClone(),
                    },
                });
                _ = _subscribed.TrySetResult();
                break;
            case "dispatchAction":
                _dispatched.Enqueue(parameters.DeepClone().AsObject());
                await EchoAsync(parameters);
                break;
            default:
                break;
        }
    }

    private Task EchoAsync(JsonObject dispatch)
    {
        var echo = new JsonObject
        {
            ["channel"] = dispatch["channel"]!.GetValue<string>(),
            ["action"] = dispatch["action"]!.DeepClone(),
            ["origin"] = new JsonObject { ["clientId"] = ClientId, ["clientSeq"] = dispatch["clientSeq"]!.GetValue<long>() },
        };

        if (RejectionReason is not null)
            echo["rejectionReason"] = RejectionReason;

        return SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "action", ["params"] = echo });
    }

    private Task ReplyAsync(JsonObject request, JsonObject result) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = result });

    private async Task SendAsync(JsonObject message)
    {
        var socket = _socket ?? throw new InvalidOperationException("Worker nao conectado.");
        await _sendLock.WaitAsync();
        try
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            _ = _sendLock.Release();
        }
    }
}
