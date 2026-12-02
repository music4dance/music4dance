using DanceLibrary;

namespace m4dModels.Tests;

[TestClass]
public class CustomSearchTests
{
    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        await DanceMusicTester.LoadDances();
    }

    private static Song MakeSong(string history)
    {
        var song = new Song { SongId = Guid.NewGuid() };
        SongProperty.Load(history, song.SongProperties);
        return song;
    }

    #region Definitions

    [TestMethod]
    [DataRow("holiday", "holiday")]
    [DataRow("Christmas", "holiday")]
    [DataRow("HALLOWEEN", "halloween")]
    [DataRow("broadway", "broadway")]
    [DataRow("easter", null)]
    [DataRow("", null)]
    [DataRow(null, null)]
    public void Find_MapsUrlNamesToOneSearch(string name, string key)
    {
        Assert.AreEqual(key, CustomSearch.Find(name)?.Key);
    }

    // The same songs as the filters CreateCustomSearchFilter wrote inline before the definitions
    [TestMethod]
    public void ODataFilter_IsBuiltFromTheTagSet()
    {
        Assert.AreEqual(
            "(OtherTags/any(t: t eq 'Holiday') or GenreTags/any(t: t eq 'Christmas' or t eq 'Holiday')) and OtherTags/all(t: t ne 'Halloween')",
            CustomSearch.Holiday.ODataFilter);
        Assert.AreEqual("OtherTags/any(t: t eq 'Halloween')", CustomSearch.Halloween.ODataFilter);
        Assert.AreEqual(
            "GenreTags/any(t: t eq 'Broadway' or t eq 'Show Tunes' or t eq 'Musicals' or t eq 'Broadway And Vocal')",
            CustomSearch.Broadway.ODataFilter);
    }

    [TestMethod]
    public void ODataFilterFor_ADance_AddsItsCanonicalName()
    {
        var filter = CustomSearch.Halloween.ODataFilterFor(Dances.Instance.DanceFromName("quickstep"));

        Assert.AreEqual("DanceTags/any(t: t eq 'Quickstep') and (OtherTags/any(t: t eq 'Halloween'))", filter);
    }

    [TestMethod]
    public void Description_ListsEachTagValueOnce()
    {
        Assert.AreEqual("\"Holiday\" or \"Christmas\"", CustomSearch.Holiday.Description);
        Assert.AreEqual(
            "\"Broadway\" or \"Show Tunes\" or \"Musicals\" or \"Broadway And Vocal\"",
            CustomSearch.Broadway.Description);
    }

    #endregion

    #region Playlist names

    [TestMethod]
    [DataRow("Holiday Salsa", "holiday", "SLS")]
    [DataRow("holiday slow waltz", "holiday", "SWZ")]
    [DataRow("Halloween West Coast Swing", "halloween", "WCS")]
    [DataRow("Broadway Slow Foxtrot", "broadway", "SFT")]
    [DataRow("Salsa", null, null)]
    [DataRow("Holiday Salsa Mix", null, null)]
    [DataRow("Christmas Salsa", null, null)]
    [DataRow("Holidays", null, null)]
    [DataRow(null, null, null)]
    public void FromPlaylistName_RecognizesTheNamesPlaylistNameGives(string name, string key, string danceId)
    {
        var found = CustomSearch.FromPlaylistName(name);

        Assert.AreEqual(key, found?.Search.Key);
        Assert.AreEqual(danceId, found?.Dance.Id);
    }

    [TestMethod]
    public void PlaylistName_RoundTripsForEveryDance()
    {
        foreach (var search in CustomSearch.All)
        {
            foreach (var dance in Dances.Instance.AllDanceTypes)
            {
                var found = CustomSearch.FromPlaylistName(search.PlaylistName(dance.Name));
                Assert.AreSame(search, found?.Search, dance.Name);
                Assert.AreEqual(dance.Id, found?.Dance.Id, dance.Name);
            }
        }
    }

    #endregion

    #region CountTaggers

    [TestMethod]
    public void CountTaggers_CountsEachUserOnce()
    {
        var song = MakeSong(
            ".Create=\tUser=alice\tTitle=Jingle Bell Rock\tTag+=Holiday:Other|Christmas:Music\t" +
            ".Edit=\tUser=batch-s\tTag+=Christmas:Music|Holiday:Music\t" +
            ".Edit=\tUser=alice\tTag+=Holiday:Music\t" +
            ".Edit=\tUser=bob\tTag+=Pop:Music");

        Assert.AreEqual(2, CustomSearch.Holiday.CountTaggers(song));
        Assert.AreEqual(0, CustomSearch.Halloween.CountTaggers(song));
    }

    [TestMethod]
    public void Taggers_ListsEachUserWithTheTagsTheyHold()
    {
        var song = MakeSong(
            ".Create=	User=alice	Title=Jingle Bell Rock	Tag+=Holiday:Other|Christmas:Music	" +
            ".Edit=	User=batch-s	Tag+=Christmas:Music	" +
            ".Edit=	User=bob	Tag+=Pop:Music");

        var taggers = CustomSearch.Holiday.Taggers(song);

        CollectionAssert.AreEqual(new[] { "alice", "batch-s" }, taggers.Select(t => t.User).ToArray());
        CollectionAssert.AreEqual(new[] { "Christmas:Music", "Holiday:Other" }, taggers[0].Tags.ToArray());
    }

    [TestMethod]
    public void CountTaggers_DropsAUserWhoRemovedAllTheirTags()
    {
        var song = MakeSong(
            ".Create=\tUser=alice\tTitle=Sway\tTag+=Holiday:Other|Christmas:Music\t" +
            ".Edit=\tUser=bob\tTag+=Holiday:Other\t" +
            ".Edit=\tUser=alice\tTag-=Holiday:Other\t" +
            ".Edit=\tUser=bob\tTag-=Holiday:Other");

        // Alice still has Christmas:Music
        Assert.AreEqual(1, CustomSearch.Holiday.CountTaggers(song));
    }

    [TestMethod]
    public void CountTaggers_DeleteTagRemovesItFromEveryone()
    {
        var song = MakeSong(
            ".Create=\tUser=alice\tTitle=Thriller\tTag+=Halloween:Other\t" +
            ".Edit=\tUser=bob\tTag+=Halloween:Other\t" +
            ".Edit=\tUser=dwgray\tDeleteTag=Halloween:Other\t" +
            ".Edit=\tUser=carol\tTag+=Halloween:Other");

        Assert.AreEqual(1, CustomSearch.Halloween.CountTaggers(song));
    }

    [TestMethod]
    public void CountTaggers_IgnoresDanceLevelTags()
    {
        var song = MakeSong(
            ".Create=\tUser=alice\tTitle=Monster Mash\tTag+:CHA=Halloween:Other\t" +
            ".Edit=\tUser=bob\tTag+=Halloween:Other");

        Assert.AreEqual(1, CustomSearch.Halloween.CountTaggers(song));
    }

    [TestMethod]
    public void CountTaggers_ResolvesAliasesToTheirPrimary()
    {
        var holiday = new TagGroup("Holiday:Other");
        var typo = new TagGroup("Hoiday:Other") { PrimaryId = "Holiday:Other" };
        var manager = new TagManager([holiday, typo, new TagGroup("Christmas:Music")]);
        var song = MakeSong(
            ".Create=\tUser=alice\tTitle=Santa Baby\tTag+=Hoiday:Other\t" +
            ".Edit=\tUser=bob\tTag+=holiday");

        Assert.AreEqual(2, CustomSearch.Holiday.CountTaggers(song, manager));
        Assert.AreEqual(1, CustomSearch.Holiday.CountTaggers(song));
    }

    #endregion
}
