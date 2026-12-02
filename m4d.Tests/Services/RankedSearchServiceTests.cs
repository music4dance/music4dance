#nullable disable

using Azure.Search.Documents;

using DanceLibrary;

using m4d.Services;
using m4dModels;
using m4dModels.Tests;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

namespace m4d.Tests.Services;

/// <summary>
/// RankedSearchService over a mocked SongIndex: StreamAll yields the candidates, and
/// LoadSongsInOrder loads a page of them by id.
/// </summary>
[TestClass]
public class RankedSearchServiceTests
{
    private static DanceMusicCoreService _dms;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
        _dms = await DanceMusicTester.CreateServiceWithUsers("RankedSearchService");
    }

    private static DanceObject Salsa => Dances.Instance.DanceFromId("SLS");

    // A holiday song with one Tag+ block per tagger and one Salsa vote per voter (a user's
    // rating counts once, whatever its size)
    private static async Task<Song> MakeSong(string title, int taggers, int votes, bool spotify = true)
    {
        var history = $".Create=\tUser=creator\tTitle={title}\tArtist=Test";
        if (spotify)
        {
            history += $"\tAlbum:00=Album\tPurchase:00:SS={title.Replace(" ", "")}";
        }

        for (var i = 0; i < votes; i++)
        {
            history += $"\t.Edit=\tUser=voter{i}\tDanceRating=SLS+1";
        }

        for (var i = 0; i < taggers; i++)
        {
            history += $"\t.Edit=\tUser=tagger{i}\tTag+=Holiday:Other";
        }

        return await Song.Create(history, _dms);
    }

    private static async IAsyncEnumerable<Song> Stream(IEnumerable<Song> songs, Task gate = null)
    {
        if (gate != null)
        {
            await gate;
        }

        foreach (var song in songs)
        {
            yield return song;
        }

        await Task.CompletedTask;
    }

    private sealed class Index
    {
        public Mock<SongIndex> Mock { get; } = new();
        public int Streams { get; set; }
        public List<string> Filters { get; } = [];
        // Read when each stream starts, so a test can gate or fail just the next build
        public Task Gate { get; set; }
        public Exception Fail { get; set; }
    }

    private static Index MakeIndex(IReadOnlyList<Song> songs, Task gate = null, Exception fail = null,
        bool appliesFilters = true)
    {
        var index = new Index { Gate = gate, Fail = fail };
        index.Mock.Setup(m => m.DanceMusicService).Returns(_dms);
        index.Mock.Setup(m => m.AppliesODataFilters).Returns(appliesFilters);
        index.Mock
            .Setup(m => m.StreamAll(It.IsAny<string>(), It.IsAny<SearchOptions>(), It.IsAny<CruftFilter>()))
            .Returns<string, SearchOptions, CruftFilter>((_, options, _) =>
            {
                index.Streams++;
                index.Filters.Add(options.Filter);
                if (index.Fail != null)
                {
                    throw index.Fail;
                }
                return Stream(songs, index.Gate);
            });
        index.Mock
            .Setup(m => m.LoadSongsInOrder(It.IsAny<IReadOnlyList<Guid>>()))
            .Returns<IReadOnlyList<Guid>>(ids => Task.FromResult<IReadOnlyList<Song>>(
                [.. ids.Select(id => songs.First(s => s.SongId == id))]));
        return index;
    }

    private static RankedSearchService MakeService(TimeSpan? lifetime = null, int maxLists = 64,
        TimeSpan? retryAfterFailure = null, int maxConcurrentBuilds = 2) =>
        new(NullLogger<RankedSearchService>.Instance)
        {
            Lifetime = lifetime ?? TimeSpan.FromHours(1),
            MaxLists = maxLists,
            RetryAfterFailure = retryAfterFailure ?? TimeSpan.FromMinutes(5),
            MaxConcurrentBuilds = maxConcurrentBuilds,
        };

    [TestMethod]
    public async Task CustomSearch_RanksByTaggersThenVotes()
    {
        var songs = new List<Song>
        {
            await MakeSong("Popular Standard", taggers: 1, votes: 9),
            await MakeSong("Jingle Bell Rock", taggers: 5, votes: 2),
            await MakeSong("Sleigh Ride", taggers: 2, votes: 3),
            await MakeSong("Silver Bells", taggers: 2, votes: 7),
        };
        var index = MakeIndex(songs);

        var results = await MakeService().CustomSearch(
            index.Mock.Object, CustomSearch.Holiday, Salsa, page: 1, pageSize: 3);

        CollectionAssert.AreEqual(
            new[] { "Jingle Bell Rock", "Silver Bells", "Sleigh Ride" },
            results.Songs.Select(s => s.Title).ToArray());
        Assert.AreEqual(7, SongIndex.IndexedVotes(songs[3], "SLS"));
        Assert.AreEqual(4, results.TotalCount);
        Assert.AreEqual(CustomSearch.Holiday.ODataFilterFor(Salsa), index.Filters.Single());
    }

    [TestMethod]
    public async Task CustomSearch_PagesThroughOneListBuiltOnce()
    {
        var songs = new List<Song>();
        for (var i = 0; i < 5; i++)
        {
            songs.Add(await MakeSong($"Song {i}", taggers: 5 - i, votes: 1));
        }
        var index = MakeIndex(songs);
        var service = MakeService();

        var first = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1, 2);
        var third = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 3, 2);

        CollectionAssert.AreEqual(new[] { "Song 0", "Song 1" }, first.Songs.Select(s => s.Title).ToArray());
        CollectionAssert.AreEqual(new[] { "Song 4" }, third.Songs.Select(s => s.Title).ToArray());
        Assert.AreEqual(3, third.CurrentPage);
        Assert.AreEqual(1, index.Streams);
    }

    [TestMethod]
    public async Task CustomSearch_ConcurrentMissesShareOneBuild()
    {
        var songs = new List<Song> { await MakeSong("Jingle Bells", 1, 1) };
        var gate = new TaskCompletionSource();
        var index = MakeIndex(songs, gate.Task);
        var service = MakeService();

        var requests = Enumerable.Range(0, 5)
            .Select(_ => service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1))
            .ToList();
        gate.SetResult();
        var results = await Task.WhenAll(requests);

        Assert.AreEqual(1, index.Streams);
        Assert.IsTrue(results.All(r => r.TotalCount == 1));
    }

    [TestMethod]
    public async Task CustomSearch_RebuildsAnExpiredList()
    {
        var songs = new List<Song> { await MakeSong("Jingle Bells", 1, 1) };
        var index = MakeIndex(songs);
        var service = MakeService(lifetime: TimeSpan.Zero);

        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);
        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);

        Assert.AreEqual(2, index.Streams);
    }

    [TestMethod]
    public async Task CustomSearch_AFailedFirstBuildFailsFastUntilTheRetryWindowPasses()
    {
        var index = MakeIndex([], fail: new InvalidOperationException("Azure Search service is unavailable"));
        var service = MakeService();

        _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1));
        var fast = await Assert.ThrowsExactlyAsync<RankedSearchUnavailableException>(
            () => service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1));

        Assert.AreEqual(1, index.Streams);
        Assert.IsInstanceOfType<InvalidOperationException>(fast.InnerException);
    }

    [TestMethod]
    public async Task CustomSearch_AFailedFirstBuildIsRetriedAfterTheWindow()
    {
        var index = MakeIndex([], fail: new InvalidOperationException("Azure Search service is unavailable"));
        var service = MakeService(retryAfterFailure: TimeSpan.Zero);

        for (var i = 0; i < 2; i++)
        {
            _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1));
        }

        Assert.AreEqual(2, index.Streams);
    }

    [TestMethod]
    public async Task CustomSearch_AFailedRebuildServesTheExpiredList()
    {
        var songs = new List<Song> { await MakeSong("Jingle Bells", 1, 1) };
        var index = MakeIndex(songs);
        var service = MakeService(lifetime: TimeSpan.Zero);

        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);
        index.Fail = new AggregateException(new InvalidOperationException("rejected"));
        var stale = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);
        var again = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);

        Assert.AreEqual("Jingle Bells", stale.Songs.Single().Title);
        Assert.AreEqual(1, again.TotalCount);
        // The second request is inside RetryAfterFailure, so it doesn't try again
        Assert.AreEqual(2, index.Streams);
    }

    [TestMethod]
    public async Task CustomSearch_RunsAtMostMaxConcurrentBuilds()
    {
        var songs = new List<Song> { await MakeSong("Jingle Bells", 1, 1) };
        var gate = new TaskCompletionSource();
        var index = MakeIndex(songs, gate.Task);
        var service = MakeService(maxConcurrentBuilds: 1);

        var holiday = service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);
        var halloween = service.CustomSearch(index.Mock.Object, CustomSearch.Halloween, Salsa, 1);
        await Task.Delay(50);
        var startedWhileGated = index.Streams;
        gate.SetResult();
        _ = await Task.WhenAll(holiday, halloween);

        Assert.AreEqual(1, startedWhileGated);
        Assert.AreEqual(2, index.Streams);
    }

    [TestMethod]
    public async Task CustomSearch_KeepsTheListItJustBuilt()
    {
        var songs = new List<Song> { await MakeSong("Jingle Bells", 1, 1) };
        var index = MakeIndex(songs);
        var service = MakeService(maxLists: 1);

        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Halloween, Salsa, 1);
        var gate = new TaskCompletionSource();
        index.Gate = gate.Task;
        // The Holiday build starts, then Halloween is used while it runs
        var holiday = service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);
        await Task.Delay(30);
        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Halloween, Salsa, 1);
        await Task.Delay(30);
        gate.SetResult();
        _ = await holiday;
        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);

        Assert.AreEqual(2, index.Streams);
        Assert.AreEqual(1, service.ListCount);
    }

    [TestMethod]
    [DataRow(3, 3)]
    [DataRow(99, 3)]
    [DataRow(int.MaxValue, 3)]
    [DataRow(-5, 1)]
    public async Task CustomSearch_ClampsThePageToTheList(int page, int served)
    {
        var songs = new List<Song>();
        for (var i = 0; i < 5; i++)
        {
            songs.Add(await MakeSong($"Song {i}", taggers: 5 - i, votes: 1));
        }
        var index = MakeIndex(songs);

        var results = await MakeService().CustomSearch(
            index.Mock.Object, CustomSearch.Holiday, Salsa, page, pageSize: 2);

        Assert.AreEqual(served, results.CurrentPage);
        Assert.AreEqual(served == 3 ? "Song 4" : "Song 0", results.Songs.First().Title);
    }

    [TestMethod]
    public async Task CustomSearch_AppliesTheFilterForAnIndexThatDoesNot()
    {
        var songs = new List<Song>
        {
            await MakeSong("Jingle Bells", taggers: 2, votes: 1),
            await MakeSong("Untagged", taggers: 0, votes: 9),
        };
        var index = MakeIndex(songs, appliesFilters: false);

        var results = await MakeService().CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);

        Assert.AreEqual(1, results.TotalCount);
        Assert.AreEqual("Jingle Bells", results.Songs.Single().Title);
    }

    [TestMethod]
    public async Task CustomSearch_KeepsAtMostMaxLists()
    {
        var songs = new List<Song> { await MakeSong("Jingle Bells", 1, 1) };
        var index = MakeIndex(songs);
        var service = MakeService(maxLists: 1);

        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);
        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Halloween, Salsa, 1);
        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);

        Assert.AreEqual(1, service.ListCount);
        Assert.AreEqual(3, index.Streams);
    }

    [TestMethod]
    public async Task Snapshot_DescribesEachListAndRemoveAndClearDropThem()
    {
        var songs = new List<Song> { await MakeSong("Jingle Bells", 1, 1) };
        var index = MakeIndex(songs);
        var service = MakeService();

        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Holiday, Salsa, 1);
        _ = await service.CustomSearch(index.Mock.Object, CustomSearch.Halloween, null, 1);
        var snapshot = service.Snapshot();

        Assert.AreEqual(2, snapshot.Count);
        // Most recently used first
        Assert.AreSame(CustomSearch.Halloween, snapshot[0].Search);
        Assert.IsNull(snapshot[0].Dance);
        Assert.AreEqual("SLS", snapshot[1].Dance.Id);
        Assert.AreEqual(1, snapshot[1].List.Songs.Count);
        Assert.IsFalse(snapshot[1].Expired || snapshot[1].Building);

        Assert.IsTrue(service.Remove(snapshot[0].Key));
        Assert.AreEqual(1, service.ListCount);
        service.Clear();
        Assert.AreEqual(0, service.ListCount);
    }

    [TestMethod]
    public async Task CustomSearchTop_SkipsSongsThatFailTheTest()
    {
        var songs = new List<Song>
        {
            await MakeSong("Not On Spotify", taggers: 9, votes: 1, spotify: false),
            await MakeSong("Jingle Bell Rock", taggers: 5, votes: 1),
            await MakeSong("Sleigh Ride", taggers: 3, votes: 1),
            await MakeSong("Silver Bells", taggers: 1, votes: 1),
        };
        var index = MakeIndex(songs);

        var top = await MakeService().CustomSearchTop(index.Mock.Object, CustomSearch.Holiday, Salsa, 2,
            s => s.GetPurchaseId(ServiceType.Spotify) != null);

        CollectionAssert.AreEqual(
            new[] { "Jingle Bell Rock", "Sleigh Ride" }, top.Select(s => s.Title).ToArray());
    }
}
