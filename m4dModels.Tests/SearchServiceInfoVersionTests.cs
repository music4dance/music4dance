#nullable disable

using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;

using Microsoft.Extensions.Azure;

using Moq;

namespace m4dModels.Tests;

// HasCurrentVersion guards the Search Index admin actions: an id configured only for another
// schema version (SongIndexExperimental at version 4 while the site runs 3) must not be made
// active or cloned to, because it has no index to serve from
[TestClass]
public class SearchServiceInfoVersionTests
{
    private static SearchServiceInfo Info(int configured, int configVersion, bool next = false,
        int codeVersion = 3)
    {
        var manager = new Mock<ISearchServiceManager>();
        _ = manager.SetupGet(m => m.ConfigVersion).Returns(configVersion);
        _ = manager.SetupGet(m => m.CodeVersion).Returns(codeVersion);
        _ = manager.SetupGet(m => m.NextVersion).Returns(next);
        return new SearchServiceInfo("SongIndexExperimental", configured, $"songs-experimental-{configured}",
            Mock.Of<IAzureClientFactory<SearchClient>>(),
            Mock.Of<IAzureClientFactory<SearchIndexClient>>(), manager.Object);
    }

    [TestMethod]
    public void ConfiguredAtCurrentVersion_HasIt()
    {
        var info = Info(configured: 3, configVersion: 3);
        Assert.IsTrue(info.HasCurrentVersion);
        Assert.AreEqual("songs-experimental-3", info.IndexName);
    }

    [TestMethod]
    public void ConfiguredOnlyAtAnotherVersion_DoesNotHaveIt()
    {
        var info = Info(configured: 4, configVersion: 3);
        Assert.IsFalse(info.HasCurrentVersion);
        _ = Assert.ThrowsExactly<InvalidOperationException>(() => info.IndexName);
    }

    [TestMethod]
    public void DuringAnUpdate_TheNextVersionIsCurrent()
    {
        var info = Info(configured: 4, configVersion: 3, next: true, codeVersion: 3);
        Assert.IsTrue(info.HasCurrentVersion);
    }
}
