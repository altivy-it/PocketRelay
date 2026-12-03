using System.Text.Json.Nodes;
using Altivy.PocketRelay.Agents.Hooks;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Hooks;

/// <summary>Regra que decide se channels entrega mensagens (S3-10): conta e configurações gerenciadas.</summary>
[Trait("Category", "Unit")]
public sealed class ChannelSupportTest : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pocketrelay-channels-");

    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData("enterprise", false, false)]
    [InlineData("team", false, false)]
    [InlineData("enterprise", true, true)]
    [InlineData("max", false, true)]
    [InlineData("pro", false, true)]
    public void ClaudeAiAccountNeedsChannelsEnabledOnlyInOrganizations(string plan, bool channelsEnabled, bool expected)
    {
        var auth = Auth($$"""{"loggedIn":true,"authMethod":"claude.ai","apiProvider":"firstParty","subscriptionType":"{{plan}}"}""");

        var support = ClaudeChannelSupportProbe.Evaluate(auth, channelsEnabled, managedSettings: channelsEnabled);

        support.Available.ShouldBe(expected);
        support.Reason.ShouldContain(plan);
    }

    [Fact]
    public void EnterpriseWithoutChannelsExplainsTheOrganizationSwitch() =>
        ClaudeChannelSupportProbe.Evaluate(Auth("""{"loggedIn":true,"authMethod":"claude.ai","subscriptionType":"enterprise"}"""), false, false)
            .Reason.ShouldBe("a organização (conta enterprise) não ligou channels (channelsEnabled)");

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void ConsoleKeyIsBlockedOnlyByManagedSettingsWithoutChannels(bool managed, bool channelsEnabled, bool expected) =>
        ClaudeChannelSupportProbe.Evaluate(Auth("""{"loggedIn":true,"authMethod":"api_key","apiProvider":"firstParty"}"""), channelsEnabled, managed)
            .Available.ShouldBe(expected);

    [Theory]
    [InlineData("""{"loggedIn":false}""", "sem login")]
    [InlineData("""{"loggedIn":true,"apiProvider":"bedrock"}""", "bedrock")]
    public void WithoutLoginOrWithCloudProviderFallsBack(string json, string reason)
    {
        var support = ClaudeChannelSupportProbe.Evaluate(Auth(json), true, true);

        support.Available.ShouldBeFalse();
        support.Reason.ShouldContain(reason);
    }

    [Fact]
    public void UnreadableAuthFallsBack() =>
        ClaudeChannelSupportProbe.Evaluate(null, true, true).Available.ShouldBeFalse();

    [Fact]
    public void ManagedSettingsAreReadFromAllSources()
    {
        var managed = _folder.CreateSubdirectory("etc");
        var remote = Path.Combine(_folder.FullName, "remote-settings.json");
        File.WriteAllText(remote, "{}");

        ClaudeChannelSupportProbe.ReadManagedSettings(managed.FullName, remote).ShouldBe((false, false));

        File.WriteAllText(Path.Combine(managed.FullName, "managed-settings.json"), """{"permissions":{}}""");
        ClaudeChannelSupportProbe.ReadManagedSettings(managed.FullName, remote).ShouldBe((false, true));

        var dropIns = managed.CreateSubdirectory("managed-settings.d");
        File.WriteAllText(Path.Combine(dropIns.FullName, "10-channels.json"), """{"channelsEnabled":true}""");
        File.WriteAllText(Path.Combine(dropIns.FullName, "20-quebrado.json"), "{ não é json");
        ClaudeChannelSupportProbe.ReadManagedSettings(managed.FullName, remote).ShouldBe((true, true));
    }

    [Fact]
    public void OrganizationCacheCanEnableChannels()
    {
        var remote = Path.Combine(_folder.FullName, "remote-settings.json");
        File.WriteAllText(remote, """{"channelsEnabled":true}""");

        ClaudeChannelSupportProbe.ReadManagedSettings(Path.Combine(_folder.FullName, "sem-etc"), remote).ShouldBe((true, true));
    }

    private static JsonObject Auth(string json) => JsonNode.Parse(json)!.AsObject();
}
