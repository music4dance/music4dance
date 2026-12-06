using System.Text.Json;
using Azure.Storage.Queues;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace m4dApi;

/// <summary>The unmatched queue, behind an interface so tests can fake it.</summary>
public interface IUnmatchedSink
{
    Task Send(UnmatchedMessage message, CancellationToken cancellationToken);
}

/// <summary>
/// A Storage queue in the function's own account. Messages never expire: the web app drains them
/// when it's up, and a week's outage or a quiet admin shouldn't lose a partner's misses.
/// </summary>
public class StorageUnmatchedSink(QueueClient queue) : IUnmatchedSink
{
    private static readonly TimeSpan NeverExpires = TimeSpan.FromSeconds(-1);
    private bool _created;

    public async Task Send(UnmatchedMessage message, CancellationToken cancellationToken)
    {
        if (!_created)
        {
            _ = await queue.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            _created = true;
        }

        _ = await queue.SendMessageAsync(
            JsonSerializer.Serialize(message, JsonSerializerOptions.Web), timeToLive: NeverExpires,
            cancellationToken: cancellationToken);
    }
}

/// <summary>
/// Collects the lookups that didn't match exactly (ambiguous, none, and fuzzy with an id to
/// attach; see <see cref="UnmatchedTracks.Queues"/>) and sends one
/// message per track and client every flush, with how many times it was looked up. Nothing here
/// is on the request path: Record only touches memory, and a Storage failure keeps the tracks for
/// the next flush, like the usage meter.
/// </summary>
public class UnmatchedRecorder(IUnmatchedSink sink, ILogger<UnmatchedRecorder> logger, TimeProvider time)
{
    // Bounds memory if Storage is down for a long time or a client sends a flood of distinct
    // misses; past it new tracks are dropped (and logged once per flush) until the next flush
    public const int MaxPending = 5_000;

    private readonly Lock _gate = new();
    private Dictionary<(string Client, string Key), UnmatchedMessage> _pending = [];
    private bool _overflowLogged;

    public void Record(string clientId, ResolveRequest request, ResolveResult result)
    {
        if (!UnmatchedTracks.Queues(result.Match, request.AppleMusicId, request.SpotifyId))
        {
            return;
        }

        var now = time.GetUtcNow();
        var message = new UnmatchedMessage(
            clientId, result.Match, UnmatchedTracks.NormalizeIsrc(request.Isrc), Trim(request.AppleMusicId),
            Trim(request.SpotifyId), Trim(request.Title), Trim(request.Artist), request.DurationSeconds,
            [.. result.Candidates.Select(c => new UnmatchedCandidate(c.SongId, c.MatchedBy))], 1, now, now);
        var key = (clientId, message.Key);

        lock (_gate)
        {
            if (_pending.TryGetValue(key, out var existing))
            {
                // The latest lookup's result and candidates, with the count and first sighting
                // carried over
                _pending[key] = message with { Count = existing.Count + 1, FirstSeen = existing.FirstSeen };
                return;
            }

            if (_pending.Count >= MaxPending)
            {
                if (!_overflowLogged)
                {
                    _overflowLogged = true;
                    logger.LogWarning("Unmatched queue buffer is full ({Max} tracks); dropping new tracks until the next flush",
                        MaxPending);
                }

                return;
            }

            _pending[key] = message;
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }

    public async Task Flush(CancellationToken cancellationToken)
    {
        Dictionary<(string Client, string Key), UnmatchedMessage> batch;
        lock (_gate)
        {
            batch = _pending;
            _pending = [];
            _overflowLogged = false;
        }

        var entries = batch.ToList();
        for (var i = 0; i < entries.Count; i++)
        {
            try
            {
                await sink.Send(entries[i].Value, cancellationToken);
            }
            catch (Exception ex)
            {
                // The queue is most likely down for all of them (a role change, an outage): stop
                // at the first failure, log once, and keep this and the rest for the next flush,
                // rather than retrying and logging every track
                if (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not queue unmatched tracks; keeping {Count} for the next flush",
                        entries.Count - i);
                }

                Requeue(entries.Skip(i));
                return;
            }
        }
    }

    // Requeued tracks were already accepted, so they go back even past MaxPending: the cap only
    // limits new tracks
    private void Requeue(IEnumerable<KeyValuePair<(string Client, string Key), UnmatchedMessage>> entries)
    {
        lock (_gate)
        {
            foreach (var (key, message) in entries)
            {
                _pending[key] = _pending.TryGetValue(key, out var newer)
                    ? newer with { Count = newer.Count + message.Count, FirstSeen = message.FirstSeen }
                    : message;
            }
        }
    }

    private static string Trim(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>Sends unmatched tracks every 5 minutes, and once more on shutdown.</summary>
public class UnmatchedFlusher(UnmatchedRecorder recorder, TimeProvider time) : BackgroundService
{
    // Longer than the usage flush: nothing reads the queue in real time, and a popular miss costs
    // one message per interval per instance
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(FlushInterval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await recorder.Flush(stoppingToken);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await recorder.Flush(cancellationToken);
    }
}
