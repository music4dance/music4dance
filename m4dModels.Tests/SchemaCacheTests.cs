#nullable disable

using Azure;
using Azure.Core.Pipeline;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;

using Microsoft.Extensions.Azure;

using Moq;

using System.Net;
using System.Text;

namespace m4dModels.Tests;

// SearchServiceInfo.HasFieldAsync: a failed schema read reports "no such field", and an upload
// built from that drops the field (the individual-artists §7.4 trap), so how long a failure is
// trusted matters
[TestClass]
[DoNotParallelize] // Tests set SearchServiceInfo's process-wide SchemaCacheDuration and SchemaReadTimeout (restored after each)
public class SchemaCacheTests
{
    private TimeSpan _cacheDuration;
    private TimeSpan _readTimeout;

    [TestInitialize]
    public void SaveSettings()
    {
        _cacheDuration = SearchServiceInfo.SchemaCacheDuration;
        _readTimeout = SearchServiceInfo.SchemaReadTimeout;
    }

    [TestCleanup]
    public void RestoreSettings()
    {
        SearchServiceInfo.SchemaCacheDuration = _cacheDuration;
        SearchServiceInfo.SchemaReadTimeout = _readTimeout;
    }

    private sealed class FakeIndexService : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; }
        public bool Hang { get; set; }
        public int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            var body = Status == HttpStatusCode.OK
                ? """
                  {"name":"songs-test-4","fields":[
                    {"name":"SongId","type":"Edm.String","key":true},
                    {"name":"Artists","type":"Collection(Edm.String)"}]}
                  """
                : "{}";
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }

    private readonly FakeIndexService _service = new();

    private SearchServiceInfo Info()
    {
        var options = new SearchClientOptions { Transport = new HttpClientTransport(new HttpClient(_service)) };
        options.Retry.MaxRetries = 0;
        var indexClient = new SearchIndexClient(new Uri("https://fake.search.windows.net"),
            new AzureKeyCredential("key"), options);
        var indexFactory = new Mock<IAzureClientFactory<SearchIndexClient>>();
        _ = indexFactory.Setup(f => f.CreateClient("SongIndex")).Returns(indexClient);
        var manager = new Mock<ISearchServiceManager>();
        _ = manager.SetupGet(m => m.ConfigVersion).Returns(4);
        return new SearchServiceInfo("SongIndexTest", 4, "songs-test-4",
            Mock.Of<IAzureClientFactory<SearchClient>>(), indexFactory.Object, manager.Object);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.TooManyRequests)]
    public async Task ThrottledRead_IsNotCached(HttpStatusCode status)
    {
        var info = Info();
        _service.Status = status;
        Assert.IsFalse(await info.HasFieldAsync(Song.ArtistsField, isNext: false));

        _service.Status = HttpStatusCode.OK;
        Assert.IsTrue(await info.HasFieldAsync(Song.ArtistsField, isNext: false));
        Assert.AreEqual(2, _service.Calls);
    }

    [TestMethod]
    public async Task OtherFailure_IsCachedBriefly()
    {
        var info = Info();
        _service.Status = HttpStatusCode.Forbidden;
        Assert.IsFalse(await info.HasFieldAsync(Song.ArtistsField, isNext: false));

        _service.Status = HttpStatusCode.OK;
        Assert.IsFalse(await info.HasFieldAsync(Song.ArtistsField, isNext: false));
        Assert.AreEqual(1, _service.Calls);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.Forbidden)]
    public async Task FailedRead_KeepsTheLastSchemaRead(HttpStatusCode status)
    {
        SearchServiceInfo.SchemaCacheDuration = TimeSpan.Zero; // every call reads the schema
        var info = Info();
        _service.Status = HttpStatusCode.OK;
        Assert.IsTrue(await info.HasFieldAsync(Song.ArtistsField, isNext: false));

        _service.Status = status;
        Assert.IsTrue(await info.HasFieldAsync(Song.ArtistsField, isNext: false));
        Assert.IsFalse(await info.HasFieldAsync("NoSuchField", isNext: false));
        Assert.AreEqual(2, _service.Calls, "the kept schema is trusted for the failure interval");
    }

    // 2026-12-25: a Search outage held artist pages for 405 s in this read (the SDK's 4 x 100 s)
    [TestMethod]
    public async Task HungRead_GivesUpAtTheTimeout()
    {
        SearchServiceInfo.SchemaReadTimeout = TimeSpan.FromMilliseconds(200);
        var info = Info();
        _service.Hang = true;

        var read = info.HasFieldAsync(Song.ArtistsField, isNext: false);
        var finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.AreSame(read, finished, "the read should be cancelled, not left to hang");
        Assert.IsFalse(await read);
    }
}
