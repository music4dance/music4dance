namespace m4dModels.Tests;

[TestClass]
public class SeasonalTagCleanupTests
{
    private const string MixId = "37i9dQZF1EIfX2pItkYYxh";
    private const string EditorialId = "37i9dQZF1DX5vMTfJy5XKE";
    private const string TrackId = "2wspDTFcNKCVPqfDCpQ4U4";

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext context)
    {
        await DanceMusicTester.LoadDances();
    }

    private static async Task<DanceMusicCoreService> GetService() =>
        await DanceMusicTester.CreateServiceWithUsers("SeasonalTagCleanup");

    private static PlayList Playlist(string id, string tags, params string[] tracks) => new()
    {
        Id = id, Type = PlayListType.SongsFromSpotify, User = "Spotify", Tags = tags,
        SongIds = string.Join("|", tracks),
    };

    private static SeasonalTagCleanup Cleanup(params PlayList[] playlists) =>
        new(playlists.Select(p => (p, "spotify")));

    private static readonly PlayList s_mix =
        Playlist(MixId, "BCH|||Holiday:Other|Halloween:Other", TrackId);

    // Imported from the Bachata Halloween mix: the create block is the playlist's owner
    private static string MixSong(string title = "Buscaré", string extra = "", string playlist = MixId,
        string track = TrackId) =>
        $".Create=\tUser=spotify|P\tTime=11/23/2026 08:04:43\tTitle={title}\tArtist=Akai Rojas\t" +
        $"Album:00=Buscaré\tTrack:00=1\tTag+=Bachata:Dance|Halloween:Other|Holiday:Other\tDanceRating=BCH+1\t" +
        $"Playlist={playlist}\tPurchase:00:SS={track}{extra}";

    // The same import merged into a song that already existed: an edit block, with no Playlist=
    private static string MergedMixSong() =>
        $".Create=\tUser=dwgray\tTime=01/01/2020 10:00:00\tTitle=Buscaré\tArtist=Akai Rojas\t" +
        $"Album:00=Buscaré\tTrack:00=1\tPurchase:00:SS={TrackId}\t" +
        $".Edit=\tUser=spotify|P\tTime=11/23/2026 08:04:43\tTag+=Bachata:Dance|Halloween:Other|Holiday:Other\tDanceRating=BCH+1";

    // A Spotify-only song with Spotify's artist genres, one of them Christmas
    private static string GenreSong(string title, string extra = "") =>
        $".Create=\tUser=dwgray\tTime=01/01/2020 10:00:00\tTitle={title}\tArtist=Frank Sinatra\t" +
        $"Album:00=The Very Good Years\tTrack:00=3\tDanceRating=FXT+1\tTag+=Foxtrot:Dance\t" +
        $".Edit=\tUser=batch-s|P\tTime=01/02/2020 10:00:00\tTag+=Adult Standards:Music|Christmas:Music{extra}";

    private static async Task<Song> Load(string props, DanceMusicCoreService service)
    {
        var song = new Song();
        await song.Load(props, service);
        return song;
    }

    private static ApplicationUser FindUser(string name) => new(name, true);

    [TestMethod]
    public async Task Mix_RemovesItsSongTags_KeepsTheDance()
    {
        var service = await GetService();
        var song = await Load(MixSong(), service);
        var cleanup = Cleanup(s_mix);

        var removals = cleanup.Plan(song);

        Assert.HasCount(1, removals);
        Assert.AreEqual("spotify", removals[0].UserName);
        CollectionAssert.AreEquivalent(new[] { "Halloween:Other", "Holiday:Other" }, removals[0].Tags.Tags);
        StringAssert.StartsWith(removals[0].Reason, SeasonalTagCleanup.MixReason);

        Assert.HasCount(1, SeasonalTagCleanup.Apply(song, removals, FindUser, service.DanceStats));
        CollectionAssert.AreEqual(new[] { "Bachata:Dance" }, song.GetUserTags("spotify").Tags);
        Assert.IsTrue(song.DanceRatings.Any(dr => dr.DanceId == "BCH"), "The dance rating stays");

        var reloaded = await Load(song.Serialize(null), service);
        CollectionAssert.AreEqual(new[] { "Bachata:Dance" }, reloaded.GetUserTags("spotify").Tags);
        Assert.IsEmpty(Cleanup(s_mix).Plan(reloaded), "A second run finds nothing");
    }

    [TestMethod]
    public async Task Mix_KeepsATagACuratedPlaylistOfTheSameUserGave()
    {
        var service = await GetService();
        var song = await Load(MixSong(), service);
        var editorial = Playlist(EditorialId, "|||Holiday:Other|New Holiday Music:Other", TrackId);

        var removals = Cleanup(s_mix, editorial).Plan(song);

        Assert.HasCount(1, removals);
        CollectionAssert.AreEqual(new[] { "Halloween:Other" }, removals[0].Tags.Tags);
    }

    [TestMethod]
    public async Task Mix_LeavesOtherUsersTagsAlone()
    {
        var service = await GetService();
        var song = await Load(
            MixSong(extra: "\t.Edit=\tUser=MatthewDavid|P\tTime=11/24/2026 08:00:00\tTag+=Halloween:Other"),
            service);

        var removals = Cleanup(s_mix).Plan(song);
        _ = SeasonalTagCleanup.Apply(song, removals, FindUser, service.DanceStats);

        Assert.IsTrue(removals.All(r => r.UserName == "spotify"));
        CollectionAssert.Contains(song.GetUserTags("MatthewDavid").Tags, "Halloween:Other");
    }

    [TestMethod]
    public async Task Mix_SongNotInTheMix_IsLeftAlone()
    {
        var service = await GetService();
        var song = await Load(MixSong(playlist: EditorialId), service);
        var other = Playlist(MixId, "BCH|||Holiday:Other|Halloween:Other", "someOtherTrack");

        Assert.IsEmpty(Cleanup(other).Plan(song));
    }

    [TestMethod]
    public async Task Mix_MergedImport_FoundBySongIds()
    {
        var service = await GetService();
        var song = await Load(MergedMixSong(), service);

        var removals = Cleanup(s_mix).Plan(song);

        Assert.HasCount(1, removals);
        CollectionAssert.AreEquivalent(new[] { "Halloween:Other", "Holiday:Other" }, removals[0].Tags.Tags);
    }

    [TestMethod]
    public async Task Mix_SpotifyIdMoved_FoundByTheSongsPlaylistRecord()
    {
        var service = await GetService();
        // The mix stored the id the song had at import; the song now has another one
        var song = await Load(MixSong(track: "newTrackId"), service);

        var removals = Cleanup(s_mix).Plan(song);

        Assert.HasCount(1, removals);
        CollectionAssert.AreEquivalent(new[] { "Halloween:Other", "Holiday:Other" }, removals[0].Tags.Tags);
    }

    [TestMethod]
    public async Task Mix_KeepsACuratedTag_WhenTheCuratedIdWasLaterRemoved()
    {
        var service = await GetService();
        // The editorial playlist stored an id the song had, which was later removed from it
        var song = await Load(
            MixSong(extra: "\tPurchase:00:SS=oldTrackId\t.Edit=\tUser=batch-s|P\tTime=11/24/2026 08:00:00" +
                "\tPurchase-:00:SS=oldTrackId"),
            service);
        CollectionAssert.DoesNotContain(
            song.GetPurchaseIds(MusicService.GetService(ServiceType.Spotify)).ToList(), "oldTrackId");
        var editorial = Playlist(EditorialId, "|||Holiday:Other", "oldTrackId");

        var removals = Cleanup(s_mix, editorial).Plan(song);

        Assert.HasCount(1, removals);
        CollectionAssert.AreEqual(new[] { "Halloween:Other" }, removals[0].Tags.Tags);
    }

    [TestMethod]
    public async Task Apply_SkipsARemovalWithNoAccount()
    {
        var service = await GetService();
        var song = await Load(MixSong(), service);
        var removals = Cleanup(s_mix).Plan(song);

        Assert.IsEmpty(SeasonalTagCleanup.Apply(song, removals, _ => null, service.DanceStats));
        CollectionAssert.Contains(song.GetUserTags("spotify").Tags, "Halloween:Other");
    }

    [TestMethod]
    public async Task Genre_Unsupported_IsRemoved()
    {
        var service = await GetService();
        var song = await Load(
            GenreSong("Witchcraft", "\t.Edit=\tUser=batch-i|P\tTime=01/03/2020 10:00:00\tTag+=Jazz:Music"),
            service);

        var removals = Cleanup().Plan(song);

        Assert.HasCount(1, removals);
        Assert.AreEqual("batch-s", removals[0].UserName);
        Assert.AreEqual(SeasonalTagCleanup.GenreReason, removals[0].Reason);
        CollectionAssert.AreEqual(new[] { "Christmas:Music" }, removals[0].Tags.Tags);

        Assert.HasCount(1, SeasonalTagCleanup.Apply(song, removals, FindUser, service.DanceStats));
        CollectionAssert.AreEqual(new[] { "Adult Standards:Music" }, song.GetUserTags("batch-s").Tags);
    }

    [TestMethod]
    [DataRow("White Christmas", "")]
    [DataRow("Let It Snow", "")]
    [DataRow("Witchcraft", "\t.Edit=\tUser=batch-i|P\tTime=01/03/2020 10:00:00\tTag+=Holiday:Music")]
    [DataRow("Witchcraft", "\t.Edit=\tUser=dwgray\tTime=01/03/2020 10:00:00\tTag+=Christmas:Other")]
    [DataRow("Witchcraft", "\t.Edit=\tUser=Xamydoo|P\tTime=01/03/2020 10:00:00\tTag+=Holiday:Other")]
    public async Task Genre_Supported_IsKept(string title, string extra)
    {
        var service = await GetService();
        var song = await Load(GenreSong(title, extra), service);

        Assert.IsEmpty(Cleanup().Plan(song));
    }

    [TestMethod]
    public async Task Genre_HolidayTagOnAHalloweenSong_DoesNotSupportIt()
    {
        var service = await GetService();
        var song = await Load(
            GenreSong("Witchcraft", "\t.Edit=\tUser=MatthewDavid|P\tTime=01/03/2020 10:00:00\tTag+=Halloween:Other|Holiday:Other"),
            service);

        var removals = Cleanup().Plan(song);

        Assert.HasCount(1, removals);
        Assert.AreEqual("batch-s", removals[0].UserName);
    }

    [TestMethod]
    public async Task Genre_HolidayTagFromAMix_DoesNotSupportIt()
    {
        var service = await GetService();
        var song = await Load(
            MixSong("Vale la Pena", "\t.Edit=\tUser=batch-s|P\tTime=11/23/2026 08:05:00\tTag+=Bachata:Music|Christmas:Music"),
            service);

        var removals = Cleanup(Playlist(MixId, "BCH|||Holiday:Other", TrackId)).Plan(song);

        Assert.HasCount(2, removals);
        CollectionAssert.AreEquivalent(new[] { "spotify", "batch-s" }, removals.Select(r => r.UserName).ToList());
    }

    [TestMethod]
    [DataRow("37i9dQZF1EIfX2pItkYYxh", true)]
    [DataRow("37i9dQZF1E37jO8SiMT0yN", true)]
    [DataRow("37i9dQZF1DX5vMTfJy5XKE", false)]
    [DataRow("10hFtQOqyBRj0TDrDiptFf", false)]
    [DataRow(null, false)]
    public void IsSpotifyGeneratedMixId(string id, bool expected)
    {
        Assert.AreEqual(expected, PlayList.IsSpotifyGeneratedMixId(id));
    }

    [TestMethod]
    [DataRow("BCH|||Holiday:Other|Halloween:Other", "BCH", "Holiday:Other|Halloween:Other")]
    [DataRow("|||Holiday:Other", "", "Holiday:Other")]
    [DataRow("CHA|Country:Style", "CHA|Country:Style", "")]
    [DataRow(null, "", "")]
    public void SplitTags(string tags, string dance, string song)
    {
        var (danceTags, songTags) = new PlayList { Tags = tags }.SplitTags();
        Assert.AreEqual(dance, danceTags);
        Assert.AreEqual(song, songTags);
    }
}
