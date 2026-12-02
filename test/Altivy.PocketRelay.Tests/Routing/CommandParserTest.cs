using Altivy.PocketRelay.Application.Routing;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Routing;

[Trait("Category", "Unit")]
public sealed class CommandParserTest
{
    [Theory]
    [InlineData("/nova api", "New")]
    [InlineData("/chats", "Chats")]
    [InlineData("/conectar aaaa1111", "Attach")]
    [InlineData("/attach aaaa1111", "Attach")]
    [InlineData("/espelho tudo", "Mirror")]
    [InlineData("/mirror all", "Mirror")]
    [InlineData("/NEW api", "New")]
    [InlineData("/sessoes", "Sessions")]
    [InlineData("/sessões", "Sessions")]
    [InlineData("/sessions", "Sessions")]
    [InlineData("/usar abcd", "Use")]
    [InlineData("/status", "Status")]
    [InlineData("/parar", "Stop")]
    [InlineData("/terminal", "Terminal")]
    [InlineData("/retomar abcd", "Resume")]
    [InlineData("/encerrar", "End")]
    [InlineData("  /ajuda  ", "Help")]
    [InlineData("/xyz", "Unknown")]
    public void RecognizesCommandsAndAliases(string text, string kind)
    {
        CommandParser.Parse(text)!.Kind.ShouldBe(Enum.Parse<CommandKind>(kind));
    }

    [Fact]
    public void QuotesGroupArgumentsWithSpaces()
    {
        var command = CommandParser.Parse("/nova \"meu projeto\" claude")!;

        command.Name.ShouldBe("/nova");
        command.Arguments.ShouldBe(["meu projeto", "claude"]);
    }

    [Theory]
    [InlineData("rode os testes")]
    [InlineData("// home/x")]
    [InlineData("//home/x")]
    public void PlainTextAndEscapeAreMessages(string text)
    {
        CommandParser.Parse(text).ShouldBeNull();
    }

    [Fact]
    public void EscapeRemovesOneSlashOnly()
    {
        CommandParser.MessageText("//home/x").ShouldBe("/home/x");
        CommandParser.MessageText("rode\n\ttestes").ShouldBe("rode\n\ttestes");
    }
}
