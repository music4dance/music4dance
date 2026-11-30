using m4dApi;

using Microsoft.EntityFrameworkCore;

namespace m4d.PublicApi;

public record PartnerDrainResult(int Messages, int Tracks, int Pairs, int Dropped, int Failed)
{
    public static readonly PartnerDrainResult Empty = new(0, 0, 0, 0, 0);

    public PartnerDrainResult Add(PartnerDrainResult other) =>
        new(Messages + other.Messages, Tracks + other.Tracks, Pairs + other.Pairs, Dropped + other.Dropped,
            Failed + other.Failed);

    public override string ToString() =>
        $"{Messages} message(s): {Tracks} unmatched track(s), {Pairs} shared-id pair(s), {Dropped} dropped, {Failed} left to retry";
}

/// <summary>
/// Moves m4d-api's unmatched queue into SQL. An ambiguous result (the partner's ids for one track
/// point at different songs) becomes shared-id candidate pairs, so the shared-id review page
/// merges or separates them; fuzzy and missed tracks become rows in PartnerUnmatchedTracks, one
/// per track with its request count. A message is deleted only after its rows are saved, so a
/// failure leaves it for the next drain. See the Reviewing unmatched ids section of
/// architecture/plans/partner-api-standalone-host.md.
/// </summary>
/// <param name="currentSong">
/// The song an id names now: itself, the song it was merged into, or null if it's gone. The queue
/// can be days old.
/// </param>
public class PartnerUnmatchedDrain(
    DanceMusicCoreService dms, Func<Guid, Task<Guid?>> currentSong, ILogger logger)
{
    public const string SourcePrefix = "Partner API";

    // How long a received message stays hidden; longer than one batch takes
    public static readonly TimeSpan Visibility = TimeSpan.FromMinutes(5);

    // A message that failed this many times is dropped rather than retried forever
    public const int MaxDequeueCount = 5;

    public const int BatchSize = 32;

    private DanceMusicContext Context => dms.Context;

    public static PartnerUnmatchedDrain ForSongIndex(DanceMusicCoreService dms, ILogger logger) =>
        new(dms, async id => (await dms.SongIndex.FindMergedSong(id))?.SongId, logger);

    public static string Source(string clientId) => $"{SourcePrefix} ({clientId})";

    /// <summary>Drains up to <paramref name="maxBatches"/> batches of 32, stopping early when the queue is empty.</summary>
    public async Task<PartnerDrainResult> Drain(IPartnerUnmatchedQueue queue, int maxBatches,
        CancellationToken cancellationToken)
    {
        var total = PartnerDrainResult.Empty;
        for (var batch = 0; batch < maxBatches && !cancellationToken.IsCancellationRequested; batch++)
        {
            var messages = await queue.Receive(BatchSize, Visibility, cancellationToken);
            if (messages.Count == 0)
            {
                break;
            }

            foreach (var message in messages)
            {
                total = total.Add(await Process(queue, message, cancellationToken));
            }
        }

        return total;
    }

    private async Task<PartnerDrainResult> Process(IPartnerUnmatchedQueue queue, ReceivedUnmatched received,
        CancellationToken cancellationToken)
    {
        var message = received.Message;
        if (message == null || received.DequeueCount > MaxDequeueCount)
        {
            logger.LogWarning("Dropping unmatched-queue message {MessageId} ({Reason})", received.MessageId,
                message == null ? "unreadable" : $"failed {received.DequeueCount} times");
            await queue.Delete(received, cancellationToken);
            return new PartnerDrainResult(1, 0, 0, 1, 0);
        }

        try
        {
            var result = message.Match == "ambiguous"
                ? new PartnerDrainResult(1, 0, await RecordPairs(message), 0, 0)
                : new PartnerDrainResult(1, await RecordTrack(message), 0, 0, 0);
            _ = await Context.SaveChangesAsync(cancellationToken);
            await queue.Delete(received, cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Includes a unique-key race with another instance draining the same track: the
            // message comes back after Visibility and is retried against the saved row
            logger.LogWarning(ex, "Couldn't drain unmatched-queue message {MessageId} ({Key}); it will be retried",
                received.MessageId, message.Key);
            Context.ChangeTracker.Clear();
            return new PartnerDrainResult(1, 0, 0, 0, 1);
        }
    }

    /// <summary>
    /// One shared-id candidate per pair of the result's songs, with the partner's ids each of the
    /// two holds. Songs merged since the lookup are followed; a pair that's now one song is skipped.
    /// </summary>
    private async Task<int> RecordPairs(UnmatchedMessage message)
    {
        var songs = new List<(Guid Song, string[] Ids)>();
        foreach (var candidate in message.Candidates ?? [])
        {
            if (!Guid.TryParse(candidate.SongId, out var id) || await currentSong(id) is not { } song)
            {
                continue;
            }

            var ids = (candidate.MatchedBy ?? [])
                .Select(method => UnmatchedTracks.ServiceId(method, message))
                .Where(i => i != null)
                .ToArray();
            songs.Add((song, ids));
        }

        var detail = Detail(message);
        var pairs = songs
            .SelectMany((a, i) => songs.Skip(i + 1).Select(b => (a, b)))
            .Where(p => p.a.Song != p.b.Song)
            .ToList();
        foreach (var (a, b) in pairs)
        {
            await dms.SharedIds.Record(a.Song, b.Song, [.. a.Ids, .. b.Ids], Source(message.ClientId), detail);
        }

        return pairs.Count;
    }

    private async Task<int> RecordTrack(UnmatchedMessage message)
    {
        var key = message.Key;
        var row = await Context.PartnerUnmatchedTracks.FirstOrDefaultAsync(t => t.TrackKey == key);
        if (row == null)
        {
            row = new PartnerUnmatchedTrack
            {
                TrackKey = key,
                FirstSeen = message.FirstSeen,
                LastSeen = message.LastSeen,
                Status = PartnerUnmatchedStatus.Pending,
            };
            _ = Context.PartnerUnmatchedTracks.Add(row);
        }

        // Resolved rows keep counting, as demand, but keep their status
        row.Requests += Math.Max(message.Count, 1);
        if (message.FirstSeen < row.FirstSeen)
        {
            row.FirstSeen = message.FirstSeen;
        }

        // The latest lookup's details win; ids and names only fill in what's missing
        row.Isrc ??= Cut(message.Isrc, 12);
        row.AppleMusicId ??= Cut(message.AppleMusicId, 20);
        row.SpotifyId ??= Cut(message.SpotifyId, 22);
        if (message.LastSeen >= row.LastSeen || row.Match == null)
        {
            row.LastSeen = message.LastSeen;
            row.Match = Cut(message.Match, 16);
            row.ClientId = Cut(message.ClientId, 40);
            row.Title = Cut(message.Title, 300) ?? row.Title;
            row.Artist = Cut(message.Artist, 300) ?? row.Artist;
            row.DurationSeconds = message.DurationSeconds ?? row.DurationSeconds;
            row.CandidateSongIds = Cut(string.Join(",", (message.Candidates ?? []).Select(c => c.SongId)), 200);
        }

        return 1;
    }

    private static string Detail(UnmatchedMessage message)
    {
        var length = message.DurationSeconds is { } seconds ? $", {seconds / 60}:{seconds % 60:00}" : string.Empty;
        return $"Partner lookup: {message.Title ?? "(no title)"} by {message.Artist ?? "(no artist)"}{length}";
    }

    private static string Cut(string s, int max) =>
        string.IsNullOrEmpty(s) ? null : s.Length > max ? s[..max] : s;
}

/// <summary>
/// Drains the unmatched queue every 15 minutes while PartnerApi:UnmatchedQueueUri is set, so
/// ambiguous lookups reach the shared-id review page without anyone opening the partner pages.
/// The review page also drains when it opens.
/// </summary>
public class PartnerUnmatchedDrainService(
    IServiceScopeFactory scopes, IPartnerUnmatchedQueue queue, ILogger<PartnerUnmatchedDrainService> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    // Enough for any plausible backlog without holding a context for long
    public const int MaxBatches = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!queue.IsConnected)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                using var scope = scopes.CreateScope();
                var provider = scope.ServiceProvider;
                using var dms = new DanceMusicCoreService(
                    provider.GetRequiredService<DanceMusicContext>(),
                    provider.GetRequiredService<ISearchServiceManager>(),
                    provider.GetRequiredService<IDanceStatsManager>());
                var result = await PartnerUnmatchedDrain.ForSongIndex(dms, logger)
                    .Drain(queue, MaxBatches, stoppingToken);
                if (result.Messages > 0)
                {
                    logger.LogInformation("Drained the partner unmatched queue: {Result}", result);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Storage, SQL or Search down: the messages wait for the next drain
                logger.LogWarning(ex, "Couldn't drain the partner unmatched queue; will retry in {Interval}", Interval);
            }
        }
    }
}
