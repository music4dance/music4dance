namespace m4dApi.Tests;

[TestClass]
public class MatchEvidenceTests
{
    [TestMethod]
    [DataRow("Blue Bayou", "blue bayou ", "exact")]
    [DataRow("Beyoncé", "Beyonce", "normalized")]
    [DataRow("Rock-a-Bye Baby", "Rock a Bye, Baby!", "normalized")]
    [DataRow("Blue Bayou", "Blue Bayou (Remix)", "partial")]
    [DataRow("Blue Bayou - Live", "Blue Bayou", "partial")]
    [DataRow("Blue Bayou", "Desperado", "none")]
    [DataRow("Blue Bayou", "", "none")]
    [DataRow("!!!", "???", "none")]
    [DataRow("Don't Stop Me Now", "Dont Stop Me Now", "normalized")]
    [DataRow("Don\u2019t Stop Me Now", "Don't Stop Me Now", "normalized")]
    [DataRow("Simon and Garfunkel", "Simon & Garfunkel", "normalized")]
    [DataRow("Mark Ronson, Bruno Mars", "Mark Ronson feat. Bruno Mars", "normalized")]
    [DataRow("Uptown Funk (ft. Bruno Mars)", "Uptown Funk (featuring Bruno Mars)", "normalized")]
    public void TextMatch_ClassifiesTheComparison(string requested, string found, string expected)
    {
        Assert.AreEqual(expected, MatchEvidence.TextMatch(requested, found));
    }

    [TestMethod]
    [DataRow("Simon & Garfunkel", "Paul Simon", "partial")]
    [DataRow("Mark Ronson, Bruno Mars", "Bruno Mars & Mark Ronson", "partial")]
    [DataRow("Simon and Garfunkel", "Simon & Garfunkel", "normalized")]
    [DataRow("The Beatles", "The Rolling Stones", "none")]
    [DataRow("Glenn Miller Orchestra", "Count Basie Orchestra", "none")]
    [DataRow("Vanilla Ice", "Pablo Nouvelle", "none")]
    public void ArtistMatch_CountsASharedNameAsPartial(string requested, string found, string expected)
    {
        Assert.AreEqual(expected, MatchEvidence.ArtistMatch(requested, found));
    }

    [TestMethod]
    [DataRow("Rice Rice Baby", "Mark Jonathan Davis", "Spanish Rice", "Randy Carlos", true)]
    [DataRow("Ice Ice Baby", "Vanilla Ice", "Ice", "Pablo Nouvelle", true)]
    [DataRow("Ice Ice Baby", "Vanilla Ice", "Hooked", "Vanilla Ice", true)]
    [DataRow("Moon River", "Andy Williams", "Moon River", "Lisa Ono", false)]
    [DataRow("Uptown Funk (feat. Bruno Mars)", "Mark Ronson", "Uptown Funk", "Mark Ronson", false)]
    [DataRow("Uptown Funk", "Mark Ronson", "Uptown Funk", "Mark Ronson & Bruno Mars", false)]
    [DataRow("Wake Me Up Before You Go Go", "Wham!", "Wake Me Up Before You Go-Go", "Wham!", false)]
    [DataRow("Don't Stop Me Now", "Queen", "Dont Stop Me Now", "Queen", false)]
    [DataRow("Mrs. Robinson - 2001 Remaster", "Simon and Garfunkel", "Mrs. Robinson", "Simon & Garfunkel", false)]
    [DataRow("Uptown Funk - Live", "Mark Ronson, Bruno Mars", "Uptown Funk", "Bruno Mars & Mark Ronson", false)]
    [DataRow("Uptown Funk - Live", "The Mark Ronson Band", "Uptown Funk", "The Bruno Mars Band", true)]
    public void Unrelated_DropsHitsThatOnlyShareAWord(
        string title, string artist, string foundTitle, string foundArtist, bool expected)
    {
        var evidence = MatchEvidence.Build(title, artist, null, foundTitle, foundArtist, null);

        Assert.AreEqual(expected, MatchEvidence.Unrelated(evidence));
    }

    [TestMethod]
    [DataRow("Blue Bayou", "Linda Ronstadt", 231, 233, "high")]
    [DataRow("Blue Bayou", "Linda Ronstadt", null, 233, "high")]
    [DataRow("Blue Bayou", "Linda Ronstadt", 231, null, "high")]
    [DataRow("Blue Bayou", "Linda Ronstadt", 231, 241, "high")]
    [DataRow("Blue Bayou", "Linda Ronstadt", 231, 246, "high")]
    [DataRow("Blue Bayou", "Linda Ronstadt", 231, 247, "medium")]
    [DataRow("Blue Bayou", "Linda Ronstadt", 231, 400, "medium")]
    [DataRow("Blue Bayou", "Linda Ronstadt & Friends", 231, 231, "medium")]
    [DataRow("Blue Bayou", "Roy Orbison", 231, 231, "low")]
    [DataRow("Blue Bayou (Remix)", "Linda Ronstadt", 231, 231, "low")]
    public void Build_SuggestsAConfidence(
        string title, string artist, int? requestedSeconds, int? lengthSeconds, string expected)
    {
        var evidence = MatchEvidence.Build(title, artist, requestedSeconds, "Blue Bayou", "Linda Ronstadt", lengthSeconds);

        Assert.AreEqual(expected, evidence.Confidence);
    }

    [TestMethod]
    [DataRow("Blue Bayou", "Linda Ronstadt", 231, "Blue Bayou", "Linda Ronstadt", 246, true)]
    [DataRow("Blue Bayou", "Linda Ronstadt", 231, "Blue Bayou", "Linda Ronstadt", 247, false)]
    [DataRow("blue bayou", "Linda  Ronstadt", null, "Blue Bayou", "Linda Ronstadt", null, true)]
    [DataRow("blue bayou", "Linda Ronstadt", 231, "Blue Bayou", "Linda Ronstadt", null, true)]
    [DataRow("Don't Stop Me Now", "Queen", 209, "Dont Stop Me Now", "Queen", 340, false)]
    [DataRow("Don't Stop Me Now", "Queen", 209, "Dont Stop Me Now", "Queen", 215, true)]
    [DataRow("Blue Bayou", "Linda Ronstadt & Friends", null, "Blue Bayou", "Linda Ronstadt", null, false)]
    [DataRow("Blue Bayou (Live)", "Linda Ronstadt", null, "Blue Bayou", "Linda Ronstadt", null, false)]
    [DataRow("Blue Bayou", "Roy Orbison", null, "Blue Bayou", "Linda Ronstadt", null, false)]
    public void SameSong_NeedsTheTextAndALengthWithinTheTolerance(string title, string artist, int? requestedSeconds,
        string foundTitle, string foundArtist, int? lengthSeconds, bool expected)
    {
        var evidence = MatchEvidence.Build(title, artist, requestedSeconds, foundTitle, foundArtist, lengthSeconds);

        Assert.AreEqual(expected, MatchEvidence.SameSong(evidence));
    }

    [TestMethod]
    public void Build_ReportsTheLengthDifference()
    {
        Assert.AreEqual(7, MatchEvidence.Build("a", "b", 240, "a", "b", 233).LengthDeltaSeconds);
        Assert.AreEqual(7, MatchEvidence.Build("a", "b", 226, "a", "b", 233).LengthDeltaSeconds);
        Assert.IsNull(MatchEvidence.Build("a", "b", null, "a", "b", 233).LengthDeltaSeconds);
    }
}
