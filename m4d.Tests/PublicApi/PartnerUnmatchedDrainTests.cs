using m4d.PublicApi;

using m4dApi;

using m4dModels;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace m4d.Tests.PublicApi;

[TestClass]
public class PartnerUnmatchedDrainTests
{
    private sealed class FakeQueue : IPartnerUnmatchedQueue
    {
        private int _next;

        public List<ReceivedUnmatched> Messages { get; } = [];
        public List<string> Deleted { get; } = [];

        public bool IsConnected => true;

        public FakeQueue Add(UnmatchedMessage message, long dequeueCount = 1)
        {
            Messages.Add(new ReceivedUnmatched($"m{++_next}", "pop", dequeueCount, message));
            return this;
        }

        public Task<IReadOnlyList<ReceivedUnmatched>> Receive(int max, TimeSpan visibility,
            CancellationToken cancellationToken)
        {
            // Like a Storage queue: what's received stays hidden until deleted, so each batch is new
            var batch = Messages.Take(max).ToList();
            Messages.RemoveRange(0, batch.Count);
            return Task.FromResult<IReadOnlyList<ReceivedUnmatched>>(batch);
        }

        public Task Delete(ReceivedUnmatched message, CancellationToken cancellationToken)
        {
            Deleted.Add(message.MessageId);
            return Task.CompletedTask;
        }
    }

    private static readonly Guid SongA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid SongB = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid MergedB = Guid.Parse("00000000-0000-0000-0000-0000000000bb");
    private static readonly DateTimeOffset Seen = DateTimeOffset.Parse("2026-11-29T12:00:00Z");

    private DanceMusicCoreService _dms;

    // Every song is current unless a test says otherwise
    private Dictionary<Guid, Guid?> _current;

    [TestInitialize]
    public void Initialize()
    {
        var context = new DanceMusicContext(new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase($"partner-unmatched-{Guid.NewGuid()}")
            .Options);
        _dms = new DanceMusicCoreService(context, null, null);
        _current = [];
    }

    [TestCleanup]
    public void Cleanup() => _dms.Dispose();

    private PartnerUnmatchedDrain Drain() =>
        new(_dms, id => Task.FromResult(_current.TryGetValue(id, out var current) ? current : id),
            NullLogger.Instance);

    private static UnmatchedMessage Message(string match, string isrc = "USWB19902946", string apple = "123",
        int count = 1, DateTimeOffset? seen = null, params UnmatchedCandidate[] candidates) =>
        new("acme", match, isrc, apple, null, "Blue Bayou", "Linda Ronstadt", 231, candidates, count,
            seen ?? Seen, seen ?? Seen);

    [TestMethod]
    public async Task Drain_RecordsAFuzzyTrackAndDeletesTheMessage()
    {
        var queue = new FakeQueue().Add(Message("fuzzy", candidates: new UnmatchedCandidate(SongA.ToString(), null)));

        var result = await Drain().Drain(queue, 5, CancellationToken.None);

        Assert.AreEqual(1, result.Tracks);
        CollectionAssert.AreEqual(new[] { "m1" }, queue.Deleted);
        var row = await _dms.Context.PartnerUnmatchedTracks.SingleAsync();
        Assert.AreEqual("R:USWB19902946,I:123", row.TrackKey);
        Assert.AreEqual("fuzzy", row.Match);
        Assert.AreEqual("acme", row.ClientId);
        Assert.AreEqual(1, row.Requests);
        Assert.AreEqual(231, row.DurationSeconds);
        CollectionAssert.AreEqual(new[] { SongA }, row.Candidates.ToList());
        Assert.AreEqual(PartnerUnmatchedStatus.Pending, row.Status);
    }

    [TestMethod]
    public async Task Drain_AddsRepeatLookupsToOneRow()
    {
        var queue = new FakeQueue()
            .Add(Message("none", count: 3))
            .Add(Message("fuzzy", isrc: "uswb19902946", count: 2, seen: Seen.AddHours(1),
                candidates: new UnmatchedCandidate(SongA.ToString(), null)))
            .Add(Message("none", count: 1, seen: Seen.AddMinutes(-30)));

        _ = await Drain().Drain(queue, 5, CancellationToken.None);

        var row = await _dms.Context.PartnerUnmatchedTracks.SingleAsync();
        Assert.AreEqual(6, row.Requests);
        Assert.AreEqual(Seen.AddMinutes(-30), row.FirstSeen);
        Assert.AreEqual(Seen.AddHours(1), row.LastSeen);
        // The latest lookup's result wins over an older message drained after it
        Assert.AreEqual("fuzzy", row.Match);
        Assert.AreEqual(SongA.ToString(), row.CandidateSongIds);
    }

    [TestMethod]
    public async Task Drain_KeepsCountingADismissedTrackWithoutReopeningIt()
    {
        _ = await Drain().Drain(new FakeQueue().Add(Message("none")), 1, CancellationToken.None);
        var row = await _dms.Context.PartnerUnmatchedTracks.SingleAsync();
        row.Status = PartnerUnmatchedStatus.Dismissed;
        _ = await _dms.Context.SaveChangesAsync();

        _ = await Drain().Drain(new FakeQueue().Add(Message("none", count: 4)), 1, CancellationToken.None);

        row = await _dms.Context.PartnerUnmatchedTracks.AsNoTracking().SingleAsync();
        Assert.AreEqual(5, row.Requests);
        Assert.AreEqual(PartnerUnmatchedStatus.Dismissed, row.Status);
    }

    [TestMethod]
    public async Task Drain_KeysATrackWithoutIdsByTitleAndArtist()
    {
        var queue = new FakeQueue().Add(Message("none", isrc: null, apple: null));

        _ = await Drain().Drain(queue, 1, CancellationToken.None);

        var row = await _dms.Context.PartnerUnmatchedTracks.SingleAsync();
        Assert.AreEqual("T:blue bayou|linda ronstadt", row.TrackKey);
        Assert.IsFalse(row.HasIds);
    }

    [TestMethod]
    public async Task Drain_SendsAnAmbiguousResultToTheSharedIdQueue()
    {
        var queue = new FakeQueue().Add(Message("ambiguous",
            candidates: [new UnmatchedCandidate(SongA.ToString(), ["isrc"]), new UnmatchedCandidate(SongB.ToString(), ["appleMusicId"])]));

        var result = await Drain().Drain(queue, 1, CancellationToken.None);

        Assert.AreEqual(1, result.Pairs);
        Assert.AreEqual(0, await _dms.Context.PartnerUnmatchedTracks.CountAsync());
        var pair = await _dms.Context.SharedIdCandidates.SingleAsync();
        Assert.AreEqual((SongA, SongB), (pair.SongA, pair.SongB));
        Assert.AreEqual("I:123,R:USWB19902946", pair.ServiceIds);
        Assert.AreEqual("Partner API (acme)", pair.Source);
        StringAssert.Contains(pair.Detail, "Blue Bayou by Linda Ronstadt, 3:51");
        Assert.AreEqual(SharedIdStatus.Pending, pair.Status);
        CollectionAssert.AreEqual(new[] { "m1" }, queue.Deleted);
    }

    [TestMethod]
    public async Task Drain_FollowsMergedSongsAndSkipsAPairThatIsNowOneSong()
    {
        _current[SongB] = MergedB;
        var queue = new FakeQueue()
            .Add(Message("ambiguous",
                candidates: [new UnmatchedCandidate(SongA.ToString(), ["isrc"]), new UnmatchedCandidate(SongB.ToString(), ["appleMusicId"])]))
            .Add(Message("ambiguous", apple: "456",
                candidates: [new UnmatchedCandidate(MergedB.ToString(), ["isrc"]), new UnmatchedCandidate(SongB.ToString(), ["appleMusicId"])]));

        var result = await Drain().Drain(queue, 1, CancellationToken.None);

        Assert.AreEqual(1, result.Pairs);
        var pair = await _dms.Context.SharedIdCandidates.SingleAsync();
        Assert.AreEqual((SongA, MergedB), (pair.SongA, pair.SongB));
        Assert.HasCount(2, queue.Deleted);
    }

    [TestMethod]
    public async Task Drain_SkipsASongThatIsGone()
    {
        _current[SongB] = null;
        var queue = new FakeQueue().Add(Message("ambiguous",
            candidates: [new UnmatchedCandidate(SongA.ToString(), ["isrc"]), new UnmatchedCandidate(SongB.ToString(), ["appleMusicId"])]));

        var result = await Drain().Drain(queue, 1, CancellationToken.None);

        Assert.AreEqual(0, result.Pairs);
        Assert.AreEqual(0, await _dms.Context.SharedIdCandidates.CountAsync());
        Assert.HasCount(1, queue.Deleted);
    }

    [TestMethod]
    public async Task Drain_DropsUnreadableAndRepeatedlyFailingMessages()
    {
        var queue = new FakeQueue();
        queue.Messages.Add(new ReceivedUnmatched("bad", "pop", 1, null));
        _ = queue.Add(Message("none"), dequeueCount: PartnerUnmatchedDrain.MaxDequeueCount + 1);

        var result = await Drain().Drain(queue, 1, CancellationToken.None);

        Assert.AreEqual(2, result.Dropped);
        Assert.HasCount(2, queue.Deleted);
        Assert.AreEqual(0, await _dms.Context.PartnerUnmatchedTracks.CountAsync());
    }

    [TestMethod]
    public async Task Drain_LeavesAMessageItCouldNotSaveForTheNextDrain()
    {
        var queue = new FakeQueue().Add(Message("none"));
        var failing = new PartnerUnmatchedDrain(_dms,
            _ => throw new InvalidOperationException("Search down"), NullLogger.Instance);
        var ambiguous = new FakeQueue().Add(Message("ambiguous",
            candidates: [new UnmatchedCandidate(SongA.ToString(), ["isrc"]), new UnmatchedCandidate(SongB.ToString(), ["appleMusicId"])]));

        var result = await failing.Drain(ambiguous, 1, CancellationToken.None);

        Assert.AreEqual(1, result.Failed);
        Assert.IsEmpty(ambiguous.Deleted);
        // The context is clean for the next message
        _ = await Drain().Drain(queue, 1, CancellationToken.None);
        Assert.AreEqual(1, await _dms.Context.PartnerUnmatchedTracks.CountAsync());
    }

    [TestMethod]
    public void Parse_ReadsWhatTheApiWritesAndRejectsJunk()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(Message("none"), System.Text.Json.JsonSerializerOptions.Web);

        Assert.AreEqual("R:USWB19902946,I:123", PartnerUnmatchedQueue.Parse(json).Key);
        Assert.IsNull(PartnerUnmatchedQueue.Parse("{not json"));
    }
}
