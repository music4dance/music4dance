using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Moq;

namespace m4dModels.Tests;

// UpdateAzureIndex works through its songs in batches, removing each batch from its list as it
// goes. It used to do that to the caller's own List<Song>, so after a successful save the caller's
// list was empty: CommitCatalog then reported 0 songs saved, and Upload Catalog showed "Nothing was
// saved" for a commit that had saved every song.
[TestClass]
public class SongIndexUpdateAzureIndexTests
{
    private class FakeSongIndex(SearchClient client) : SongIndex
    {
        protected override SearchClient Client => client;

        public override Task<IndexCapabilities> GetCapabilitiesAsync() =>
            Task.FromResult(IndexCapabilities.None);

        protected override object DocumentFromSong(Song song, IndexCapabilities capabilities = null) =>
            new SearchDocument { [SongIdField] = song.SongId.ToString() };
    }

    private sealed class Recorder
    {
        public List<int> Uploads { get; } = [];
        public List<int> Deletes { get; } = [];

        // Keys Azure should report as failed in an otherwise successful response
        public HashSet<string> FailingKeys { get; } = [];

        public bool DeleteThrows { get; set; }
    }

    private static Response<IndexDocumentsResult> Result<T>(
        IndexDocumentsBatch<T> batch, Recorder recorder)
    {
        var results = batch.Actions
            .Select(a => (a.Document as SearchDocument)?.GetString(SongIndex.SongIdField))
            .Select(key => recorder.FailingKeys.Contains(key)
                ? SearchModelFactory.IndexingResult(key, "Document is too large", false, 400)
                : SearchModelFactory.IndexingResult(key, null, true, 200))
            .ToList();
        return Response.FromValue(SearchModelFactory.IndexDocumentsResult(results), Mock.Of<Response>());
    }

    private static (FakeSongIndex Index, Recorder Recorder) Index()
    {
        var recorder = new Recorder();
        var mock = new Mock<SearchClient>();
        mock.Setup(c => c.IndexDocumentsAsync(
                It.IsAny<IndexDocumentsBatch<object>>(), It.IsAny<IndexDocumentsOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IndexDocumentsBatch<object> batch, IndexDocumentsOptions _, CancellationToken _) =>
            {
                recorder.Uploads.Add(batch.Actions.Count);
                return Result(batch, recorder);
            });
        mock.Setup(c => c.IndexDocumentsAsync(
                It.IsAny<IndexDocumentsBatch<SearchDocument>>(), It.IsAny<IndexDocumentsOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IndexDocumentsBatch<SearchDocument> batch, IndexDocumentsOptions _, CancellationToken _) =>
            {
                if (recorder.DeleteThrows)
                {
                    throw new RequestFailedException(503, "Service unavailable");
                }

                recorder.Deletes.Add(batch.Actions.Count);
                return Result(batch, recorder);
            });
        return (new FakeSongIndex(mock.Object), recorder);
    }

    // Every deleteEvery-th song has no title, which makes it a delete rather than an upload
    private static List<Song> Songs(int count, int deleteEvery = 0) =>
    [
        .. Enumerable.Range(0, count).Select(i => new Song
        {
            SongId = Guid.NewGuid(),
            Title = deleteEvery > 0 && i % deleteEvery == 0 ? null : $"Song {i}",
        }),
    ];

    [TestMethod]
    public async Task UpdateAzureIndex_LeavesTheCallersListAlone()
    {
        var (index, _) = Index();
        var songs = Songs(128);

        var processed = await index.UpdateAzureIndex(songs, null);

        Assert.AreEqual(128, processed);
        Assert.HasCount(128, songs);
    }

    [TestMethod]
    public async Task UpdateAzureIndex_UploadsEverySongInBatches()
    {
        var (index, recorder) = Index();
        var songs = Songs(2500);

        var processed = await index.UpdateAzureIndex(songs, null);

        Assert.AreEqual(2500, processed);
        Assert.AreEqual(2500, recorder.Uploads.Sum());
        Assert.IsTrue(recorder.Uploads.All(size => size <= 991), "Batches stay under the 1000-document limit");
        Assert.HasCount(2500, songs);
    }

    [TestMethod]
    public async Task UpdateAzureIndex_SendsMixedUploadsAndDeletesExactlyOnce()
    {
        var (index, recorder) = Index();
        var songs = Songs(2500, deleteEvery: 3);
        var deletes = songs.Count(s => s.IsNull);

        var processed = await index.UpdateAzureIndex(songs, null);

        Assert.AreEqual(2500, processed);
        Assert.AreEqual(2500 - deletes, recorder.Uploads.Sum());
        Assert.AreEqual(deletes, recorder.Deletes.Sum());
        Assert.IsTrue(recorder.Uploads.Concat(recorder.Deletes).All(size => size <= 991),
            "Batches stay under the 1000-document limit");
        Assert.HasCount(2500, songs);
    }

    [TestMethod]
    public async Task UpdateAzureIndex_ThrowsWhenAzureRejectsADocument()
    {
        var (index, recorder) = Index();
        var songs = Songs(10);
        var rejected = songs[4].SongId.ToString();
        recorder.FailingKeys.Add(rejected);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => index.UpdateAzureIndex(songs, null));

        Assert.Contains("1 of 10", ex.Message);
        Assert.Contains(rejected, ex.Message);
    }

    [TestMethod]
    public async Task UpdateAzureIndex_ThrowsWhenTheDeleteFailsAfterTheUpload()
    {
        var (index, recorder) = Index();
        recorder.DeleteThrows = true;
        var songs = Songs(10, deleteEvery: 2);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => index.UpdateAzureIndex(songs, null));

        Assert.AreEqual(5, recorder.Uploads.Sum(), "The upload went through before the delete failed");
    }
}
