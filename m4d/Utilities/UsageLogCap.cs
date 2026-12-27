using System.Net;
using System.Net.Sockets;

using Microsoft.Extensions.Caching.Memory;

namespace m4d.Utilities;

/// <summary>
/// Caps how many usage events the batch endpoint stores per <c>UsageId</c> and per client
/// address in a UTC day. Past either cap the events are dropped (the endpoint still answers 202,
/// so the client learns nothing), and one Warning is logged for that id or address that day.
///
/// The defaults come from the classification of the full history
/// (architecture/observability/usage-tracking.md, "Classification, 2026-12-26"): 500 events a day per id would have
/// dropped only four scrapers in browser user agents, and the busiest real address sent at most
/// about 230 events a day. An IPv6 client is counted by its /64, which is one household or
/// device, so rotating addresses inside it doesn't reset the count.
///
/// An event is counted against both caps only when both admit it, and the address is checked
/// first, so an address over its cap creates no id counters: the UsageId is client-supplied, and
/// a client could otherwise add a counter per invented id. The id is counted as it will be
/// stored (clipped to <see cref="UsageLog.UsageIdLength"/>), so varying the part past that length
/// doesn't escape the cap.
///
/// The counters live in this class's own <see cref="MemoryCache"/>, limited to
/// <see cref="MaxCounters"/> entries; past that, new counters aren't kept and their events are
/// admitted (the cap fails open rather than grow memory). They reset on a restart and are per
/// instance, which is fine for a cap meant to stop runaway clients, not to count exactly; two
/// requests racing at the limit can let one or two events past it. The caps are read from
/// configuration on each call, so App Configuration changes apply without a restart. Zero or less
/// turns a cap off.
/// </summary>
public sealed class UsageLogCap(IConfiguration configuration, TimeProvider time, ILogger<UsageLogCap> logger)
    : IDisposable
{
    public const string IdLimitKey = "UsageTracking:MaxEventsPerIdPerDay";
    public const string AddressLimitKey = "UsageTracking:MaxEventsPerIpPerDay";
    public const int DefaultIdLimit = 500;
    public const int DefaultAddressLimit = 2000;

    /// <summary>The most counters kept at once: a few tens of MB at most.</summary>
    public const int MaxCounters = 200_000;

    private readonly MemoryCache _counters = new(new MemoryCacheOptions { SizeLimit = MaxCounters });

    private sealed class Counter
    {
        public int Count;
        public int Warned;
    }

    /// <summary>
    /// Returns true, and counts the event, when one event for <paramref name="usageId"/> from
    /// <paramref name="client"/> is within both caps. A refused event isn't counted against
    /// either cap.
    /// </summary>
    public bool TryAdmit(string usageId, IPAddress client)
    {
        var now = time.GetUtcNow();
        var day = now.UtcDateTime.Date;
        // Relative to now, so the cache's own clock (not the TimeProvider) can't misjudge it
        var lifetime = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero) - now;

        Counter address = null;
        var addressLimit = configuration.GetValue(AddressLimitKey, DefaultAddressLimit);
        var addressKey = AddressKey(client);
        if (addressLimit > 0 && addressKey != null)
        {
            address = Get($"usage-cap:ip:{day:yyyyMMdd}:{addressKey}", lifetime);
            if (IsFull(address, addressLimit, "client", Anonymize(addressKey)))
            {
                return false;
            }
        }

        Counter id = null;
        var idLimit = configuration.GetValue(IdLimitKey, DefaultIdLimit);
        var idKey = IdKey(usageId);
        if (idLimit > 0 && idKey != null)
        {
            id = Get($"usage-cap:id:{day:yyyyMMdd}:{idKey}", lifetime);
            if (IsFull(id, idLimit, "UsageId", idKey))
            {
                return false;
            }
        }

        if (address != null)
        {
            Interlocked.Increment(ref address.Count);
        }

        if (id != null)
        {
            Interlocked.Increment(ref id.Count);
        }

        return true;
    }

    /// <summary>
    /// The id as the stored row will have it (clipped to <see cref="UsageLog.UsageIdLength"/>), or
    /// null for a blank one, which the endpoint drops anyway.
    /// </summary>
    public static string IdKey(string usageId)
    {
        return string.IsNullOrWhiteSpace(usageId)
            ? null
            : usageId.Length <= UsageLog.UsageIdLength ? usageId : usageId[..UsageLog.UsageIdLength];
    }

    /// <summary>
    /// The address a client is counted by: an IPv4 address as it is (an IPv4-mapped IPv6 one as
    /// IPv4), an IPv6 address by its /64 prefix. Null when there is no address.
    /// </summary>
    public static string AddressKey(IPAddress client)
    {
        if (client == null)
        {
            return null;
        }

        if (client.IsIPv4MappedToIPv6)
        {
            client = client.MapToIPv4();
        }

        if (client.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return client.ToString();
        }

        var bytes = client.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    /// <summary>How many counters are kept now (for tests).</summary>
    internal int CounterCount => _counters.Count;

    public void Dispose()
    {
        _counters.Dispose();
    }

    private Counter Get(string key, TimeSpan lifetime)
    {
        return _counters.GetOrCreate(key, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = lifetime > TimeSpan.Zero ? lifetime : TimeSpan.FromMinutes(1);
            entry.Size = 1;
            return new Counter();
        })!;
    }

    private bool IsFull(Counter counter, int limit, string kind, string subject)
    {
        if (Volatile.Read(ref counter.Count) < limit)
        {
            return false;
        }

        if (Interlocked.Exchange(ref counter.Warned, 1) == 0)
        {
            logger.LogWarning(
                "Usage log cap: {Kind} {Subject} reached {Limit} events today; dropping its events until 00:00 UTC",
                kind, subject, limit);
        }

        return true;
    }

    // The same detail RateLimitingMiddleware logs: an IPv4 address without its last octet, an
    // IPv6 one as its /64.
    private static string Anonymize(string address)
    {
        if (address.EndsWith("/64", StringComparison.Ordinal))
        {
            return address;
        }

        var lastDot = address.LastIndexOf('.');
        return lastDot > 0 ? string.Concat(address.AsSpan(0, lastDot), ".xxx") : address;
    }
}
