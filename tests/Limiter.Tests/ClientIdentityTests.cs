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
}
