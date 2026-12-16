using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;

namespace m4dModels.Tests;

/// <summary>
/// The UserVotes index field (architecture/runbooks/user-votes-index-operations.md): one entry per user
/// and dance with a non-zero net vote, written only when the live index has the field.
/// </summary>
[TestClass]
public class SongIndexUserVotesTests
{
    private static DanceMusicCoreService _dms;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
        _dms = await DanceMusicTester.CreateServiceWithUsers("SongIndexUserVotes");
    }

    private static Task<Song> CreateSong(string history) =>
        Song.Create(
            ".Create=\tUser=Alice\tTime=01/01/2024 10:00:00 AM\tTitle=Test Song\tArtist=Test Artist\t" +
            history, _dms);

    private static SearchDocument Document(Song song, IndexCapabilities capabilities)
    {
        var index = new TestSongIndex();
        index.AttachToService(_dms);
        return (SearchDocument)index.CallDocumentFromSong(song, capabilities);
    }

    [TestMethod]
    public void BuildIndex_HasFilterableOnlyUserVotesCollection()
    {
        var field = new TestSongIndex().BuildIndexFields().Single(f => f.Name == SongIndex.UserVotesField);

        Assert.AreEqual(SearchFieldDataType.Collection(SearchFieldDataType.String), field.Type);
        Assert.IsTrue(field.IsFilterable);
        Assert.IsFalse(field.IsSearchable);
        Assert.IsFalse(field.IsFacetable);
        Assert.IsFalse(field.IsSortable);
    }

    [TestMethod]
    public async Task DocumentFromSong_IncludesUserVotesOnlyWhenIndexHasField()
    {
        var song = await CreateSong("DanceRating=SLS+1\tTag+=Salsa:Dance");

        Assert.IsFalse(Document(song, null).ContainsKey(SongIndex.UserVotesField));
        Assert.IsFalse(Document(song, new IndexCapabilities(Artists: true))
            .ContainsKey(SongIndex.UserVotesField));

        var doc = Document(song, new IndexCapabilities(UserVotes: true));
        CollectionAssert.AreEqual(new[] { "alice|SLS|+" }, (string[])doc[SongIndex.UserVotesField]);
        Assert.IsFalse(doc.ContainsKey(Song.ArtistsField), "Each capability writes only its own field");
    }

    [TestMethod]
    public async Task BuildUserVotes_NetsEachUsersVotesAcrossEdits()
    {
        var song = await CreateSong(
            "DanceRating=SLS+1\tDanceRating=CHA+1\tTag+=Salsa:Dance|Cha Cha:Dance\t" +
            ".Edit=\tUser=bob\tTime=02/01/2024 10:00:00 AM\tDanceRating=SLS-1\t" +
            ".Edit=\tUser=Alice\tTime=03/01/2024 10:00:00 AM\tDanceRating=CHA-1\tDanceRating=RMB+1\t" +
            ".Edit=\tUser=batch-s|P\tTime=04/01/2024 10:00:00 AM\tDanceRating=RMB+3");

        // Alice's CHA nets to zero and is left out; users are lowercased; proxies count
        CollectionAssert.AreEqual(
            new[] { "alice|RMB|+", "alice|SLS|+", "batch-s|RMB|+", "bob|SLS|-" },
            SongIndex.BuildUserVotes(song));
    }

    [TestMethod]
    public async Task BuildUserVotes_LeavesOutGroupVotes()
    {
        var song = await CreateSong("DanceRating=LTN+1\tDanceRating=SLS+1");

        CollectionAssert.AreEqual(new[] { "alice|SLS|+" }, SongIndex.BuildUserVotes(song));
    }

    [TestMethod]
    public async Task UserDanceVotes_AgreesWithNormalizedUserDanceRating()
    {
        var song = await CreateSong(
            "DanceRating=SLS+1\tDanceRating=CHA+1\t" +
            ".Edit=\tUser=bob\tTime=02/01/2024 10:00:00 AM\tDanceRating=SLS-1\tDanceRating=CHA+2\t" +
            ".Edit=\tUser=Alice\tTime=03/01/2024 10:00:00 AM\tDanceRating=SLS+1");

        var votes = song.UserDanceVotes();
        foreach (var user in new[] { "alice", "bob" })
        {
            foreach (var dance in new[] { "SLS", "CHA", "RMB" })
            {
                var expected = song.NormalizedUserDanceRating(user, dance);
                var actual = votes.TryGetValue((user, dance), out var net) ? Math.Sign(net) : 0;
                Assert.AreEqual(expected, actual, $"{user} {dance}");
            }
        }

        Assert.AreEqual(2, votes[("alice", "SLS")]);
    }

    [TestMethod]
    public async Task GetCapabilitiesAsync_ReadsEachField()
    {
        var index = new TestSongIndex();
        index.AttachToService(_dms);

        // The in-memory index reports both optional fields
        Assert.AreEqual(IndexCapabilities.All, await index.GetCapabilitiesAsync());
    }
}
