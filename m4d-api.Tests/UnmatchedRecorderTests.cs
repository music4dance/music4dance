using System.Text;
using System.Text.Json;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using static m4dApi.Tests.FakeSearch;

namespace m4dApi.Tests;

[TestClass]
public class UnmatchedRecorderTests
{
    private FakePartners _partners;

    [TestInitialize]
    public void Initialize() => _partners = new FakePartners();

    private async Task Resolve(FakeSearch search, string body)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.Headers.Authorization = $"Bearer {_partners.Key}";
        _ = await new ResolveFunctions(search.Resolver, _partners.Gate, _partners.Usage, _partners.Unmatched,
            NullLogger<ResolveFunctions>.Instance).Resolve(context.Request);
    }

    private static ResolveResult Result(string match, params Candidate[] candidates) => new(match, null, candidates, []);

    private static Candidate Candidate(string songId, params string[] matchedBy) =>
        new(songId, null, null, null, null, null, null, [], matchedBy.Length == 0 ? null : matchedBy, null);

    [TestMethod]
    public async Task Resolve_QueuesMissesButNotExactMatches()
    {
        await Resolve(new FakeSearch().Returns(Song("a", serviceIds: ["R:USWB19902945"])), "{\"isrc\":\"USWB19902945\"}");
        await Resolve(new FakeSearch(), "{\"isrc\":\"uswb1-9902946\",\"appleMusicId\":\"123\",\"title\":\"Song\",\"artist\":\"Band\",\"durationSeconds\":200}");
        await _partners.Unmatched.Flush(CancellationToken.None);

        var message = _partners.Queue.Messages.Single();
        Assert.AreEqual(FakePartners.ClientId, message.ClientId);
        Assert.AreEqual("none", message.Match);
        Assert.AreEqual("USWB19902946", message.Isrc);
        Assert.AreEqual("123", message.AppleMusicId);
        Assert.AreEqual(200, message.DurationSeconds);
        Assert.AreEqual("R:USWB19902946,I:123", message.Key);
        Assert.IsEmpty(message.Candidates);
    }

    [TestMethod]
    public async Task Resolve_QueuesFuzzyCandidates()
    {
        await Resolve(new FakeSearch().Returns().Returns(Song("a", dances: ("WCS", 3, 120, null)), Song("b", dances: ("WCS", 1, 120, null))),
            "{\"appleMusicId\":\"123\",\"title\":\"Blue Bayou\",\"artist\":\"Linda Ronstadt\"}");
        await _partners.Unmatched.Flush(CancellationToken.None);

        var message = _partners.Queue.Messages.Single();
        Assert.AreEqual("fuzzy", message.Match);
        CollectionAssert.AreEqual(new[] { "a", "b" }, message.Candidates.Select(c => c.SongId).ToArray());
        Assert.IsNull(message.Candidates[0].MatchedBy);
    }

    [TestMethod]
    public async Task Resolve_QueuesAmbiguousCandidatesWithTheIdsEachHolds()
    {
        await Resolve(new FakeSearch().Returns(
                Song("a", serviceIds: ["R:USWB19902945"]), Song("b", serviceIds: ["I:123"])),
            "{\"isrc\":\"USWB19902945\",\"appleMusicId\":\"123\"}");
        await _partners.Unmatched.Flush(CancellationToken.None);

        var message = _partners.Queue.Messages.Single();
        Assert.AreEqual("ambiguous", message.Match);
        Assert.AreEqual("a", message.Candidates[0].SongId);
        CollectionAssert.AreEqual(new[] { "isrc" }, message.Candidates[0].MatchedBy);
        CollectionAssert.AreEqual(new[] { "appleMusicId" }, message.Candidates[1].MatchedBy);
        Assert.AreEqual("R:USWB19902945", UnmatchedTracks.ServiceId("isrc", message));
        Assert.AreEqual("I:123", UnmatchedTracks.ServiceId("appleMusicId", message));
    }

    [TestMethod]
    public async Task Flush_SendsOneMessagePerTrackWithItsCount()
    {
        var request = new ResolveRequest("USWB19902946", null, null, "Song", "Band", null);
        _partners.Unmatched.Record("c", request, Result("none"));
        _partners.Time.Advance(TimeSpan.FromMinutes(1));
        _partners.Unmatched.Record("c", request with { Isrc = "uswb19902946" }, Result("fuzzy", Candidate("a")));
        _partners.Unmatched.Record("other", request, Result("none"));

        await _partners.Unmatched.Flush(CancellationToken.None);

        Assert.HasCount(2, _partners.Queue.Messages);
        var message = _partners.Queue.Messages.Single(m => m.ClientId == "c");
        Assert.AreEqual(2, message.Count);
        Assert.AreEqual("fuzzy", message.Match);
        Assert.AreEqual(TimeSpan.FromMinutes(1), message.LastSeen - message.FirstSeen);
        Assert.AreEqual(0, _partners.Unmatched.PendingCount);
    }

    [TestMethod]
    public async Task Flush_KeepsTracksWhenStorageFails()
    {
        var request = new ResolveRequest(null, null, null, "Song", "Band", null);
        _partners.Unmatched.Record("c", request, Result("none"));
        _partners.Queue.Fail = true;

        await _partners.Unmatched.Flush(CancellationToken.None);
        _partners.Unmatched.Record("c", request, Result("none"));
        _partners.Queue.Fail = false;
        await _partners.Unmatched.Flush(CancellationToken.None);

        var message = _partners.Queue.Messages.Single();
        Assert.AreEqual(2, message.Count);
        Assert.AreEqual("T:song|band", message.Key);
    }

    [TestMethod]
    public void Record_DropsNewTracksPastTheBufferLimit()
    {
        foreach (var i in Enumerable.Range(0, UnmatchedRecorder.MaxPending + 10))
        {
            _partners.Unmatched.Record("c", new ResolveRequest(null, $"{i}", null, null, null, null), Result("none"));
        }

        Assert.AreEqual(UnmatchedRecorder.MaxPending, _partners.Unmatched.PendingCount);
    }

    [TestMethod]
    public void Message_RoundTripsAsTheWebAppReadsIt()
    {
        var now = DateTimeOffset.Parse("2026-11-29T12:00:00Z");
        var message = new UnmatchedMessage("c", "ambiguous", "USWB19902946", "123", null, "Song", "Band", 200,
            [new UnmatchedCandidate("a", ["isrc"])], 3, now, now);

        var json = JsonSerializer.Serialize(message, JsonSerializerOptions.Web);

        StringAssert.Contains(json, "\"appleMusicId\":\"123\"");
        Assert.IsFalse(json.Contains("\"key\"", StringComparison.Ordinal));
        var back = JsonSerializer.Deserialize<UnmatchedMessage>(json, JsonSerializerOptions.Web);
        Assert.AreEqual(message.Key, back.Key);
        Assert.AreEqual("a", back.Candidates[0].SongId);
        Assert.AreEqual(3, back.Count);
    }

    [TestMethod]
    [DataRow(SeverityLevel.Information, false)]
    [DataRow(SeverityLevel.Warning, true)]
    [DataRow(SeverityLevel.Error, true)]
    public void SampleBelowWarnings_KeepsWarningsAndErrors(SeverityLevel level, bool kept)
    {
        Assert.AreEqual(kept, SampleBelowWarnings.AlwaysKeep(new TraceTelemetry("x", level)));
    }

    [TestMethod]
    public void SampleBelowWarnings_KeepsExceptionsAndSamplesRequests()
    {
        Assert.IsTrue(SampleBelowWarnings.AlwaysKeep(new ExceptionTelemetry(new InvalidOperationException())));
        Assert.IsFalse(SampleBelowWarnings.AlwaysKeep(new RequestTelemetry()));
        Assert.IsFalse(SampleBelowWarnings.AlwaysKeep((ITelemetry)new DependencyTelemetry()));
    }
}
