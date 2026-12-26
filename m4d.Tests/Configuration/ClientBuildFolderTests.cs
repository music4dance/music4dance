using m4d.Configuration;

namespace m4d.Tests.Configuration;

[TestClass]
public class ClientBuildFolderTests
{
    // MSTest makes a new instance for every test, so each one gets its own folder.
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "m4d-clientbuild-" + Guid.NewGuid().ToString("N"));

    [TestInitialize]
    public void Setup() => Directory.CreateDirectory(_root);

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [TestMethod]
    public void Ensure_CreatesAMissingFolder()
    {
        var path = Path.Combine(_root, "wwwroot", "vclient");

        ClientBuildFolder.Ensure(path);

        Assert.IsTrue(Directory.Exists(path));
    }

    [TestMethod]
    public void Ensure_LeavesAnExistingFolderAlone()
    {
        var path = Path.Combine(_root, "vclient");
        _ = Directory.CreateDirectory(path);
        var manifest = Path.Combine(path, "manifest.json");
        File.WriteAllText(manifest, "{}");

        ClientBuildFolder.Ensure(path);

        Assert.IsTrue(File.Exists(manifest));
    }

    [TestMethod]
    public void Ensure_ExplainsAMissingClientBuildWhenTheFolderCantBeCreated()
    {
        // A file where a parent folder should be makes CreateDirectory throw an IOException on
        // every platform, standing in for the read-only Run From Package mount of 2026-12-26.
        var blocker = Path.Combine(_root, "wwwroot");
        File.WriteAllText(blocker, "");
        var path = Path.Combine(blocker, "vclient");

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => ClientBuildFolder.Ensure(path));

        StringAssert.Contains(ex.Message, "published without the client build");
        StringAssert.Contains(ex.Message, path);
        Assert.IsInstanceOfType<IOException>(ex.InnerException);
    }
}
