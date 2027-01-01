using System.Diagnostics;
using System.Web;

namespace m4dModels.Tests;

[TestClass]
public class SongFilterTests
{
    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        var t = DanceMusicTester.LoadDances().Result;
        Trace.WriteLine($"Loaded dances = {t}");
    }

    // TODO: after spending the time writing these test it occurs to me that a more robust way of doing this would
    //  be to create a couple of static objects using json-like constructor syntax and go the other way, that way
    //  the tests would be resilient to changing the encoding scheme - so take the time to rework this if I ever
    //  change the scheme.
    [TestMethod]
    [DataRow("halloween", true)]
    [DataRow("Holiday", true)]
    [DataRow("christmas", true)]
    [DataRow("BROADWAY", true)]
    [DataRow("easter", false)]
    [DataRow("halloween' UNION ALL SELECT 'x'-- y", false)]
    [DataRow("", false)]
    [DataRow(null, false)]
    public void IsCustomSearchName_MatchesTheNamesTheFilterBuilds(string name, bool expected)
    {
        Assert.AreEqual(expected, SongFilter.IsCustomSearchName(name));
        if (expected)
        {
            Assert.IsNotNull(SongFilter.GetDefault(null).CreateCustomSearchFilter(name));
        }
    }

    [TestMethod]
    [DataRow(null, true)]
    [DataRow("", true)]
    [DataRow("Slow Waltz", true)]
    [DataRow("quickstep", true)]
    [DataRow("Tango (Ballroom)", true)]
    [DataRow("Slow", false)]
    [DataRow("Waltz' UNION ALL SELECT 'x'-- y", false)]
    public void IsCustomSearchDance_MatchesTheDancesTheFilterBuilds(string dance, bool expected)
    {
        Assert.AreEqual(expected, SongFilter.IsCustomSearchDance(dance));
        if (!string.IsNullOrWhiteSpace(dance) && !expected)
        {
            _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
                () => SongFilter.GetDefault(null).CreateCustomSearchFilter("halloween", dance));
        }
    }

    // DanceTags holds the canonical name and OData eq is case-sensitive
    [TestMethod]
    [DataRow("quickstep", "Quickstep")]
    [DataRow("SLOW WALTZ", "Slow Waltz")]
    [DataRow("Tango (Ballroom)", "Tango (Ballroom)")]
    public void CustomSearchFilterUsesTheCanonicalDanceName(string dance, string canonical)
    {
        // A raw search keeps its OData in Dances
        var odata = SongFilter.GetDefault(null).CreateCustomSearchFilter("halloween", dance).Dances;
        StringAssert.StartsWith(odata, $"DanceTags/any(t: t eq '{canonical}') and (");
    }

    [TestMethod]
    public void BasicFilter()
    {
        TestFilters(false);
    }


    [TestMethod]
    public void FilterWithEncoding()
    {
        TestFilters(true);
    }

    [TestMethod]
    public void FilterDescription()
    {
        var f1 = SongFilter.Create(false, @"Index-FXT-.-.-I-.-100-120-1-+Instrumental:Music");
        var f2 = SongFilter.Create(false,
            @"Index-ALL-Dances-Funk-.-.-.-.-.-+Rock & Roll:Music|\-Jazz:Music|\-Pop:Music");
        var f3 = SongFilter.Create(false, @"Index-ALL-.-.--.-100-.-1");
        var f4 = SongFilter.Create(false, @"Index-ALL-Title-.--.-.-150-1");
        var f5 = SongFilter.Create(false, @"Advanced-.-.-.-.-+charlie|L-.-.-1");
        var f6 = SongFilter.Create(false, @"Advanced-.-.-.-.-\-charlie|");
        var f7 = SongFilter.Create(false,
            @"Advanced-.-.-.-.-null-.-.-1-+R&B / Soul:Music|+Rhythm and Blues:Music|+Blues:Music|");
        var f8 = SongFilter.Create(false,
            @"Advanced-SLS-.-.-S-null-.-.-1-|\-Christian / Gospel:Music|\-TV Theme Song:Music|\-Doo Wop:Music");
        var f9 = SongFilter.Create(false, @"Advanced-MBO,RMB,SMB-.-.-.-null-.-.-1-|");
        var f10 = SongFilter.Create(false, @"Advanced-AND,ECS,FXT,TGO-.-.-A-null-.-.-1-|");
        var f11 = SongFilter.Create(false, @"Advanced-RMB-Tempo-.-A-null-.-.-1-|");
        var f12 = SongFilter.Create(false, @"Advanced-AND,RMB,BCH-Created_desc-.-.-null-.-180-1-|");

        Trace.WriteLine(f1.Description);
        Trace.WriteLine(f2.Description);
        Trace.WriteLine(f3.Description);
        Trace.WriteLine(f4.Description);
        Trace.WriteLine(f5.Description);
        Trace.WriteLine(f6.Description);
        Trace.WriteLine(f7.Description);
        Trace.WriteLine(f8.Description);
        Trace.WriteLine(f9.Description);
        Trace.WriteLine(f10.Description);
        Trace.WriteLine(f11.Description);
        Trace.WriteLine(f12.Description);

        Assert.AreEqual(
            @"All Foxtrot songs available on ITunes, including tag Instrumental, having tempo between 100 and 120 beats per minute. Sorted by Dance Rating from most popular to least popular.",
            f1.Description);
        Assert.AreEqual(
            @"All songs containing the text ""Funk"", including tag Rock & Roll, excluding tags Jazz or Pop. Sorted by Dance Rating from most popular to least popular.",
            f2.Description);
        Assert.AreEqual(
            @"All songs having tempo greater than 100 beats per minute. Sorted by Dance Rating from most popular to least popular.",
            f3.Description);
        Assert.AreEqual(
            @"All songs having tempo less than 150 beats per minute. Sorted by Title from A to Z.",
            f4.Description);
        Assert.AreEqual(@"All songs in charlie's favorites. Sorted by Dance Rating from most popular to least popular.", f5.Description);
        Assert.AreEqual(@"All songs except those charlie edited. Sorted by Dance Rating from most popular to least popular.", f6.Description);
        Assert.AreEqual(
            @"All songs including tags Blues, R&B / Soul and Rhythm and Blues. Sorted by Dance Rating from most popular to least popular.",
            f7.Description);
        Assert.AreEqual(
            @"All Salsa songs available on Spotify, excluding tags Christian / Gospel, Doo Wop or TV Theme Song. Sorted by Dance Rating from most popular to least popular.",
            f8.Description);
        Assert.AreEqual(
            @"All songs danceable to any of Mambo, Rumba or Samba. Sorted by Dance Rating from most popular to least popular.",
            f9.Description);
        Assert.AreEqual(
            @"All songs danceable to all of East Coast Swing, Foxtrot and Tango (Ballroom) available on Amazon. Sorted by Dance Rating from most popular to least popular.",
            f10.Description);
        Assert.AreEqual(
            @"All Rumba songs available on Amazon. Sorted by Tempo from slowest to fastest.",
            f11.Description);
        Assert.AreEqual(
            @"All songs danceable to all of Rumba and Bachata having tempo less than 180 beats per minute. Sorted by When Added from oldest to newest.",
            f12.Description);
    }

    [TestMethod]
    public void FilterDescription_SingleDanceTempo_UsesDanceName()
    {
        // Single-dance filter: tempo description should include the dance name.
        var fMin = SongFilter.Create(false, @"Index-CHA-.-.--.-100-.-1");
        var fMax = SongFilter.Create(false, @"Index-CHA-.-.--.-.-150-1");
        var fRange = SongFilter.Create(false, @"Index-CHA-.-.--.-100-150-1");

        StringAssert.Contains(fMin.Description,
            "having for Cha Cha tempo greater than 100 beats per minute");
        StringAssert.Contains(fMax.Description,
            "having for Cha Cha tempo less than 150 beats per minute");
        StringAssert.Contains(fRange.Description,
            "having for Cha Cha tempo between 100 and 150 beats per minute");

        // Single dance-group filter: no dance name qualifier because groups don't have tempo index schema.
        var fGroup = SongFilter.Create(false, @"Index-FXT-.-.--.-100-150-1");
        StringAssert.Contains(fGroup.Description, "having tempo between 100 and 150 beats per minute");
        Assert.IsFalse(fGroup.Description.Contains("for "),
            "Single dance-group should not have 'for' qualifier");

        // Multi-dance: no dance name qualifier.
        var fMulti = SongFilter.Create(false, @"Index-CHA,RMB-.-.--.-100-150-1");
        StringAssert.Contains(fMulti.Description, "having tempo between 100 and 150 beats per minute");
        Assert.IsFalse(fMulti.Description.Contains("for "), "Multi-dance should not have 'for' qualifier");
    }

    [TestMethod]
    public void ShortDescription_DancePrefix_DoesNotInsertStrayPeriod()
    {
        var filter = SongFilter.Create(false, @"Advanced-MBO,RMB,SMB-.-.-.-null-.-.-1-|");

        Assert.IsFalse(filter.ShortDescription.Contains(": . "),
            $"Unexpected short description punctuation: {filter.ShortDescription}");
        Assert.IsTrue(
            filter.ShortDescription.StartsWith("Mambo, Rumba, Samba: Sorted by Dance Rating", StringComparison.Ordinal),
            $"Unexpected short description: {filter.ShortDescription}");
    }

    [TestMethod]
    public void FilterDescriptionV2()
    {
        var f1 = SongFilter.Create(false, F1V2);
        var f2 = SongFilter.Create(false, F2V2);

        Trace.WriteLine(f1.Description);
        Trace.WriteLine(f2.Description);

        // The site no longer sorts by album, so with text it's the closest match first
        Assert.AreEqual(
            @"All Swing songs containing the text ""Goodman"", available on ITunes, including tag Pop, having tempo between 50 and 150 beats per minute, having length between 30 and 90 seconds.",
            f1.Description);
        Assert.AreEqual(
            @"All Swing songs available on ITunes, having length between 30 and 90 seconds. Sorted by Dance Rating from most popular to least popular.",
            f2.Description);
    }

    [TestMethod]
    public void PurchaseWithExclusion_RoundTrips()
    {
        // "SNR" = available on Spotify, not available on ISRC ('N' splits include/exclude).
        var f = SongFilter.Create(false, @"Index-.-.-.-SNR");

        Assert.AreEqual("SNR", f.Purchase);

        var s = f.ToString();
        var reparsed = SongFilter.Create(false, s);
        Assert.AreEqual("SNR", reparsed.Purchase);
    }

    [TestMethod]
    public void PurchaseWithExclusion_BuildsNegatedOdataFilter()
    {
        var f = SongFilter.Create(false, @"Index-.-.-.-SNR");

        var odata = f.GetOdataFilter(null);

        StringAssert.Contains(odata, "Purchase/any(t: t eq 'Spotify')");
        StringAssert.Contains(odata, "not (Purchase/any(t: t eq 'ISRC'))");
    }

    [TestMethod]
    public void ExcludeOnlyPurchase_BuildsNegatedOdataFilterWithNoPositiveClause()
    {
        // "NIS" = no positive constraint, exclude songs available on ITunes or Spotify.
        var f = SongFilter.Create(false, @"Index-.-.-.-NIS");

        var odata = f.GetOdataFilter(null);

        StringAssert.Contains(odata, "not (Purchase/any(t: t eq 'ITunes') or Purchase/any(t: t eq 'Spotify'))");
        Assert.IsFalse(odata.Contains("() and"), "Should not emit an empty positive clause");
    }

    [TestMethod]
    public void PurchaseWithExclusion_DescribesExclusion()
    {
        var f = SongFilter.Create(false, @"Index-.-.-.-SNR");

        StringAssert.Contains(f.Description, "available on Spotify");
        StringAssert.Contains(f.Description, "not available on ISRC");
    }

    [TestMethod]
    public void TestEmpty()
    {
        Assert.IsTrue(SongFilter.Create(false, @"Index-ALL").IsEmpty);
        Assert.IsTrue(SongFilter.Create(false, @"Index").IsEmpty);
        Assert.IsFalse(SongFilter.Create(false, @"Index-ALL-Title-.--.-.-150-1").IsEmpty);
        Assert.IsTrue(SongFilter.Create(false, @"Index-.-Dances-.-.-.-.-.-1").IsEmpty);
        Assert.IsFalse(SongFilter.Create(false, @"v2-Index-.-Dances-.-.-.-.-.-1").IsEmpty);
        Assert.IsTrue(SongFilter.Create(false, @"v2-Index-.-Dances-.-.-.-.-.-.-.-1").IsEmpty);
    }

    // A string in a version this build doesn't know, as a rolled-back site meets one

    [TestMethod]
    [DataRow(@"v3-Advanced-Dances_desc-1-2-all(dance:CHA;any(tempo:100..120;!tag:Pop:Music))")]
    [DataRow(@"V3-Index-.-.-.-user:\-me|l")]
    [DataRow("v9999-anything~at all")]
    [DataRow("v3")]
    public void NewerVersion_IsKeptUnchanged(string value)
    {
        var f = SongFilter.Create(false, value);

        Assert.IsTrue(f.IsNewerVersion);
        Assert.AreEqual(value, f.ToString());
        Assert.AreEqual(value, f.Clone().ToString());
        Assert.AreEqual(value, f.Normalize("dwgray").ToString());
        Assert.AreEqual(value, f.WithIdentity("dwgray").ToString());
        Assert.AreEqual(value, SongFilter.Create(true, value).ToString());
    }

    [TestMethod]
    public void NewerVersion_IsDescribedButNeverRun()
    {
        var f = SongFilter.Create(false, "v3-Index-.-.-.-dance:CHA");

        Assert.AreEqual("A search made with a newer version of music4dance", f.Description);
        Assert.AreEqual(f.Description, f.ShortDescription);
        Assert.IsFalse(f.IsEmpty);
        Assert.IsFalse(f.IsEmptyPaged);
        Assert.IsNull(f.PostPredicate(null));

        var ex = Assert.ThrowsExactly<NewerFilterVersionException>(() => f.GetOdataFilter(null));
        StringAssert.Contains(ex.Message, "filter version 3");
    }

    [TestMethod]
    [DataRow("Index-CHA", 1)]
    [DataRow("v1-CHA", 1)]
    [DataRow("v0-CHA", 1)]
    [DataRow("vals-CHA", 1)]
    [DataRow("v2-Index-CHA", 2)]
    [DataRow("V2-Index-CHA", 2)]
    [DataRow("Index-v3", 1)]
    [DataRow("", 0)]
    [DataRow(null, 0)]
    public void KnownVersion_IsParsedAsBefore(string value, int version)
    {
        var f = SongFilter.Create(false, value);

        Assert.IsFalse(f.IsNewerVersion);
        Assert.AreEqual(version, f.Version);
    }

    [TestMethod]
    [DataRow("a~b")]
    [DataRow("~")]
    [DataRow("jay-z")]
    [DataRow("~jay-z~")]
    [DataRow("-z")]
    public void SearchText_RoundTripsHyphensAndTildes(string text)
    {
        var f = SongFilter.Create(false, "Index-CHA");
        f.SearchString = text;

        var reparsed = SongFilter.Create(false, f.ToString());

        Assert.AreEqual(text, reparsed.SearchString);
        Assert.AreEqual("CHA", reparsed.Dances);
        Assert.AreEqual(f.ToString(), reparsed.ToString());
    }

    private static void TestFilters(bool withEncoding)
    {
        const string trivial = "{0}Trivial filter fails round-trip: {1}";
        var s = RoundTrip("", "", trivial, 1, false);
        _ = RoundTrip(s, "", trivial, 1, withEncoding);

        const string simple = "{0}Simple filter fails round-trip: {1}";
        s = RoundTrip(F1, F1, simple, 1, false);
        _ = RoundTrip(s, F1, simple, 1, withEncoding);

        const string complex = "{0}Complex filter fails round-trip: {1}";
        s = RoundTrip(F2, F2, complex, 1, false);
        _ = RoundTrip(s, F2, complex, 2, withEncoding);

        const string simple2 = "{0}Simple v2 filter fails round-trip: {1}";
        s = RoundTrip(F1V2, F1V2, simple2, 1, false);
        _ = RoundTrip(s, F1V2, simple2, 1, withEncoding);

        const string complex2 = "{0}Complex v2 filter fails round-trip: {1}";
        s = RoundTrip(F2V2, F2V2, complex2, 1, false);
        _ = RoundTrip(s, F2V2, complex2, 2, withEncoding);
    }

    private static void TestV2Filters(bool withEncoding)
    {
        const string trivial = "{0}Trivial filter fails round-trip: {1}";
        var s = RoundTrip("", "", trivial, 1, false);
        _ = RoundTrip(s, "", trivial, 1, withEncoding);

        const string simple = "{0}Simple filter fails round-trip: {1}";
        s = RoundTrip(F1, F1, simple, 1, false);
        _ = RoundTrip(s, F1, simple, 1, withEncoding);

        const string complex = "{0}Complex filter fails round-trip: {1}";
        s = RoundTrip(F2, F2, complex, 1, false);
        _ = RoundTrip(s, F2, complex, 2, withEncoding);
    }


    private static string RoundTrip(string fi, string f0, string message, int n,
        bool withEncoding)
    {
        var f = SongFilter.Create(false, fi);
        var s = f.ToString();

        // Round-trip http encoding to make sure that we preserve our values
        if (withEncoding)
        {
            var enc = HttpUtility.HtmlEncode(s);
            s = HttpUtility.HtmlDecode(enc);
        }

        Assert.AreEqual(
            f0, s,
            string.Format(message, withEncoding ? "Encoded " : string.Empty, n));
        return s;
    }

    [TestMethod]
    public void RawDanceQueryExtraction()
    {
        // Test raw dance query with DanceTags filter
        var rawFilter = SongFilter.Create(false, @"azure+raw-DanceTags/any(t: t eq 'waltz')");
        Assert.IsTrue(rawFilter.IsRaw, "Filter should be identified as raw");

        var rawDanceQuery = rawFilter.RawDanceQuery;
        Assert.IsNotNull(rawDanceQuery, "RawDanceQuery should not be null");

        var danceItems = rawDanceQuery.DanceQueryItems.ToList();
        Assert.AreEqual(1, danceItems.Count, "Should extract one dance from raw query");
        Assert.AreEqual("wlz", danceItems[0].Id.ToLower(), "Should extract waltz dance with ID 'WLZ'");

        // Test with 'all' variant
        var rawFilter2 = SongFilter.Create(false, @"customsearch-DanceTags/all(t: t eq 'foxtrot')");
        Assert.IsTrue(rawFilter2.IsRaw, "Filter should be identified as raw");

        var rawDanceQuery2 = rawFilter2.RawDanceQuery;
        var danceItems2 = rawDanceQuery2.DanceQueryItems.ToList();
        Assert.AreEqual(1, danceItems2.Count, "Should extract one dance from raw query with 'all'");

        // Test empty raw query
        var emptyRawFilter = SongFilter.Create(false, @"azure+raw");
        var emptyRawDanceQuery = emptyRawFilter.RawDanceQuery;
        var emptyDanceItems = emptyRawDanceQuery.DanceQueryItems.ToList();
        Assert.AreEqual(0, emptyDanceItems.Count, "Should extract no dances from empty raw query");
    }

    [TestMethod]
    public void RawDanceQueryWithFlags()
    {
        // Test raw dance query with flags
        var rawFilter = SongFilter.Create(false, @"customsearch-DanceTags/any(t: t eq 'tango')-.-.-.-.-.-.-1-singleDance");
        Assert.IsTrue(rawFilter.IsRaw, "Filter should be identified as raw");

        var rawDanceQuery = rawFilter.RawDanceQuery;
        Assert.IsNotNull(rawDanceQuery, "RawDanceQuery should not be null");

        Assert.IsTrue(rawDanceQuery.SingleDance, "Should recognize singleDance flag");

        var flags = rawDanceQuery.FlagList;
        Assert.AreEqual(1, flags.Count, "Should have one flag");
        Assert.AreEqual("singleDance", flags[0], "Flag should be 'singleDance'");
    }

    [TestMethod]
    public void GetOdataFilter_SingleDanceTempoSort_UsesPerDanceTempoFieldForNumericPrefilter()
    {
        var filter = SongFilter.Create(false, @"Index-CHA-Tempo-.-.-.-.-.-1");

        var odata = filter.GetOdataFilter(null);

        StringAssert.Contains(odata, "(dance_CHA/Tempo ne null) and (dance_CHA/Tempo ne 0)");
        Assert.IsFalse(odata.Contains("(Tempo ne null) and (Tempo ne 0)"),
            "Single-dance tempo sort should not prefilter on top-level Tempo");
    }

    [TestMethod]
    public void GetOdataFilter_MultiDanceNoPrimaryMarker_TempoSort_UsesSongTempoField()
    {
        var filter = SongFilter.Create(false, @"Index-CHA,RMB-Tempo-.-.-.-.-.-1");

        var odata = filter.GetOdataFilter(null);

        StringAssert.Contains(odata, "(Tempo ne null) and (Tempo ne 0)");
        Assert.IsFalse(odata.Contains("dance_CHA/Tempo"));
        Assert.IsFalse(odata.Contains("dance_RMB/Tempo"));
    }

    [TestMethod]
    public void GetOdataFilter_MultiDanceWithPrimaryMarker_TempoSort_UsesMarkedDancesTempoField()
    {
        var filter = SongFilter.Create(false, @"Index-CHA,RMB*-Tempo-.-.-.-.-.-1");

        var odata = filter.GetOdataFilter(null);

        StringAssert.Contains(odata, "(dance_RMB/Tempo ne null) and (dance_RMB/Tempo ne 0)");
        Assert.IsFalse(odata.Contains("(Tempo ne null) and (Tempo ne 0)"),
            "Explicit scope dance should prefilter on its own Tempo field, not top-level Tempo");
    }

    [TestMethod]
    public void GetOdataFilter_MultiDanceWithPrimaryMarker_TempoRangeFilter_UsesMarkedDancesTempoField()
    {
        var filter = SongFilter.Create(false, @"Index-CHA,RMB*-.-.-.-.-100-150-1");

        var odata = filter.GetOdataFilter(null);

        StringAssert.Contains(odata, "(dance_RMB/Tempo ge 99.5)");
        StringAssert.Contains(odata, "(dance_RMB/Tempo le 150.5)");
        Assert.IsFalse(odata.Contains("(Tempo ge"));
        Assert.IsFalse(odata.Contains("(Tempo le"));
    }

    [TestMethod]
    public void GetOdataFilter_MultiDanceWithPrimaryMarker_DanceRatingSort_UsesMarkedDancesVotesField()
    {
        var filter = SongFilter.Create(false, @"Index-CHA,RMB*-.-.-.-.-.-.-1");

        Assert.IsTrue(filter.ODataSort.Contains("dance_RMB/Votes desc"));
    }

    [TestMethod]
    public void FilterDescription_MultiDanceWithPrimaryMarker_TempoUsesMarkedDanceName()
    {
        var f = SongFilter.Create(false, @"Index-CHA,RMB*-.-.-.-.-100-150-1");
        StringAssert.Contains(f.Description, "having for Rumba tempo between 100 and 150 beats per minute");
    }

    [TestMethod]
    public void FilterDescription_MultiDanceWithPrimaryMarker_DanceRatingSort_NotesScopeDance()
    {
        var f = SongFilter.Create(false, @"Index-CHA,RMB*-.-.-.-.-.-.-1");
        StringAssert.Contains(f.Description, "Sorted by Dance Rating from most popular to least popular.");
        StringAssert.Contains(f.Description, "Using Rumba for rating and tempo.");
    }

    [TestMethod]
    public void FilterDescription_MultiDanceWithPrimaryMarker_TempoSort_NotesScopeDance()
    {
        var f = SongFilter.Create(false, @"Index-CHA,RMB*-Tempo-.-.-.-.-.-1");
        StringAssert.Contains(f.Description, "Sorted by Tempo from slowest to fastest.");
        StringAssert.Contains(f.Description, "Using Rumba for rating and tempo.");
    }

    [TestMethod]
    public void FilterDescription_MultiDanceNoPrimaryMarker_DoesNotNoteScopeDance()
    {
        var f = SongFilter.Create(false, @"Index-CHA,RMB-.-.-.-.-.-.-1");
        Assert.IsFalse(f.Description.Contains("Using "), $"Unexpected scope note: {f.Description}");
    }

    [TestMethod]
    public void FilterDescription_SingleDanceWithStalePrimaryMarker_DoesNotNoteScopeDance()
    {
        // A leftover '*' on a filter that now resolves to a single selected dance (e.g. the
        // user deselected the other dances after marking one) is already covered by the
        // "All Rumba songs" prefix, so the trailing scope note would be redundant.
        var f = SongFilter.Create(false, @"Index-RMB*-.-.-.-.-.-.-1");
        Assert.IsFalse(f.Description.Contains("Using "), $"Unexpected scope note: {f.Description}");
    }

    [TestMethod]
    public void FilterDescription_MultiDanceWithPrimaryMarker_TempoRangeSet_DoesNotDuplicateScopeNote()
    {
        // With a tempo range set, the "having for Rumba tempo..." qualifier already names the
        // scope dance, so the trailing "Using Rumba for rating and tempo." note is redundant
        // even though sort is Dances/Tempo.
        var f = SongFilter.Create(false, @"Index-CHA,RMB*-.-.-.-.-100-150-1");
        StringAssert.Contains(f.Description, "having for Rumba tempo between 100 and 150 beats per minute");
        Assert.IsFalse(f.Description.Contains("Using "), $"Unexpected scope note: {f.Description}");
    }

    [TestMethod]
    public void GetOdataFilter_GroupWithTargetMarker_DanceRatingSort_UsesTargetsVotesField()
    {
        // LTN (Latin) is a group with no per-dance rating field of its own - marking it with
        // an explicit member target (CHA) lets the user scope by a member dance even though
        // that member was never separately selected at the top level.
        var filter = SongFilter.Create(false, @"Index-LTN*CHA-.-.-.-.-.-.-1");

        Assert.IsTrue(filter.ODataSort.Contains("dance_CHA/Votes desc"));
    }

    [TestMethod]
    public void GetOdataFilter_GroupWithTargetMarker_TempoRangeFilter_UsesTargetsTempoField()
    {
        var filter = SongFilter.Create(false, @"Index-LTN*CHA-.-.-.-.-100-150-1");

        var odata = filter.GetOdataFilter(null);

        StringAssert.Contains(odata, "(dance_CHA/Tempo ge 99.5)");
        StringAssert.Contains(odata, "(dance_CHA/Tempo le 150.5)");
    }

    [TestMethod]
    public void FilterDescription_GroupWithTargetMarker_NotesScopeDance()
    {
        // A lone group selection doesn't count as IsSingleDance (groups have no per-dance
        // fields), so the scope note is needed here to surface the CHA-specific sort/filter
        // behavior that isn't otherwise visible in the description.
        var f = SongFilter.Create(false, @"Index-LTN*CHA-.-.-.-.-.-.-1");
        StringAssert.Contains(f.Description, "Sorted by Dance Rating from most popular to least popular.");
        StringAssert.Contains(f.Description, "Using Cha Cha for rating and tempo.");
    }

    [TestMethod]
    public void FilterDescription_GroupWithInvalidTargetMarker_DoesNotNoteScopeDance()
    {
        // WCS isn't a member of LTN (Latin) - a stale/invalid target should be ignored rather
        // than silently naming the wrong dance.
        var f = SongFilter.Create(false, @"Index-LTN*WCS-.-.-.-.-.-.-1");
        Assert.IsFalse(f.Description.Contains("Using "), $"Unexpected scope note: {f.Description}");
    }

    private const string F1 = @"Index-SWG-Album-Goodman-X-.-50-150-1-+Pop:Music";
    private const string F2 = @"Index-SWG-.-.-I";
    private const string F1V2 = @"v2-Index-SWG-Album-Goodman-I-.-50-150-30-90-1-+Pop:Music";
    private const string F2V2 = @"v2-Index-SWG-.-.-I-.-.-.-30-90";
}
