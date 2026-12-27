using System.Net;

using m4d.Utilities;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace m4d.Tests.Utilities;

[TestClass]
public class UsageLogCapTests
{
    // Far from the real date on purpose: the counters' expiry must not depend on the cache's own
    // clock agreeing with the TimeProvider.
    private static readonly DateTimeOffset Noon = new(2020, 6, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly IPAddress Address = IPAddress.Parse("203.0.113.7");
    private static readonly IPAddress OtherAddress = IPAddress.Parse("198.51.100.4");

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
        return (new UsageLogCap(configuration, time, NullLogger<UsageLogCap>.Instance), time);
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
        Assert.AreEqual(2, Admitted(cap, "c", OtherAddress, 2));
    }

    [TestMethod]
    public void TryAdmit_EventsOverTheIdCapDontUseTheAddressAllowance()
    {
        var (cap, _) = Create(idLimit: 2, addressLimit: 4);

        Assert.AreEqual(2, Admitted(cap, "a", Address, 10));
        Assert.AreEqual(2, Admitted(cap, "b", Address, 2));
    }

    [TestMethod]
    public void TryAdmit_EventsOverTheAddressCapDontUseTheIdAllowance()
    {
        var (cap, _) = Create(idLimit: 3, addressLimit: 2);

        Assert.AreEqual(2, Admitted(cap, "a", Address, 10));
        Assert.AreEqual(1, Admitted(cap, "a", OtherAddress, 10), "only the 2 admitted events count against the id");
    }

    [TestMethod]
    public void TryAdmit_AnAddressOverItsCapCreatesNoIdCounters()
    {
        var (cap, _) = Create(idLimit: 100, addressLimit: 1);
        Assert.IsTrue(cap.TryAdmit("first", Address));
        var counters = cap.CounterCount;

        for (var i = 0; i < 50; i++)
        {
            Assert.IsFalse(cap.TryAdmit(Guid.NewGuid().ToString(), Address));
        }

        Assert.AreEqual(counters, cap.CounterCount);
    }

    [TestMethod]
    public void TryAdmit_CountsTheIdAsItWillBeStored()
    {
        var (cap, _) = Create(idLimit: 2, addressLimit: 100);
        var prefix = new string('x', m4dModels.UsageLog.UsageIdLength);

        Assert.AreEqual(2, Admitted(cap, prefix + "1", Address, 1) + Admitted(cap, prefix + "2", Address, 1)
            + Admitted(cap, prefix + "3", Address, 1), "ids that differ only past the stored length share a count");
    }

    [TestMethod]
    public void TryAdmit_ABlankIdIsCappedOnlyByItsAddress()
    {
        var (cap, _) = Create(idLimit: 1, addressLimit: 3);

        Assert.AreEqual(3, Admitted(cap, "  ", Address, 5));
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

    [TestMethod]
    public void IdKey_ClipsToTheStoredLengthAndSkipsBlanks()
    {
        Assert.AreEqual("abc", UsageLogCap.IdKey("abc"));
        Assert.AreEqual(m4dModels.UsageLog.UsageIdLength, UsageLogCap.IdKey(new string('y', 60)).Length);
        Assert.IsNull(UsageLogCap.IdKey(" "));
        Assert.IsNull(UsageLogCap.IdKey(null!));
    }
}
