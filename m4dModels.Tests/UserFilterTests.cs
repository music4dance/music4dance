namespace m4dModels.Tests;

/// <summary>
/// The User cell as a list of clauses (UserFilter), the t and r modifiers, the history replay
/// (UserActivity) and the planner: which clauses are OData and which need the in-memory
/// predicate. See architecture/search/song-filter.md.
/// </summary>
[TestClass]
public class UserFilterTests
{
    private static readonly IndexCapabilities VotesOn = new(UserVotes: true);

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

    private static IReadOnlyList<DanceLibrary.DanceObject> NoDances => [];

    #region Wire format

    [TestMethod]
    [DataRow("-me|h")]
    [DataRow("+me|l")]
    [DataRow("+dwgray|a")]
    [DataRow("+dwgray|d")]
    [DataRow("-dwgray|x")]
    [DataRow("+dwgray|")]
    [DataRow("null")]
    public void LegacyCell_RoundTripsUnchanged(string cell)
    {
        var filter = UserFilter.Parse(cell);

        Assert.AreEqual(cell, filter.ToString());
        Assert.AreEqual(new UserQuery(cell).Query, filter.First.Query);
        Assert.AreEqual(1, filter.Clauses.Count);
    }

    [TestMethod]
    public void LegacyCell_IsNormalizedAsBefore()
    {
        Assert.AreEqual("-dwgray|h", UserFilter.Parse("-DWGray|H").ToString());
        Assert.AreEqual("+dwgray|", UserFilter.Parse("dwgray").ToString());
    }

    [TestMethod]
    public void MultiClause_RoundTrips_ListClausesFirst()
    {
        var filter = UserFilter.Parse("+user1|d:SLS;-me|l;+user2|t:Holiday:Other");

        Assert.AreEqual("-me|l;+user1|d:SLS;+user2|t:Holiday:Other", filter.ToString());
        Assert.AreEqual(3, filter.Clauses.Count);
        Assert.AreEqual(2, filter.ActivityCount);
        Assert.IsTrue(filter.HasIdentity);
        Assert.AreEqual("me", filter.First.UserName);
    }

    [TestMethod]
    public void Argument_KeepsItsCase_UserAndModifierAreLowercased()
    {
        var clause = UserFilter.Parse("+User2|T:Show Tunes:Music").First;

        Assert.AreEqual("+user2|t:Show Tunes:Music", clause.Query);
        Assert.AreEqual("user2", clause.UserName);
        Assert.AreEqual('t', clause.Modifier);
        Assert.AreEqual("Show Tunes:Music", clause.Argument);
        Assert.IsTrue(clause.IsTagged);
    }

    [TestMethod]
    public void Argument_EscapesSemicolonAndBackslash()
    {
        var clause = new UserQuery("user1", true, 't', @"A;B\C:Other");
        Assert.AreEqual(@"+user1|t:A\;B\\C:Other", clause.Query);
        Assert.AreEqual(@"A;B\C:Other", clause.Argument);

        // A backslash escapes, but a tag can't hold one: the clause is ignored
        Assert.AreEqual("-me|h", UserFilter.Parse(clause.Query + ";-me|h").ToString());

        var tagged = new UserQuery("user1", true, 't', "A;B:Other");
        var filter = UserFilter.Parse(tagged.Query + ";-me|h");
        Assert.AreEqual(2, filter.Clauses.Count);
        Assert.AreEqual("A;B:Other", filter.Clauses[1].Argument);
        Assert.AreEqual("-me|h;" + tagged.Query, filter.ToString());
    }

    [TestMethod]
    public void InASongFilter_TheCellIsEscapedAndRoundTrips()
    {
        var filter = SongFilter.Create(false, "");
        filter.Action = "Advanced";
        filter.User = "-me|l;+user1|d:SLS;+user2|t:Holiday:Other";

        var text = filter.ToString();
        StringAssert.Contains(text, @"\-me|l;+user1|d:SLS;+user2|t:Holiday:Other");

        var back = SongFilter.Create(false, text);
        Assert.AreEqual(filter.User, back.User);
        Assert.AreEqual(3, back.UserFilter.Clauses.Count);
    }

    [TestMethod]
    public void Limits_ExtraClausesAreIgnored()
    {
        var filter = UserFilter.Parse(
            "-me|h;+me|l;-u1|l;+a|a;+b|a;+c|a;+d|a;+e|a");

        Assert.AreEqual(6, filter.Clauses.Count);
        Assert.AreEqual(4, filter.ActivityCount);
        CollectionAssert.AreEqual(new[] { "-u1|l", "+e|a" }, filter.Ignored.Select(c => c.Query).ToArray());
    }

    [TestMethod]
    public void IsDefault_OnlyForNothingOrHideMyBlocked()
    {
        Assert.IsTrue(UserFilter.Parse(null).IsDefault("dwgray"));
        Assert.IsTrue(UserFilter.Parse("-me|h").IsDefault("dwgray"));
        Assert.IsTrue(UserFilter.Parse("-dwgray|h").IsDefault("dwgray"));
        Assert.IsFalse(UserFilter.Parse("-me|h;-me|l").IsDefault("dwgray"));
        Assert.IsFalse(UserFilter.Parse("+me|l").IsDefault("dwgray"));
    }

    [TestMethod]
    public void MapUsers_ChangesWholeNamesOnly()
    {
        var filter = UserFilter.Parse("+bob|a;+bobby|t:Holiday:Other");

        var mapped = filter.MapUsers(u => u == "bob" ? "robert" : u);

        Assert.AreEqual("+robert|a;+bobby|t:Holiday:Other", mapped.ToString());
    }

    [TestMethod]
    public void SongFilter_AnonymizeSwapsOnlyTheMatchingClause()
    {
        var filter = SongFilter.Create(false, "");
        filter.User = "-dwgray|l;+dwgraybot|a";

        Assert.IsTrue(filter.Anonymize("dwgray"));
        Assert.AreEqual("-me|l;+dwgraybot|a", filter.User);

        Assert.IsTrue(filter.Deanonymize("dwgray"));
        Assert.AreEqual("-dwgray|l;+dwgraybot|a", filter.User);
    }

    [TestMethod]
    public void SongFilter_Normalize_KeepsDefaultAndWritesCanonicalOrder()
    {
        var filter = SongFilter.Create(false, "");
        filter.User = "-me|h";
        Assert.IsNull(filter.Normalize("dwgray").User);

        filter.User = "+user1|d:SLS;-me|l";
        Assert.AreEqual("-me|l;+user1|d:SLS", filter.Normalize("dwgray").User);
    }

    [TestMethod]
    public void SongFilter_Normalize_SpellsAdvancedOneWay()
    {
        // URLs carry the action in any case; a logged search reads the same whichever it was
        foreach (var action in new[] { "advanced", "ADVANCED", "Advanced", "index", "Index" })
        {
            var filter = SongFilter.Create(false, $"v2-{action}-RMB-.-.-.-.-100-124");
            Assert.AreEqual("v2-Advanced-RMB-.-.-.-.-100-124", filter.Normalize(null).ToString(), action);
        }
    }

    [TestMethod]
    public void Description_Trivial_DropsTheLeadOfTheFirstClause()
    {
        Assert.AreEqual(" in charlie's favorites", UserFilter.Parse("+charlie|l").Description(trivial: true));
        Assert.AreEqual(" except those in my blocked list", UserFilter.Parse("-me|h").Description(trivial: true));
        Assert.AreEqual(
            " user1 voted for Salsa and that user2 tagged Holiday, excluding songs I edited",
            UserFilter.Parse("+user1|d:SLS;+user2|t:Holiday:Other;-me|a").Description(trivial: true));
    }

    [TestMethod]
    [DataRow("+bob|t:foo:")]
    [DataRow("+bob|t:a::b")]
    [DataRow("+bob|t:a:b:c:d")]
    [DataRow("+bob|t:-foo")]
    [DataRow("+bob|t:^foo")]
    [DataRow("+bob|t:a|b")]
    [DataRow("+bob|r:")]
    [DataRow("+bob|t")]
    public void TagClause_WithoutAUsableTag_IsIgnored(string cell)
    {
        var filter = UserFilter.Parse(cell + ";-me|h");

        Assert.AreEqual("-me|h", filter.ToString());
        Assert.AreEqual(1, filter.Ignored.Count);
        Assert.IsNull(filter.PostPredicate(null, NoDances));
    }

    [TestMethod]
    public void Argument_TrailingBackslash_IsDropped_SoTheFilterStillRoundTrips()
    {
        var clause = new UserQuery("bob", true, 't', "foo\\");
        Assert.AreEqual("+bob|t:foo", clause.Query);

        var filter = SongFilter.Create(false, "");
        filter.User = clause.Query;
        filter.TempoMin = 100;
        var back = SongFilter.Create(false, filter.ToString());
        Assert.AreEqual(clause.Query, back.User);
        Assert.AreEqual(100, back.TempoMin);
    }

    [TestMethod]
    public void WithIdentity_ResolvesMeOnly()
    {
        var filter = SongFilter.Create(false, "");
        filter.User = "-me|l;+meg|d:SLS";

        Assert.AreEqual("-dwgray|l;+meg|d:SLS", filter.WithIdentity("dwgray").User);
        Assert.AreSame(filter, filter.WithIdentity(null));
        Assert.AreEqual("-me|l;+meg|d:SLS", filter.User, "the original isn't changed");
    }

    #endregion

    #region Replay

    [TestMethod]
    public void Replay_AddRemoveAndReAdd()
    {
        var song = MakeSong(
            ".Create=\tUser=alice\tTitle=T\tTag+=Holiday:Other|Rock:Music\t" +
            ".Edit=\tUser=alice\tTag-=Holiday:Other\t" +
            ".Edit=\tUser=bob\tTag+=Holiday:Other\t" +
            ".Edit=\tUser=bob\tTag-=Holiday:Other\t" +
            ".Edit=\tUser=bob\tTag+=Holiday:Other");

        var activity = UserActivity.Replay(song);

        Assert.IsFalse(activity.For("alice").Holds("Holiday:Other"));
        Assert.IsTrue(activity.For("alice").Removed("Holiday:Other"));
        Assert.IsTrue(activity.For("alice").Holds("Rock:Music"));
        Assert.IsTrue(activity.For("BOB").Holds("Holiday:Other"));
        Assert.IsFalse(activity.For("bob").Removed("Holiday:Other"));
        Assert.IsFalse(activity.For("carol").Holds("Holiday:Other"));
    }

    [TestMethod]
    public void Replay_DeleteTagIsNobodysRemoval()
    {
        var song = MakeSong(
            ".Create=\tUser=alice\tTitle=T\tTag+=Halloween:Other\t" +
            ".Edit=\tUser=dwgray\tDeleteTag=Halloween:Other");

        var alice = UserActivity.Replay(song).For("alice");

        Assert.IsFalse(alice.Holds("Halloween:Other"));
        Assert.IsFalse(alice.Removed("Halloween:Other"));
    }

    [TestMethod]
    public void Replay_DanceLevelTags_CountWhereTheIndexHasThem()
    {
        var song = MakeSong(
            ".Create=\tUser=alice\tTitle=T\tTag+:CHA=Halloween:Other|International:Style|Rock:Music");

        var alice = UserActivity.Replay(song).For("alice");

        Assert.IsTrue(alice.Holds("Halloween:Other"), "Other tags count on a dance");
        Assert.IsTrue(alice.Holds("International:Style"), "Style tags live on dances");
        Assert.IsFalse(alice.Holds("Rock:Music"), "the index has no dance-level Music tags");
    }

    [TestMethod]
    public void Replay_UserProxyAttributesTheTags()
    {
        var song = MakeSong(
            ".Create=\tUser=dwgray\tTitle=T\t" +
            ".Edit=\tUser=dwgray\tUserProxy=batch-s|P\tTag+=Holiday:Music");

        Assert.IsTrue(UserActivity.Replay(song).For("batch-s").Holds("Holiday:Music"));
    }

    #endregion

    #region Planner

    [TestMethod]
    public void ListAndTouchedClauses_AreExactOData()
    {
        var filter = UserFilter.Parse("-dwgray|l;+bob|a");

        Assert.AreEqual(
            "Users/all(t: t ne 'dwgray|l') and (Users/any(t: t eq 'bob') or Users/any(t: t eq 'bob|l') or Users/any(t: t eq 'bob|h'))",
            filter.GetODataFilter(null, NoDances));
        Assert.IsNull(filter.PostPredicate(null, NoDances));
    }

    [TestMethod]
    public void VoteClause_WithoutUserVotes_PushesDownAndNeedsThePredicate()
    {
        var filter = UserFilter.Parse("+user1|d:SLS");

        Assert.AreEqual(
            "(Users/any(t: t eq 'user1') or Users/any(t: t eq 'user1|l') or Users/any(t: t eq 'user1|h'))",
            filter.GetODataFilter(null, NoDances));
        var predicate = filter.PostPredicate(null, NoDances);
        Assert.IsNotNull(predicate);
        Assert.AreEqual("user:+user1|d:SLS", predicate.Key);
        CollectionAssert.AreEquivalent(new[] { "user1" }, predicate.Users.ToArray());
    }

    [TestMethod]
    public void VoteClause_WithUserVotes_IsExact()
    {
        Assert.AreEqual("UserVotes/any(t: t eq 'user1|SLS|+')",
            UserFilter.Parse("+user1|d:SLS").GetODataFilter(null, NoDances, VotesOn));
        Assert.AreEqual("UserVotes/all(t: t ne 'user1|SLS|-')",
            UserFilter.Parse("-user1|x:SLS").GetODataFilter(null, NoDances, VotesOn));
        Assert.IsNull(UserFilter.Parse("+user1|d:SLS").PostPredicate(null, NoDances, VotesOn));
    }

    [TestMethod]
    public void VoteClause_WithUserVotes_ExpandsAGroupToItsMembers()
    {
        var odata = UserFilter.Parse("+user1|d:FXT").GetODataFilter(null, NoDances, VotesOn);

        StringAssert.StartsWith(odata, "UserVotes/any(t: search.in(t, '");
        StringAssert.Contains(odata, "user1|SFT|+");
        Assert.IsFalse(odata.Contains("|FXT|"), odata);
    }

    [TestMethod]
    public void LegacyVoteClause_TakesTheFiltersDances()
    {
        var salsa = DanceLibrary.Dances.Instance.DanceFromId("SLS");
        var filter = UserFilter.Parse("+user1|d");

        Assert.AreEqual("UserVotes/any(t: t eq 'user1|SLS|+')",
            filter.GetODataFilter(null, [salsa], VotesOn));
        Assert.AreEqual("user:+user1|d:SLS", filter.PostPredicate(null, [salsa]).Key);
    }

    [TestMethod]
    public void LegacyVoteClause_WithNoDancesAtAll_StillMeansTouched()
    {
        var filter = UserFilter.Parse("+user1|d");

        Assert.AreEqual(
            "(Users/any(t: t eq 'user1') or Users/any(t: t eq 'user1|l') or Users/any(t: t eq 'user1|h'))",
            filter.GetODataFilter(null, NoDances, VotesOn));
        Assert.IsNull(filter.PostPredicate(null, NoDances));
    }

    [TestMethod]
    public void ExcludeClauses_NeedThePredicateAndPushNothingDown()
    {
        var filter = UserFilter.Parse("-user1|t:Holiday:Other;-user2|d:SLS");

        Assert.IsNull(filter.GetODataFilter(null, NoDances));
        Assert.IsNotNull(filter.PostPredicate(null, NoDances));
        Assert.IsTrue(filter.NeedsPredicate(NoDances));
    }

    [TestMethod]
    public void TagClause_PushesDownTheUserAndTheTag()
    {
        var odata = UserFilter.Parse("+user2|t:Holiday:Other").GetODataFilter(null, NoDances, VotesOn);

        StringAssert.StartsWith(odata, "(Users/any(t: t eq 'user2')");
        StringAssert.Contains(odata, "OtherTags/any(t: t eq 'Holiday')");
        Assert.IsTrue(UserFilter.Parse("+user2|t:Holiday:Other").NeedsPredicate(NoDances, VotesOn));
    }

    [TestMethod]
    [DataRow("Flop:Other", "Flop:Other", false, null)]
    [DataRow("Flop", "Flop", false, null)]
    [DataRow("Flop:Other:CHA", "Flop:Other", false, "CHA")]
    [DataRow("Flop:Other:cha, rmb", "Flop:Other", false, "CHA,RMB")]
    [DataRow("Flop:Other:^", "Flop:Other", true, null)]
    public void TagArgument_SplitsTheScopeFromTheTag(string argument, string tag, bool songOnly,
        string dances)
    {
        var parsed = UserFilter.ParseTagArgument(argument);

        Assert.AreEqual(tag, parsed.Tag);
        Assert.AreEqual(songOnly, parsed.SongOnly);
        Assert.AreEqual(dances, parsed.DanceIds == null ? null : string.Join(",", parsed.DanceIds));
    }

    [TestMethod]
    [DataRow("Flop:Other:")]
    [DataRow("Flop:Other:,")]
    [DataRow("Flop:Other:CHA:RMB")]
    [DataRow("^Flop:Other")]
    public void TagArgument_RefusesAnythingElse(string argument)
    {
        Assert.IsNull(UserFilter.ParseTagArgument(argument));
        Assert.AreEqual(1, UserFilter.Parse($"+user1|t:{argument}").Ignored.Count);
    }

    [TestMethod]
    public void ScopedTagClause_LooksOnlyWhereTheScopeSays()
    {
        var onSong = MakeSong(".Create=\tUser=alice\tTitle=Song\tTag+=Flop:Other");
        var onChaCha = MakeSong(".Create=\tUser=alice\tTitle=Cha\tTag+:CHA=Flop:Other");
        var onFoxtrot = MakeSong(".Create=\tUser=alice\tTitle=Fox\tTag+:SFT=Flop:Other");
        Song[] songs = [onSong, onChaCha, onFoxtrot];

        void AssertFinds(string clause, params Song[] expected)
        {
            var test = UserFilter.Parse(clause).PostPredicate(null, NoDances).Test;
            CollectionAssert.AreEqual(expected, songs.Where(test).ToArray(), clause);
        }

        AssertFinds("+alice|t:Flop:Other", onSong, onChaCha, onFoxtrot);
        AssertFinds("+alice|t:Flop:Other:CHA", onChaCha);
        AssertFinds("+alice|t:Flop:Other:CHA,SFT", onChaCha, onFoxtrot);
        AssertFinds("+alice|t:Flop:Other:FXT", onFoxtrot);
        AssertFinds("+alice|t:Flop:Other:^", onSong);
        AssertFinds("-alice|t:Flop:Other:CHA", onSong, onFoxtrot);
        // A dance the site doesn't know matches nothing, rather than anything
        AssertFinds("+alice|t:Flop:Other:ZZZ");
        // A Music tag is only ever on the song, a Style tag only ever on a dance
        AssertFinds("+alice|t:Flop:Music:CHA");
        AssertFinds("+alice|t:Flop:Style:^");
    }

    [TestMethod]
    public void ScopedUntaggedClause_NeedsARemovalThereAndTheTagNowhereInScope()
    {
        var removed = MakeSong(
            ".Create=\tUser=alice\tTitle=Removed\tTag+:CHA=Flop:Other\tTag+:RMB=Flop:Other\t" +
            ".Edit=\tUser=alice\tTag-:CHA=Flop:Other");

        bool Finds(string dances) => UserFilter.Parse($"+alice|r:Flop:Other:{dances}")
            .PostPredicate(null, NoDances).Test(removed);

        Assert.IsTrue(Finds("CHA"));
        Assert.IsFalse(Finds("RMB"), "still on Rumba");
        Assert.IsFalse(Finds("CHA,RMB"), "held on one of them");
        Assert.IsFalse(Finds("SFT"), "never removed there");
    }

    [TestMethod]
    [DataRow("Flop:Other:CHA", "dance_CHA/OtherTags/any(t: t eq 'Flop')")]
    [DataRow("Flop:Tempo:CHA,RMB",
        "(dance_CHA/TempoTags/any(t: t eq 'Flop') or dance_RMB/TempoTags/any(t: t eq 'Flop'))")]
    [DataRow("Flop:Other:^", "OtherTags/any(t: t eq 'Flop')")]
    [DataRow("Flop:Music:^", "GenreTags/any(t: t eq 'Flop')")]
    public void ScopedTagClause_PushesDownTheScopedFields(string argument, string expected)
    {
        var odata = UserFilter.Parse($"+user2|t:{argument}").GetODataFilter(null, NoDances);

        StringAssert.EndsWith(odata, $" and {expected}");
    }

    [TestMethod]
    public void ScopedTagClause_HasItsOwnCacheKey()
    {
        var keys = new[] { "", ":CHA", ":RMB", ":CHA,RMB", ":^" }
            .Select(scope => UserFilter.Parse($"+user1|t:Flop:Other{scope}")
                .PostPredicate(null, NoDances).Key)
            .ToList();

        CollectionAssert.AllItemsAreUnique(keys);
    }

    [TestMethod]
    public void UnresolvedMe_PlansNothing()
    {
        var filter = UserFilter.Parse("+me|t:Holiday:Other");

        Assert.IsNull(filter.GetODataFilter(null, NoDances));
        Assert.IsFalse(filter.NeedsPredicate(NoDances));
    }

    [TestMethod]
    public void Predicate_AppliesEveryClause()
    {
        var both = MakeSong(
            ".Create=\tUser=user1\tTitle=Both\tDanceRating=SLS+1\t" +
            ".Edit=\tUser=user2\tTag+=Holiday:Other");
        var noVote = MakeSong(
            ".Create=\tUser=user1\tTitle=No vote\tDanceRating=RMB+1\t" +
            ".Edit=\tUser=user2\tTag+=Holiday:Other");
        var removed = MakeSong(
            ".Create=\tUser=user1\tTitle=Removed\tDanceRating=SLS+1\t" +
            ".Edit=\tUser=user2\tTag+=Holiday:Other\t" +
            ".Edit=\tUser=user2\tTag-=Holiday:Other");

        var test = UserFilter.Parse("+user1|d:SLS;+user2|t:Holiday:Other").PostPredicate(null, NoDances).Test;
        Assert.IsTrue(test(both));
        Assert.IsFalse(test(noVote));
        Assert.IsFalse(test(removed));

        var removedTest = UserFilter.Parse("+user2|r:Holiday:Other").PostPredicate(null, NoDances).Test;
        Assert.IsFalse(removedTest(both));
        Assert.IsTrue(removedTest(removed));

        var notTagged = UserFilter.Parse("-user2|t:Holiday:Other").PostPredicate(null, NoDances).Test;
        Assert.IsFalse(notTagged(both));
        Assert.IsTrue(notTagged(removed));
    }

    [TestMethod]
    public void Predicate_OnlyPassesSongsThePushDownKeeps()
    {
        // Every include clause pushes down "the user touched the song": a song the predicate
        // passes must have the user in its history
        var songs = new[]
        {
            MakeSong(".Create=\tUser=user1\tTitle=A\tDanceRating=SLS+1\tTag+=Holiday:Other"),
            MakeSong(".Create=\tUser=user2\tTitle=B\tDanceRating=SLS+1\tTag+=Holiday:Other"),
            MakeSong(".Create=\tUser=user1\tTitle=C\tTag+:SLS=Holiday:Other"),
            MakeSong(".Create=\tUser=user1\tTitle=D\tTag+=Holiday:Other\t.Edit=\tUser=user1\tTag-=Holiday:Other"),
        };

        foreach (var cell in new[] { "+user1|d:SLS", "+user1|t:Holiday:Other", "+user1|r:Holiday:Other" })
        {
            var test = UserFilter.Parse(cell).PostPredicate(null, NoDances).Test;
            foreach (var song in songs.Where(test))
            {
                Assert.IsTrue(song.SongProperties.Any(p => p.Name == Song.UserField && p.Value == "user1"),
                    $"{cell} passed {song.Title}, which user1 never touched");
            }
        }
    }

    [TestMethod]
    public void SongFilter_PostPredicate_MatchesWhatTheOldVoteSearchFound()
    {
        var filter = SongFilter.Create(false, "");
        filter.Dances = "FXT";
        filter.User = "+dwgray|d";

        var up = MakeSong(".Create=\tUser=dwgray\tTitle=Up\tDanceRating=SFT+1");
        var other = MakeSong(".Create=\tUser=dwgray\tTitle=Other\tDanceRating=CHA+1");

        var predicate = filter.PostPredicate(null);
        Assert.IsTrue(predicate.Test(up));
        Assert.IsFalse(predicate.Test(other));
        Assert.IsTrue(filter.NeedsPredicate());
        Assert.IsFalse(filter.NeedsPredicate(VotesOn));
    }

    #endregion
}
