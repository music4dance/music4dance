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
/// per track with its request count. See the Reviewing unmatched ids section of
/// architecture/infrastructure/partner-api.md.
/// </summary>
/// <remarks>
/// A message is deleted only after its rows are saved. If the delete itself fails, the rows stay
/// and the message counts as done: it comes back later and is counted again, which overstates
/// demand slightly but loses nothing. An outage (Storage, SQL, Search) stops the batch and never
/// drops a message, however often it has been received. Only a message that can't be read, or
/// fails for some other reason on its MaxDequeueCount-th receive, is dropped.
/// </remarks>
/// <param name="currentSongs">
/// The song each id names now: itself, or the song it was merged into. Ids of songs that are gone
/// are left out. The queue can be days old.
/// </param>
public class PartnerUnmatchedDrain(
    DanceMusicCoreService dms,
    Func<IReadOnlyCollection<Guid>, Task<IReadOnlyDictionary<Guid, Guid>>> currentSongs,
    ILogger logger)
{
    public const string SourcePrefix = "Partner API";

    // How long a received message stays hidden; longer than one batch takes
    public static readonly TimeSpan Visibility = TimeSpan.FromMinutes(5);

    // A message that failed this many times, other than in an outage, is dropped
    public const int MaxDequeueCount = 5;

    public const int BatchSize = 32;

    private DanceMusicContext Context => dms.Context;

    public static PartnerUnmatchedDrain ForSongIndex(DanceMusicCoreService dms, ILogger logger) =>
        new(dms,
            async ids => (await dms.SongIndex.FindCurrentSongs(ids)).ToDictionary(p => p.Key, p => p.Value.SongId),
            logger);

    public static string Source(string clientId) => $"{SourcePrefix} ({clientId})";

    /// <summary>
    /// True for a failure of a service the drain depends on, rather than of the message itself.
    /// SongIndex reports Search being unavailable as an InvalidOperationException.
    /// </summary>
    public static bool IsOutage(Exception ex) =>
        ex is Azure.RequestFailedException or TimeoutException or DbUpdateException
            or System.Data.Common.DbException or HttpRequestException
            or Azure.Identity.AuthenticationFailedException
        || (ex is InvalidOperationException && ex.Message.Contains("unavailable", StringComparison.OrdinalIgnoreCase))
        || (ex.InnerException != null && IsOutage(ex.InnerException));

    /// <summary>
    /// Drains up to <paramref name="maxBatches"/> batches of 32, stopping early when the queue is
    /// empty or a dependency is down.
    /// </summary>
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
                var (result, outage) = await Process(queue, message, cancellationToken);
                total = total.Add(result);
                if (outage)
                {
                    // The rest of the batch reappears after Visibility, for the next drain
                    return total;
                }
            }
        }

        return total;
    }

    private async Task<(PartnerDrainResult Result, bool Outage)> Process(IPartnerUnmatchedQueue queue,
        ReceivedUnmatched received, CancellationToken cancellationToken)
    {
        var message = received.Message;
        if (message == null)
        {
            logger.LogWarning("Dropping unreadable unmatched-queue message {MessageId}", received.MessageId);
            return (await Drop(queue, received), false);
        }

        PartnerDrainResult result;
        try
        {
            try
            {
                result = await Record(message, cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // An admin resolved the track after it was read: read it again, so their status stands
                Context.ChangeTracker.Clear();
                result = await Record(message, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Context.ChangeTracker.Clear();

            // A timeout surfaces as a cancellation the caller didn't ask for; it's an outage too
            if (IsOutage(ex) || ex is OperationCanceledException)
            {
                // Includes a unique-key race with another instance draining the same track: the
                // message comes back after Visibility and is retried against the saved row
                logger.LogWarning(ex, "Couldn't drain unmatched-queue message {MessageId} ({Key}); stopping until the next drain",
                    received.MessageId, message.Key);
                return (new PartnerDrainResult(1, 0, 0, 0, 1), true);
            }

            if (received.DequeueCount >= MaxDequeueCount)
            {
                logger.LogWarning(ex, "Dropping unmatched-queue message {MessageId} ({Key}) after {Count} failures",
                    received.MessageId, message.Key, received.DequeueCount);
                return (await Drop(queue, received), false);
            }

            logger.LogWarning(ex, "Couldn't drain unmatched-queue message {MessageId} ({Key}); it will be retried",
                received.MessageId, message.Key);
            return (new PartnerDrainResult(1, 0, 0, 0, 1), false);
        }
        catch (OperationCanceledException)
        {
            Context.ChangeTracker.Clear();
            throw;
        }

        // Saved: the message is done from here, even if deleting it fails
        _ = await TryDelete(queue, received);
        return (result, false);
    }

    private async Task<PartnerDrainResult> Record(UnmatchedMessage message, CancellationToken cancellationToken)
    {
        var result = message.Match == "ambiguous"
            ? new PartnerDrainResult(1, 0, await RecordPairs(message), 0, 0)
            : new PartnerDrainResult(1, await RecordTrack(message), 0, 0, 0);
        _ = await Context.SaveChangesAsync(cancellationToken);
        return result;
    }

    private async Task<PartnerDrainResult> Drop(IPartnerUnmatchedQueue queue, ReceivedUnmatched received) =>
        await TryDelete(queue, received)
            ? new PartnerDrainResult(1, 0, 0, 1, 0)
            : new PartnerDrainResult(1, 0, 0, 0, 1);

    // Not cancellable: once the rows are saved, an aborted page request shouldn't leave the
    // message to be counted twice
    private async Task<bool> TryDelete(IPartnerUnmatchedQueue queue, ReceivedUnmatched received)
    {
        try
        {
            await queue.Delete(received, CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't delete unmatched-queue message {MessageId}; it will come back and be counted again",
                received.MessageId);
            return false;
        }
    }

    /// <summary>
    /// One shared-id candidate per pair of the result's songs, with the partner's ids each of the
    /// two holds. Songs merged since the lookup are followed; a pair that's now one song is skipped.
    /// </summary>
    private async Task<int> RecordPairs(UnmatchedMessage message)
    {
        var candidates = (message.Candidates ?? [])
            .Select(c => (Id: Guid.TryParse(c.SongId, out var id) ? id : Guid.Empty, c.MatchedBy))
            .Where(c => c.Id != Guid.Empty)
            .ToList();
        var current = await currentSongs([.. candidates.Select(c => c.Id).Distinct()]);
        var songs = candidates
            .Where(c => current.ContainsKey(c.Id))
            .Select(c => (Song: current[c.Id], Ids: (c.MatchedBy ?? [])
                .Select(method => UnmatchedTracks.ServiceId(method, message))
                .Where(i => i != null)
                .ToArray()))
            .ToList();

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
        var row = await Context.PartnerUnmatchedTracks.Include(t => t.Clients)
            .FirstOrDefaultAsync(t => t.TrackKey == key);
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
        var count = Math.Max(message.Count, 1);
        row.Requests += count;
        if (message.FirstSeen < row.FirstSeen)
        {
            row.FirstSeen = message.FirstSeen;
        }

        RecordClient(row, message, count);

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

        // Until an admin resolves it, the latest lookup decides whether there's anything to do: a
        // fuzzy match with no Apple Music or Spotify id has nothing to attach. A checked match
        // that now finds nothing is open again
        if (row.IsOpen)
        {
            row.Status = row.Match == "fuzzy" && !row.HasTrackId
                ? PartnerUnmatchedStatus.Found
                : PartnerUnmatchedStatus.Pending;
        }
        else if (row.Status == PartnerUnmatchedStatus.Checked && row.Match == "none")
        {
            row.Status = PartnerUnmatchedStatus.Pending;
            row.ResolvedBy = null;
            row.ResolvedAt = null;
        }

        return 1;
    }

    // The client's own lookups of the track, for its read-only lookups page
    private static void RecordClient(PartnerUnmatchedTrack row, UnmatchedMessage message, int count)
    {
        var clientId = Cut(message.ClientId, 40);
        if (clientId == null)
        {
            return;
        }

        var link = row.Clients.FirstOrDefault(c => c.ClientId == clientId);
        if (link == null)
        {
            link = new PartnerUnmatchedClient
            {
                ClientId = clientId,
                FirstSeen = message.FirstSeen,
                LastSeen = message.LastSeen,
            };
            row.Clients.Add(link);
        }

        link.Requests += count;
        if (message.FirstSeen < link.FirstSeen)
        {
            link.FirstSeen = message.FirstSeen;
        }

        if (message.LastSeen > link.LastSeen)
        {
            link.LastSeen = message.LastSeen;
        }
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
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Storage, SQL or Search down, or an SDK timeout: the messages wait for the next drain
                logger.LogWarning(ex, "Couldn't drain the partner unmatched queue; will retry in {Interval}", Interval);
            }
        }
    }
}
