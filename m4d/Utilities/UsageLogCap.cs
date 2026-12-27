using System.Net;
using System.Net.Sockets;

using Microsoft.Extensions.Caching.Memory;

namespace m4d.Utilities;

/// <summary>
/// Caps how many usage events the batch endpoint stores per <c>UsageId</c> and per client
/// address in a UTC day. Past either cap the events are dropped (the endpoint still answers 202,
/// so the client learns nothing), and one Warning is logged for that id or address that day.
///
/// The defaults come from the C2 classification of the full history
/// (architecture/plans/usage-log-scaling.md, C2 results): 500 events a day per id would have
/// dropped only four scrapers in browser user agents, and the busiest real address sent at most
/// about 230 events a day. An IPv6 client is counted by its /64, which is one household or
/// device, so rotating addresses inside it doesn't reset the count.
///
/// Counters live in <see cref="IMemoryCache"/>, so they reset on a restart and are per
/// instance; that's fine for a cap meant to stop runaway clients, not to count exactly. The caps
/// are read from configuration on each call, so App Configuration changes apply without a
/// restart. Zero or less turns a cap off.
/// </summary>
public sealed class UsageLogCap(
    IMemoryCache cache, IConfiguration configuration, TimeProvider time, ILogger<UsageLogCap> logger)
{
    public const string IdLimitKey = "UsageTracking:MaxEventsPerIdPerDay";
    public const string AddressLimitKey = "UsageTracking:MaxEventsPerIpPerDay";
    public const int DefaultIdLimit = 500;
    public const int DefaultAddressLimit = 2000;

    private sealed class Counter
    {
        public int Count;
    }

    /// <summary>
    /// Counts one event for <paramref name="usageId"/> from <paramref name="client"/> and returns
    /// true when it is within both caps. An event over the id's cap isn't counted against the
    /// address, so one runaway tab doesn't use up a shared address's allowance.
    /// </summary>
    public bool TryAdmit(string usageId, IPAddress client)
    {
        var now = time.GetUtcNow();
        var day = now.UtcDateTime.Date;
        var expires = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero);

        var idLimit = configuration.GetValue(IdLimitKey, DefaultIdLimit);
        if (idLimit > 0 && !string.IsNullOrEmpty(usageId)
            && !Take($"usage-cap:id:{day:yyyyMMdd}:{usageId}", idLimit, expires,
                "UsageId", usageId))
        {
            return false;
        }

        var addressLimit = configuration.GetValue(AddressLimitKey, DefaultAddressLimit);
        var address = AddressKey(client);
        return addressLimit <= 0 || address == null
            || Take($"usage-cap:ip:{day:yyyyMMdd}:{address}", addressLimit, expires,
                "client", Anonymize(address));
    }

    private bool Take(string key, int limit, DateTimeOffset expires, string kind, string subject)
    {
        var counter = cache.GetOrCreate(key, entry =>
        {
            entry.AbsoluteExpiration = expires;
            return new Counter();
        })!;
        var count = Interlocked.Increment(ref counter.Count);
        if (count == limit + 1)
        {
            logger.LogWarning(
                "Usage log cap: {Kind} {Subject} passed {Limit} events today; dropping its events until 00:00 UTC",
                kind, subject, limit);
        }

        return count <= limit;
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
