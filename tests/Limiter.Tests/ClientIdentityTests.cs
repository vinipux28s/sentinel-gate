using System.Net;
using Limiter.Proxy;

namespace Limiter.Tests;

public sealed class ClientIdentityTests
{
    private readonly ClientIdentity _identity = new(["10.2.0.0/16", "2001:db8:2::/48", "192.0.2.11"]);

    [Theory]
    [InlineData("10.3.0.9", "203.0.113.1", "10.3.0.9")]
    [InlineData("10.2.0.9", "203.0.113.1, 198.51.100.8, 10.2.0.21", "198.51.100.8")]
    [InlineData("::ffff:10.2.0.9", "203.0.113.1, 198.51.100.8:1234", "198.51.100.8")]
    [InlineData("2001:db8:2::abcd", "203.0.113.1, [2001:db8:3::123]:80", "2001:db8:3::123")]
    [InlineData("192.0.2.11", "203.0.113.1, garbage, 10.2.0.21", "192.0.2.11")]
    [InlineData("10.2.0.1", "203.0.113.1,, 10.2.0.21", "10.2.0.1")]
    [InlineData("10.2.0.1", "", "10.2.0.1")]
    public void FollowsOnlyTrustedHops(string peer, string chain, string expected) =>
        Assert.Equal(IPAddress.Parse(expected), _identity.Resolve(IPAddress.Parse(peer), chain));

    [Fact]
    public void RepeatedForwardedFieldsAreProcessedRightToLeft() =>
        Assert.Equal(IPAddress.Parse("198.51.100.8"), _identity.Resolve(IPAddress.Parse("10.2.0.1"),
            new[] { "203.0.113.1", "198.51.100.8, 10.2.0.21" }));

    [Fact]
    public void InvalidTrustedRangesFailAtStartup() =>
        Assert.Throws<FormatException>(() => new ClientIdentity(["192.0.2.0/88"]));

    [Fact]
    public void InvalidIpv6PrefixLengthFailsAtStartup()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClientIdentity([], -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClientIdentity([], 129));
    }

    [Fact]
    public void PeerAllowListMatchesIpv4Ipv6AndIpv4MappedCidrsAndRejectsNull()
    {
        var allowList = ClientIdentity.ParseNetworks(["127.0.0.1", "10.20.0.0/16", "::1", "2001:db8:abcd::/48", "::ffff:192.0.2.0/120"]);

        Assert.True(ClientIdentity.IsPeerAllowed(allowList, IPAddress.Parse("127.0.0.1")));
        Assert.True(ClientIdentity.IsPeerAllowed(allowList, IPAddress.Parse("::ffff:127.0.0.1")));
        Assert.True(ClientIdentity.IsPeerAllowed(allowList, IPAddress.Parse("10.20.5.9")));
        Assert.True(ClientIdentity.IsPeerAllowed(allowList, IPAddress.Parse("::1")));
        Assert.True(ClientIdentity.IsPeerAllowed(allowList, IPAddress.Parse("2001:db8:abcd::42")));
        Assert.True(ClientIdentity.IsPeerAllowed(allowList, IPAddress.Parse("192.0.2.55")));

        Assert.False(ClientIdentity.IsPeerAllowed(allowList, IPAddress.Parse("127.0.0.2")));
        Assert.False(ClientIdentity.IsPeerAllowed(allowList, IPAddress.Parse("10.21.0.1")));
        Assert.False(ClientIdentity.IsPeerAllowed(allowList, IPAddress.Parse("2001:db8:ffff::1")));
        Assert.False(ClientIdentity.IsPeerAllowed(allowList, null));

        Assert.True(ClientIdentity.IsPeerAllowed([], null));
        Assert.True(ClientIdentity.IsPeerAllowed([], IPAddress.Parse("198.51.100.1")));
    }
}
