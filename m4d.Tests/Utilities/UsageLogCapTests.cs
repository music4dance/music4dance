using System.Net;

using m4d.Utilities;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace m4d.Tests.Utilities;

[TestClass]
public class UsageLogCapTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly IPAddress Address = IPAddress.Parse("203.0.113.7");

    private static (UsageLogCap cap, FakeTimeProvider time) Create(int idLimit, int addressLimit)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [UsageLogCap.IdLimitKey] = idLimit.ToString(),
                [UsageLogCap.AddressLimitKey] = addressLimit.ToString(),
            })
            .Build();
        var time = new FakeTimeProvider(Noon);
        var cap = new UsageLogCap(new MemoryCache(new MemoryCacheOptions()), configuration, time,
            NullLogger<UsageLogCap>.Instance);
        return (cap, time);
    }

    private static int Admitted(UsageLogCap cap, string usageId, IPAddress client, int events)
    {
        return Enumerable.Range(0, events).Count(_ => cap.TryAdmit(usageId, client));
    }

    [TestMethod]
    public void TryAdmit_StopsAnIdAtItsDailyCap()
    {
        var (cap, _) = Create(idLimit: 3, addressLimit: 100);

        Assert.AreEqual(3, Admitted(cap, "a", Address, 5));
        Assert.AreEqual(3, Admitted(cap, "b", Address, 5), "another id has its own count");
    }

    [TestMethod]
    public void TryAdmit_StopsAnAddressAtItsDailyCap()
    {
        var (cap, _) = Create(idLimit: 100, addressLimit: 4);

        Assert.AreEqual(3, Admitted(cap, "a", Address, 3));
        Assert.AreEqual(1, Admitted(cap, "b", Address, 3), "the address's count is shared by its ids");
        Assert.AreEqual(2, Admitted(cap, "c", IPAddress.Parse("203.0.113.8"), 2));
    }

    [TestMethod]
    public void TryAdmit_EventsOverTheIdCapDontUseTheAddressAllowance()
    {
        var (cap, _) = Create(idLimit: 2, addressLimit: 4);

        Assert.AreEqual(2, Admitted(cap, "a", Address, 10));
        Assert.AreEqual(2, Admitted(cap, "b", Address, 2));
    }

    [TestMethod]
    public void TryAdmit_StartsAgainTheNextUtcDay()
    {
        var (cap, time) = Create(idLimit: 2, addressLimit: 100);
        Assert.AreEqual(2, Admitted(cap, "a", Address, 3));

        time.Advance(TimeSpan.FromHours(11.9));
        Assert.AreEqual(0, Admitted(cap, "a", Address, 1), "still the same UTC day");

        time.Advance(TimeSpan.FromHours(0.2));
        Assert.AreEqual(2, Admitted(cap, "a", Address, 3));
    }

    [TestMethod]
    public void TryAdmit_ZeroTurnsACapOff()
    {
        var (cap, _) = Create(idLimit: 0, addressLimit: 0);

        Assert.AreEqual(50, Admitted(cap, "a", Address, 50));
    }

    [TestMethod]
    public void TryAdmit_WithoutAnAddressCapsOnlyTheId()
    {
        var (cap, _) = Create(idLimit: 2, addressLimit: 1);

        Assert.AreEqual(2, Admitted(cap, "a", null!, 3));
    }

    [TestMethod]
    public void TryAdmit_CountsAnIpv6ClientByItsSlash64()
    {
        var (cap, _) = Create(idLimit: 100, addressLimit: 3);

        Assert.AreEqual(2, Admitted(cap, "a", IPAddress.Parse("2001:db8:1:2:aaaa::1"), 2));
        Assert.AreEqual(1, Admitted(cap, "b", IPAddress.Parse("2001:db8:1:2:bbbb::9"), 3));
        Assert.AreEqual(3, Admitted(cap, "c", IPAddress.Parse("2001:db8:1:3::1"), 3));
    }

    [TestMethod]
    public void AddressKey_NormalizesTheAddress()
    {
        Assert.AreEqual("203.0.113.7", UsageLogCap.AddressKey(Address));
        Assert.AreEqual("203.0.113.7", UsageLogCap.AddressKey(Address.MapToIPv6()));
        Assert.AreEqual("2001:db8:1:2::/64",
            UsageLogCap.AddressKey(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:dddd")));
        Assert.IsNull(UsageLogCap.AddressKey(null!));
    }
}
