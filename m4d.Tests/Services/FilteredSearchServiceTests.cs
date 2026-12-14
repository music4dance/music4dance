#nullable disable

using Azure.Search.Documents;

using m4d.Services;
using m4dModels;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

namespace m4d.Tests.Services;

/// <summary>
/// FilteredSearchService over a mocked SongIndex: StreamAll yields the candidates in the order
/// the index would, CountMatches says how many there are, and LoadSongsInOrder loads a page by id.
/// </summary>
[TestClass]
public class FilteredSearchServiceTests
{
    private static List<Song> MakeSongs(int count) =>
        [.. Enumerable.Range(1, count).Select(i => new Song { SongId = Guid.NewGuid(), Title = $"Song {i}" })];

    private static async IAsyncEnumerable<Song> Stream(IEnumerable<Song> songs)
    {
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
        public List<List<string>> Orders { get; } = [];
        public long Count { get; set; }
    }

    private static Index MakeIndex(IReadOnlyList<Song> songs)
    {
        var index = new Index { Count = songs.Count };
        index.Mock
            .Setup(m => m.CountMatches(It.IsAny<string>(), It.IsAny<SearchOptions>(), It.IsAny<CruftFilter>()))
            .Returns(() => Task.FromResult(index.Count));
        index.Mock
            .Setup(m => m.StreamAll(It.IsAny<string>(), It.IsAny<SearchOptions>(), It.IsAny<CruftFilter>()))
            .Returns<string, SearchOptions, CruftFilter>((_, options, _) =>
            {
                index.Streams++;
                index.Orders.Add([.. options.OrderBy]);
                return Stream(songs);
            });
        index.Mock
            .Setup(m => m.LoadSongsInOrder(It.IsAny<IReadOnlyList<Guid>>()))
            .Returns<IReadOnlyList<Guid>>(ids => Task.FromResult<IReadOnlyList<Song>>(
                [.. ids.Select(id => songs.First(s => s.SongId == id))]));
        return index;
    }

    private static FilteredSearchService MakeService(int maxMatches = 100_000, TimeSpan? indexDelay = null,
        ISearchServiceManager searchService = null) =>
        new(NullLogger<FilteredSearchService>.Instance, searchService)
        {
            MaxMatches = maxMatches,
            IndexDelay = indexDelay ?? TimeSpan.Zero,
        };

    private static Song Edited(Song song, string user)
    {
        song.ModifiedBy.Add(new ModifiedRecord { UserName = user });
        return song;
    }

    // Keeps the odd-numbered songs
    private static FilteredSearchRequest Request(string key = "odd", string user = "dwgray",
        SearchOptions options = null) =>
        new(key, null, options ?? new SearchOptions(), CruftFilter.NoCruft,
            s => int.Parse(s.Title["Song ".Length..]) % 2 == 1,
            new HashSet<string> { user });

    private static string[] Titles(SearchResults results) => [.. results.Songs.Select(s => s.Title)];

    [TestMethod]
    public async Task Search_PagesThroughOneListStreamedOnce()
    {
        var index = MakeIndex(MakeSongs(10));
        var service = MakeService();

        var first = await service.Search(index.Mock.Object, Request(), page: 1, pageSize: 2);
        var second = await service.Search(index.Mock.Object, Request(), page: 2, pageSize: 2);
        var third = await service.Search(index.Mock.Object, Request(), page: 3, pageSize: 2);

        CollectionAssert.AreEqual(new[] { "Song 1", "Song 3" }, Titles(first));
        CollectionAssert.AreEqual(new[] { "Song 5", "Song 7" }, Titles(second));
        CollectionAssert.AreEqual(new[] { "Song 9" }, Titles(third));
        Assert.AreEqual(5, first.TotalCount);
        Assert.AreEqual(2, second.CurrentPage);
        Assert.AreEqual(1, index.Streams);
    }

    [TestMethod]
    public async Task Search_APagePastTheEndIsEmpty()
    {
        var index = MakeIndex(MakeSongs(4));

        var results = await MakeService().Search(index.Mock.Object, Request(), page: 5, pageSize: 2);

        Assert.AreEqual(0, results.Songs.Count());
        Assert.AreEqual(2, results.TotalCount);
        Assert.AreEqual(5, results.CurrentPage);
    }

    [TestMethod]
    public async Task Build_KeepsTheSearchOrderWithSongIdLast()
    {
        var index = MakeIndex(MakeSongs(2));
        var service = MakeService();
        var sorted = new SearchOptions();
        sorted.OrderBy.Add("Title asc");

        _ = await service.Search(index.Mock.Object, Request("sorted", options: sorted), 1, 25);
        _ = await service.Search(index.Mock.Object, Request("relevance"), 1, 25);

        CollectionAssert.AreEqual(new[] { "Title asc", "SongId asc" }, index.Orders[0]);
        CollectionAssert.AreEqual(new[] { "search.score() desc", "SongId asc" }, index.Orders[1]);
        CollectionAssert.AreEqual(new[] { "Title asc" }, sorted.OrderBy.ToArray(),
            "The caller's options are left as they were");
    }

    [TestMethod]
    public async Task Search_SeparateKeysGetSeparateLists()
    {
        var index = MakeIndex(MakeSongs(4));
        var service = MakeService();

        _ = await service.Search(index.Mock.Object, Request("a"), 1, 25);
        _ = await service.Search(index.Mock.Object, Request("b"), 1, 25);
        _ = await service.Search(index.Mock.Object, Request("a"), 2, 25);

        Assert.AreEqual(2, index.Streams);
        Assert.AreEqual(2, service.ListCount);
    }

    [TestMethod]
    public async Task InvalidateUser_DropsOnlyTheListsNamingThatUser()
    {
        var index = MakeIndex(MakeSongs(4));
        var service = MakeService();
        _ = await service.Search(index.Mock.Object, Request("mine", user: "DWGray"), 1, 25);
        _ = await service.Search(index.Mock.Object, Request("theirs", user: "batch-s"), 1, 25);

        Assert.AreEqual(1, service.InvalidateUser("dwgray"));

        Assert.AreEqual(1, service.ListCount);
        _ = await service.Search(index.Mock.Object, Request("theirs", user: "batch-s"), 1, 25);
        Assert.AreEqual(2, index.Streams, "The other user's list is still cached");
        _ = await service.Search(index.Mock.Object, Request("mine", user: "DWGray"), 1, 25);
        Assert.AreEqual(3, index.Streams, "The invalidated list is rebuilt");
    }

    [TestMethod]
    public async Task Build_FailsPastMaxMatchesWithoutStreaming()
    {
        var index = MakeIndex(MakeSongs(4));
        var service = MakeService(maxMatches: 3);

        var ex = await Assert.ThrowsExactlyAsync<FilteredSearchTooLargeException>(
            () => service.Search(index.Mock.Object, Request(), 1, 25));
        Assert.AreEqual(4, ex.Count);

        // Within the retry window the cache doesn't try again, but still says why
        _ = await Assert.ThrowsExactlyAsync<FilteredSearchTooLargeException>(
            () => service.Search(index.Mock.Object, Request(), 1, 25));
        Assert.AreEqual(0, index.Streams);
    }

    [TestMethod]
    public async Task StreamAll_YieldsEveryMatchInOrder()
    {
        var index = MakeIndex(MakeSongs(7));

        var songs = new List<Song>();
        await foreach (var song in MakeService().StreamAll(index.Mock.Object, Request()))
        {
            songs.Add(song);
        }

        CollectionAssert.AreEqual(
            new[] { "Song 1", "Song 3", "Song 5", "Song 7" },
            songs.Select(s => s.Title).ToArray());
    }

    [TestMethod]
    public async Task Snapshot_ShowsTheKeyAndUsers()
    {
        var index = MakeIndex(MakeSongs(4));
        var service = MakeService();
        _ = await service.Search(index.Mock.Object, Request("mine", user: "DWGray"), 1, 25);

        var entry = service.Snapshot().Single();

        StringAssert.EndsWith(entry.Key, "|filtered|NoCruft|mine");
        Assert.AreEqual("mine", entry.Info.Key);
        CollectionAssert.AreEqual(new[] { "dwgray" }, entry.Info.Users.ToArray());
        Assert.AreEqual(2, entry.List.Count);
    }

    [TestMethod]
    public async Task SearchFrom_PagesByTheExactOffset()
    {
        var index = MakeIndex(MakeSongs(10));

        var results = await MakeService().SearchFrom(index.Mock.Object, Request(), skip: 1, size: 2,
            query: "shown");

        CollectionAssert.AreEqual(new[] { "Song 3", "Song 5" }, Titles(results));
        Assert.AreEqual("shown", results.Query);
    }

    [TestMethod]
    public async Task Build_IgnoresABlankSortEntry()
    {
        var index = MakeIndex(MakeSongs(2));
        var options = new SearchOptions();
        options.OrderBy.Add(" ");

        _ = await MakeService().Search(index.Mock.Object, Request(options: options), 1, 25);

        CollectionAssert.AreEqual(new[] { "search.score() desc", "SongId asc" }, index.Orders[0]);
    }

    [TestMethod]
    public async Task SongsSaved_DropsListsNamingAnEditorOrHoldingTheSong()
    {
        var songs = MakeSongs(4);
        var index = MakeIndex(songs);
        var service = MakeService();
        _ = await service.Search(index.Mock.Object, Request("editor", user: "dwgray"), 1, 25);
        _ = await service.Search(index.Mock.Object, Request("holder", user: "batch-s"), 1, 25);
        _ = await service.Search(index.Mock.Object, Request("other", user: "tempo-bot"), 1, 25);

        // Song 1 is in every list (it's odd); Song 2 is in none, and dwgray edited it
        Assert.AreEqual(1, service.SongsSaved([Edited(songs[1], "DWGray")]));
        Assert.AreEqual(2, service.ListCount);

        // An undo takes Song 1 out: every list holding it goes
        Assert.AreEqual(2, service.SongsSaved([songs[0]]));
        Assert.AreEqual(0, service.ListCount);
    }

    [TestMethod]
    public async Task SongsSaved_ArrivesThroughTheSearchServiceManager()
    {
        Action<IReadOnlyCollection<Song>> handler = null;
        var manager = new Mock<ISearchServiceManager>();
        manager
            .Setup(m => m.AddSongsSavedHandler(It.IsAny<Action<IReadOnlyCollection<Song>>>()))
            .Callback<Action<IReadOnlyCollection<Song>>>(h => handler = h);
        var songs = MakeSongs(2);
        var index = MakeIndex(songs);
        var service = MakeService(searchService: manager.Object);
        _ = await service.Search(index.Mock.Object, Request(), 1, 25);

        Assert.IsNotNull(handler);
        handler([songs[0]]);

        Assert.AreEqual(0, service.ListCount);
    }

    [TestMethod]
    public async Task SongsSaved_DropsAListRebuiltBeforeTheIndexCaughtUp()
    {
        var songs = MakeSongs(4);
        var index = MakeIndex(songs);
        var service = MakeService(indexDelay: TimeSpan.FromMilliseconds(100));
        _ = await service.Search(index.Mock.Object, Request(), 1, 25);

        _ = service.SongsSaved([songs[0]]);
        // Rebuilt straight away, as if from the index before the save was searchable
        _ = await service.Search(index.Mock.Object, Request(), 1, 25);
        Assert.AreEqual(1, service.ListCount);

        for (var i = 0; i < 50 && service.ListCount > 0; i++)
        {
            await Task.Delay(50);
        }

        Assert.AreEqual(0, service.ListCount, "The second pass drops the rebuilt list");
    }
}
