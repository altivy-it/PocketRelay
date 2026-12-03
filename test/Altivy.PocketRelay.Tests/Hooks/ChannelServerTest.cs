using System.Text.Json.Nodes;
using Altivy.PocketRelay.Hook;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Hooks;

/// <summary>Servidor MCP de channel (<c>pocket-relay-hook channel</c>) sem o Relay.</summary>
[Trait("Category", "Unit")]
public sealed class ChannelServerTest
{
    private static readonly ChannelLaunch s_active = new(true, "502ea45b-8276-42d5-96b6-f8a184a2591d", "/srv/projetos/api");
    private static readonly ChannelLaunch s_inert = s_active with { Active = false };

    [Theory]
    [InlineData(new[] { "claude", "--dangerously-load-development-channels", "server:pocket-relay" }, true)]
    [InlineData(new[] { "claude", "--channels", "plugin:telegram@oficial", "server:pocket-relay", "--model", "x" }, true)]
    [InlineData(new[] { "claude", "--dangerously-load-development-channels=server:pocket-relay" }, true)]
    [InlineData(new[] { "claude", "--channels", "server:outro,server:pocket-relay" }, true)]
    [InlineData(new[] { "claude", "--dangerously-load-development-channels", "server:outro" }, false)]
    [InlineData(new[] { "claude", "-p", "server:pocket-relay" }, false)]
    [InlineData(new[] { "claude", "--channels", "--resume", "server:pocket-relay" }, false)]
    [InlineData(new[] { "claude" }, false)]
    public void DetectsChannelFlagInClaudeArguments(string[] arguments, bool expected) =>
        ChannelLaunch.IsChannelLaunch(arguments, "pocket-relay").ShouldBe(expected);

    [Fact]
    public async Task ActiveSessionDeclaresChannelPermissionAndReplyTool()
    {
        var (initialize, tools) = await HandshakeAsync(s_active);

        var result = initialize["result"]!.AsObject();
        result["protocolVersion"]!.GetValue<string>().ShouldBe(ChannelServer.ProtocolVersion);
        _ = result["capabilities"]!["experimental"]!["claude/channel"].ShouldNotBeNull();
        _ = result["capabilities"]!["experimental"]!["claude/channel/permission"].ShouldNotBeNull();
        _ = result["capabilities"]!["tools"].ShouldNotBeNull();
        result["instructions"]!.GetValue<string>().ShouldContain("reply");
        tools["result"]!["tools"]!.AsArray().ShouldHaveSingleItem()!["name"]!.GetValue<string>().ShouldBe("reply");
    }

    [Fact]
    public async Task SessionWithoutFlagStaysInert()
    {
        var (initialize, tools) = await HandshakeAsync(s_inert);

        initialize["result"]!["capabilities"]!.AsObject().Count.ShouldBe(0);
        initialize["result"]!["instructions"].ShouldBeNull();
        tools["result"]!["tools"]!.AsArray().Count.ShouldBe(0);
    }

    [Fact]
    public async Task ReplyWithoutRelayReturnsToolError()
    {
        var output = await RunAsync(s_active, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"reply","arguments":{"chat_id":"a1b2","text":"oi"}}}""");

        var result = output.ShouldHaveSingleItem()["result"]!;
        result["isError"]!.GetValue<bool>().ShouldBeTrue();
        result["content"]![0]!["text"]!.GetValue<string>().ShouldContain("indisponível");
    }

    [Fact]
    public async Task UnknownRequestIsMethodNotFoundAndNotificationsGetNoAnswer()
    {
        var output = await RunAsync(
            s_active,
            """{"jsonrpc":"2.0","id":4,"method":"resources/list"}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            "isto não é json");

        output.ShouldHaveSingleItem()["error"]!["code"]!.GetValue<int>().ShouldBe(-32601);
    }

    [Fact]
    public async Task RelayMessageBecomesChannelNotificationWithCleanMeta()
    {
        using var output = new StringWriter();
        using var server = new ChannelServer(new StringReader(string.Empty), output, "/nao/existe.sock", s_active, TimeSpan.FromSeconds(1));

        await server.ForwardToClaudeAsync(
            JsonNode.Parse("""{"type":"message","content":"rode os testes","meta":{"chat_id":"a1b2c3d4","sender":"teams","com-hifen":"x","numero":1}}""")!.AsObject(),
            CancellationToken.None);
        await server.ForwardToClaudeAsync(JsonNode.Parse("""{"type":"permission","request_id":"abcde","behavior":"allow"}""")!.AsObject(), CancellationToken.None);
        await server.ForwardToClaudeAsync(JsonNode.Parse("""{"type":"permission","request_id":"abcde","behavior":"talvez"}""")!.AsObject(), CancellationToken.None);

        var lines = Lines(output);
        lines.Count.ShouldBe(2);
        lines[0]["method"]!.GetValue<string>().ShouldBe("notifications/claude/channel");
        lines[0]["params"]!["content"]!.GetValue<string>().ShouldBe("rode os testes");
        lines[0]["params"]!["meta"]!.ToJsonString().ShouldBe("""{"chat_id":"a1b2c3d4","sender":"teams"}""");
        lines[1]["method"]!.GetValue<string>().ShouldBe("notifications/claude/channel/permission");
        lines[1]["params"]!.ToJsonString().ShouldBe("""{"request_id":"abcde","behavior":"allow"}""");
    }

    private static async Task<(JsonObject Initialize, JsonObject Tools)> HandshakeAsync(ChannelLaunch launch)
    {
        var output = await RunAsync(
            launch,
            """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        output.Count.ShouldBe(2);
        return (output[0], output[1]);
    }

    private static async Task<List<JsonObject>> RunAsync(ChannelLaunch launch, params string[] input)
    {
        using var output = new StringWriter();
        using var server = new ChannelServer(new StringReader(string.Join('\n', input) + "\n"), output, "/nao/existe.sock", launch, TimeSpan.FromSeconds(1));
        (await server.RunAsync(CancellationToken.None)).ShouldBe(0);
        return Lines(output);
    }

    private static List<JsonObject> Lines(StringWriter output) =>
        [.. output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!.AsObject())];
}
