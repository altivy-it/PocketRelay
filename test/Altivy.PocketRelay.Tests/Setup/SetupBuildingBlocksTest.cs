using System.Text.Json.Nodes;
using Altivy.PocketRelay.Host;
using Altivy.PocketRelay.Host.Setup;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Setup;

[Trait("Category", "Unit")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class EnvFileTest
{
    [Fact]
    public void SetReplacesActivatesOrAppendsAndKeepsComments()
    {
        var env = EnvFile.Parse("# topo\nA=1\n#B=exemplo\nA=duplicada\n");

        env.Set("A", "2");
        env.Set("B", "3");
        env.Set("C", "4");

        env.ToString().ShouldBe("# topo\nA=2\nB=3\nC=4\n");
        env.Get("B").ShouldBe("3");
    }

    [Theory]
    [InlineData("com \"aspas\"")]
    [InlineData("linha\nnova")]
    [InlineData(" espaço")]
    public void SetRejectsValuesTheEnvironmentFileCannotHold(string value) =>
        Should.Throw<ArgumentException>(() => EnvFile.Empty().Set("A", value));

    [Fact]
    public void ConfigurationMapsRelayKeysAndRemovesByPrefix()
    {
        var env = EnvFile.Parse("RELAY_Relay__Agents__0__Name=claude\nRELAY_Relay__DryRun=false\nOUTRA=1\n");

        env.ToConfiguration("RELAY_").ShouldBe(new Dictionary<string, string?> { ["Relay:Agents:0:Name"] = "claude", ["Relay:DryRun"] = "false" }, ignoreOrder: true);
        env.RemoveWithPrefix("RELAY_Relay__Agents__").ShouldBe(1);
        env.Get("RELAY_Relay__Agents__0__Name").ShouldBeNull();
    }
}

[Trait("Category", "Unit")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class ProductVersionTest
{
    [Fact]
    public void OrdersBySemanticVersionWithStableAfterPrerelease()
    {
        string[] versions = ["0.10.0", "0.2.0", "0.2.0-rc.2", "0.2.0-rc.10", "0.3.0-rc.1", "v0.1.0"];

        versions.Order(ProductVersion.Comparer).ShouldBe(["v0.1.0", "0.2.0-rc.2", "0.2.0-rc.10", "0.2.0", "0.3.0-rc.1", "0.10.0"]);
        ProductVersion.Strip("v0.2.0+abc").ShouldBe("0.2.0");
        ProductVersion.IsValid("0.2").ShouldBeFalse();
    }
}

[Trait("Category", "Unit")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class PrivateFilesTest : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pocketrelay-private-");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void WritesOwnerOnlyFilesInOwnerOnlyFolders()
    {
        var path = Path.Combine(_folder.FullName, "nova", "relay.env");

        PrivateFiles.Write(path, "A=1\n");
        PrivateFiles.Write(path, "A=2\n");

        File.ReadAllText(path).ShouldBe("A=2\n");
        File.GetUnixFileMode(path).ShouldBe(PrivateFiles.PrivateFile);
        File.GetUnixFileMode(Path.GetDirectoryName(path)!).ShouldBe(PrivateFiles.PrivateDirectory);
        Directory.GetFiles(Path.GetDirectoryName(path)!).ShouldBe([path]);
    }

    [Fact]
    public void ReplacesSymbolicLinkAtomically()
    {
        var link = Path.Combine(_folder.FullName, "current");
        _ = Directory.CreateDirectory(Path.Combine(_folder.FullName, "0.1.0"));
        _ = Directory.CreateDirectory(Path.Combine(_folder.FullName, "0.2.0"));

        PrivateFiles.ReplaceSymbolicLink(link, "0.1.0");
        PrivateFiles.ReplaceSymbolicLink(link, "0.2.0");

        new FileInfo(link).LinkTarget.ShouldBe("0.2.0");
    }
}

[Trait("Category", "Unit")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class ClaudeHookSettingsTest
{
    [Fact]
    public void MergeAddsOnlyMissingEntriesAndKeepsOtherSettings()
    {
        var settings = JsonNode.Parse("""
            {"model":"sonnet","hooks":{"Stop":[{"hooks":[{"type":"command","command":"notify-send fim"}]}]}}
            """)!.AsObject();

        ClaudeHookSettings.Merge(settings, TimeSpan.FromMinutes(15)).ShouldBe(["PermissionRequest", "Notification", "Stop"]);
        ClaudeHookSettings.Merge(settings, TimeSpan.FromMinutes(15)).ShouldBeEmpty();

        settings["model"]!.GetValue<string>().ShouldBe("sonnet");
        settings["hooks"]!["Stop"]!.AsArray().Count.ShouldBe(2);
        settings["hooks"]!["PermissionRequest"]![0]!["hooks"]![0]!["timeout"]!.GetValue<int>().ShouldBe(960);
        ClaudeHookSettings.HasHooks(settings).ShouldBeTrue();
    }

    [Fact]
    public void RemoveTakesOutOnlyThePocketRelayEntries()
    {
        var settings = JsonNode.Parse("""
            {"hooks":{"Stop":[{"hooks":[{"type":"command","command":"notify-send fim"}]}],"Vazio":[]}}
            """)!.AsObject();
        _ = ClaudeHookSettings.Merge(settings, TimeSpan.FromMinutes(15));

        ClaudeHookSettings.Remove(settings).ShouldBeTrue();

        settings.ToJsonString().ShouldBe("""{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"notify-send fim"}]}],"Vazio":[]}}""");
        ClaudeHookSettings.Remove(settings).ShouldBeFalse();
    }
}

[Trait("Category", "Unit")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class EnvFileSwitchTest : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pocketrelay-envfile-");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void EnvFileFeedsConfigurationAndArgumentsStillWin()
    {
        var env = Path.Combine(_folder.FullName, "relay.env");
        File.WriteAllText(env, "RELAY_Relay__ClaudeCode__Model=opus\nRELAY_Relay__DryRun=false\n");

        var builder = PocketRelayServiceRegistration.CreateBuilder(["--env-file", env, "--Relay:DryRun=true"]);

        builder.Configuration["Relay:ClaudeCode:Model"].ShouldBe("opus");
        builder.Configuration.GetValue<bool>("Relay:DryRun").ShouldBeTrue();
        _ = Should.Throw<ArgumentException>(() => PocketRelayServiceRegistration.CreateBuilder(["--env-file", Path.Combine(_folder.FullName, "ausente.env")]));
    }
}
