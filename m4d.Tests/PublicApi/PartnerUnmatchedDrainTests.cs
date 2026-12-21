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
        public bool FailDelete { get; set; }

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
            if (FailDelete)
            {
                throw new Azure.RequestFailedException(404, "pop receipt expired");
            }

            Deleted.Add(message.MessageId);
            return Task.CompletedTask;
        }
    }

    private static readonly Guid SongA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid SongB = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid MergedB = Guid.Parse("00000000-0000-0000-0000-0000000000bb");
    private static readonly DateTimeOffset Seen = DateTimeOffset.Parse("2026-11-29T12:00:00Z");

    private DanceMusicCoreService _dms = null!;
    private DbContextOptions<DanceMusicContext> _options = null!;

    // Every song is current unless a test says otherwise
    private Dictionary<Guid, Guid?> _current = null!;

    [TestInitialize]
    public void Initialize()
    {
        _options = new DbContextOptionsBuilder<DanceMusicContext>()
            .UseInMemoryDatabase($"partner-unmatched-{Guid.NewGuid()}")
            .Options;
        var context = new DanceMusicContext(_options);
        _dms = new DanceMusicCoreService(context, null, null);
        _current = [];
    }

    [TestCleanup]
    public void Cleanup() => _dms.Dispose();

    private PartnerUnmatchedDrain Drain() => Drain(_ => { });

    // A drain whose song lookup runs <paramref name="lookup"/> first, to make it fail
    private PartnerUnmatchedDrain Drain(Action<IReadOnlyCollection<Guid>> lookup) =>
        new(_dms, ids =>
        {
            lookup(ids);
            return Task.FromResult<IReadOnlyDictionary<Guid, Guid>>(ids
                .Select(id => (Id: id, Current: _current.TryGetValue(id, out var current) ? current : id))
                .Where(s => s.Current.HasValue)
                .ToDictionary(s => s.Id, s => s.Current.GetValueOrDefault()));
        }, NullLogger.Instance);

    private static UnmatchedMessage Ambiguous() => Message("ambiguous",
        candidates: [new UnmatchedCandidate(SongA.ToString(), ["isrc"]), new UnmatchedCandidate(SongB.ToString(), ["appleMusicId"])]);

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
    public async Task Drain_CountsEachClientsLookupsOfATrackSeparately()
    {
        var queue = new FakeQueue()
            .Add(Message("none", count: 3))
            .Add(Message("none", count: 2, seen: Seen.AddHours(2)) with { ClientId = "other" })
            .Add(Message("none", count: 4, seen: Seen.AddHours(1)));

        _ = await Drain().Drain(queue, 5, CancellationToken.None);

        var row = await _dms.Context.PartnerUnmatchedTracks.Include(t => t.Clients).SingleAsync();
        Assert.AreEqual(9, row.Requests);
        Assert.AreEqual("other", row.ClientId);
        var acme = row.Clients.Single(c => c.ClientId == "acme");
        Assert.AreEqual(7, acme.Requests);
        Assert.AreEqual(Seen, acme.FirstSeen);
        Assert.AreEqual(Seen.AddHours(1), acme.LastSeen);
        var other = row.Clients.Single(c => c.ClientId == "other");
        Assert.AreEqual(2, other.Requests);
        Assert.AreEqual(Seen.AddHours(2), other.FirstSeen);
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
        var queue = new FakeQueue().Add(Message("none", isrc: null!, apple: null!));

        _ = await Drain().Drain(queue, 1, CancellationToken.None);

        var row = await _dms.Context.PartnerUnmatchedTracks.SingleAsync();
        Assert.AreEqual("T:blue bayou|linda ronstadt", row.TrackKey);
        Assert.IsFalse(row.HasIds);
    }

    [TestMethod]
    [DataRow(null, DisplayName = "title and artist")]
    [DataRow("USWB19902946", DisplayName = "ISRC only")]
    public async Task Drain_MarksAFuzzyTrackWithNothingToAttachFound(string isrc)
    {
        var queue = new FakeQueue().Add(Message("fuzzy", isrc: isrc!, apple: null!,
            candidates: new UnmatchedCandidate(SongA.ToString(), null)));

        _ = await Drain().Drain(queue, 1, CancellationToken.None);

        var row = await _dms.Context.PartnerUnmatchedTracks.SingleAsync();
        Assert.AreEqual(PartnerUnmatchedStatus.Found, row.Status);
        Assert.AreEqual(1, row.Requests);
        CollectionAssert.AreEqual(new[] { SongA }, row.Candidates.ToList());
    }

    [TestMethod]
    public async Task Drain_MovesAnOpenTrackBetweenPendingAndFoundByItsLatestLookup()
    {
        // A miss by ISRC; the song is added (without that ISRC), so the next lookups find it by
        // title; then it's gone again
        var steps = new[]
        {
            ("none", PartnerUnmatchedStatus.Pending),
            ("fuzzy", PartnerUnmatchedStatus.Found),
            ("none", PartnerUnmatchedStatus.Pending),
        };
        foreach (var ((match, expected), i) in steps.Select((s, i) => (s, i)))
        {
            var candidates = match == "fuzzy" ? new[] { new UnmatchedCandidate(SongA.ToString(), null) } : [];
            _ = await Drain().Drain(new FakeQueue().Add(Message(match, apple: null!, seen: Seen.AddHours(i),
                candidates: candidates)), 1, CancellationToken.None);

            var row = await _dms.Context.PartnerUnmatchedTracks.AsNoTracking().SingleAsync();
            Assert.AreEqual(expected, row.Status, $"after {match}");
            Assert.AreEqual(i + 1, row.Requests);
        }
    }

    [TestMethod]
    public async Task Drain_LeavesADismissedTrackDismissedWhenItsFound()
    {
        _ = await Drain().Drain(new FakeQueue().Add(Message("none", apple: null!)), 1, CancellationToken.None);
        var row = await _dms.Context.PartnerUnmatchedTracks.SingleAsync();
        row.Status = PartnerUnmatchedStatus.Dismissed;
        _ = await _dms.Context.SaveChangesAsync();

        _ = await Drain().Drain(new FakeQueue().Add(Message("fuzzy", apple: null!, seen: Seen.AddHours(1))),
            1, CancellationToken.None);

        row = await _dms.Context.PartnerUnmatchedTracks.AsNoTracking().SingleAsync();
        Assert.AreEqual(PartnerUnmatchedStatus.Dismissed, row.Status);
        Assert.AreEqual("fuzzy", row.Match);
    }

    [TestMethod]
    [DataRow("none", PartnerUnmatchedStatus.Pending, DisplayName = "a miss reopens it")]
    [DataRow("fuzzy", PartnerUnmatchedStatus.Checked, DisplayName = "a match keeps it checked")]
    public async Task Drain_ReopensACheckedTrackOnlyWhenALookupMisses(string match, PartnerUnmatchedStatus expected)
    {
        _ = await Drain().Drain(new FakeQueue().Add(Message("fuzzy", apple: null!)), 1, CancellationToken.None);
        var row = await _dms.Context.PartnerUnmatchedTracks.SingleAsync();
        row.Status = PartnerUnmatchedStatus.Checked;
        row.ResolvedBy = "admin";
        row.ResolvedAt = Seen;
        _ = await _dms.Context.SaveChangesAsync();

        _ = await Drain().Drain(new FakeQueue().Add(Message(match, apple: null!, seen: Seen.AddHours(1))),
            1, CancellationToken.None);

        row = await _dms.Context.PartnerUnmatchedTracks.AsNoTracking().SingleAsync();
        Assert.AreEqual(expected, row.Status);
        Assert.AreEqual(expected == PartnerUnmatchedStatus.Checked ? "admin" : null, row.ResolvedBy);
    }

    [TestMethod]
    public async Task Drain_KeepsAnAdminsResolutionMadeAfterItReadTheRow()
    {
        // The drain's context still holds the row as Pending when an admin dismisses it elsewhere
        _ = await Drain().Drain(new FakeQueue().Add(Message("none", apple: null!)), 1, CancellationToken.None);
        _ = await _dms.Context.PartnerUnmatchedTracks.SingleAsync();
        await using (var admin = new DanceMusicContext(_options))
        {
            var row = await admin.PartnerUnmatchedTracks.SingleAsync();
            row.Status = PartnerUnmatchedStatus.Dismissed;
            _ = await admin.SaveChangesAsync();
        }

        var result = await Drain().Drain(new FakeQueue().Add(Message("fuzzy", apple: null!, count: 2,
            seen: Seen.AddHours(1))), 1, CancellationToken.None);

        Assert.AreEqual(1, result.Tracks);
        var saved = await _dms.Context.PartnerUnmatchedTracks.AsNoTracking().SingleAsync();
        Assert.AreEqual(PartnerUnmatchedStatus.Dismissed, saved.Status);
        Assert.AreEqual(3, saved.Requests);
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
    public async Task Drain_ProcessesMessagesThatWereReceivedOftenWithoutFailing()
    {
        // Received many times during an earlier outage: nothing wrong with the message itself
        var queue = new FakeQueue().Add(Message("none"), dequeueCount: PartnerUnmatchedDrain.MaxDequeueCount + 3);

        var result = await Drain().Drain(queue, 1, CancellationToken.None);

        Assert.AreEqual(1, result.Tracks);
        Assert.AreEqual(1, await _dms.Context.PartnerUnmatchedTracks.CountAsync());
    }

    [TestMethod]
    public async Task Drain_DropsUnreadableMessages()
    {
        var queue = new FakeQueue();
        queue.Messages.Add(new ReceivedUnmatched("bad", "pop", 1, null));

        var result = await Drain().Drain(queue, 1, CancellationToken.None);

        Assert.AreEqual(1, result.Dropped);
        CollectionAssert.AreEqual(new[] { "bad" }, queue.Deleted);
    }

    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(PartnerUnmatchedDrain.MaxDequeueCount, 1)]
    public async Task Drain_DropsAMessageThatKeepsFailingForItsOwnReasons(int dequeueCount, int dropped)
    {
        var queue = new FakeQueue().Add(Ambiguous(), dequeueCount);

        var result = await Drain(_ => throw new FormatException("bad candidate")).Drain(queue, 1, CancellationToken.None);

        Assert.AreEqual(dropped, result.Dropped);
        Assert.AreEqual(1 - dropped, result.Failed);
        Assert.HasCount(dropped, queue.Deleted);
    }

    [TestMethod]
    public async Task Drain_StopsInAnOutageAndNeverDrops()
    {
        var queue = new FakeQueue()
            .Add(Ambiguous(), dequeueCount: PartnerUnmatchedDrain.MaxDequeueCount + 10)
            .Add(Message("none"));
        var calls = 0;

        var result = await Drain(_ =>
        {
            calls++;
            throw new InvalidOperationException("Azure Search service is unavailable");
        }).Drain(queue, 5, CancellationToken.None);

        Assert.AreEqual(1, calls);
        Assert.AreEqual(1, result.Failed);
        Assert.AreEqual(0, result.Dropped);
        Assert.IsEmpty(queue.Deleted);
        // The rest of the batch wasn't touched; the context is clean for the next drain
        Assert.AreEqual(0, await _dms.Context.PartnerUnmatchedTracks.CountAsync());
        _ = await Drain().Drain(new FakeQueue().Add(Message("none")), 1, CancellationToken.None);
        Assert.AreEqual(1, await _dms.Context.PartnerUnmatchedTracks.CountAsync());
    }

    [TestMethod]
    public void IsOutage_TellsDependencyFailuresFromBadMessages()
    {
        Assert.IsTrue(PartnerUnmatchedDrain.IsOutage(new Azure.RequestFailedException(503, "down")));
        Assert.IsTrue(PartnerUnmatchedDrain.IsOutage(new InvalidOperationException("Azure Search service is unavailable")));
        Assert.IsTrue(PartnerUnmatchedDrain.IsOutage(new DbUpdateException("unique key")));
        Assert.IsTrue(PartnerUnmatchedDrain.IsOutage(new AggregateException(new TimeoutException())));
        Assert.IsFalse(PartnerUnmatchedDrain.IsOutage(new FormatException()));
        Assert.IsFalse(PartnerUnmatchedDrain.IsOutage(new InvalidOperationException("Sequence contains no elements")));
    }

    [TestMethod]
    public async Task Drain_CountsASavedMessageAsDoneWhenItsDeleteFails()
    {
        var queue = new FakeQueue { FailDelete = true }.Add(Message("none", count: 2));

        var result = await Drain().Drain(queue, 1, CancellationToken.None);

        Assert.AreEqual(1, result.Tracks);
        Assert.AreEqual(0, result.Failed);
        Assert.AreEqual(2, (await _dms.Context.PartnerUnmatchedTracks.SingleAsync()).Requests);
    }

    [TestMethod]
    public void Parse_ReadsWhatTheApiWritesAndRejectsJunk()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(Message("none"), System.Text.Json.JsonSerializerOptions.Web);

        Assert.AreEqual("R:USWB19902946,I:123", PartnerUnmatchedQueue.Parse(json).Key);
        Assert.IsNull(PartnerUnmatchedQueue.Parse("{not json"));
    }
}
