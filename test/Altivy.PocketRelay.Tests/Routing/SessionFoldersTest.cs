using Altivy.PocketRelay.Application.Routing;
using Shouldly;
using Xunit;

namespace Altivy.PocketRelay.Tests.Routing;

[Trait("Category", "Unit")]
public sealed class SessionFoldersTest : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pocketrelay-root-");
    private readonly DirectoryInfo _parent = Directory.CreateTempSubdirectory("pocketrelay-link-");

    public SessionFoldersTest() => _ = _root.CreateSubdirectory("api");

    public void Dispose()
    {
        _parent.Delete(recursive: true);
        _root.Delete(recursive: true);
    }

    [Fact]
    public void RootReachedThroughLinkUsesTheRealFolder()
    {
        var link = Path.Combine(_parent.FullName, "home");
        _ = Directory.CreateSymbolicLink(link, _root.FullName);
        var real = Path.Combine(SessionFolders.RealPath(_root.FullName), "api");

        SessionFolders.Resolve(Path.Combine(link, "api"), [link]).ShouldBe(real);
        SessionFolders.Resolve("api", [link]).ShouldBe(real);
        SessionFolders.RealPath(Path.Combine(link, "api")).ShouldBe(real);
    }

    [Fact]
    public void LinkInsideTheRootPointingOutsideIsRefused()
    {
        _ = Directory.CreateSymbolicLink(Path.Combine(_root.FullName, "atalho"), _parent.FullName);

        SessionFolders.Resolve("atalho", [_root.FullName]).ShouldBeNull();
    }

    [Fact]
    public void FolderOutsideTheRootsOrMissingIsRefused()
    {
        SessionFolders.Resolve(_parent.FullName, [_root.FullName]).ShouldBeNull();
        SessionFolders.Resolve("nao-existe", [_root.FullName]).ShouldBeNull();
    }
}
