using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Primitives;

namespace Limiter.Proxy;

/// <summary>Walk from the socket towards the client, stopping at the first untrusted hop.</summary>
public sealed class ClientIdentity
{
    private readonly IPNetwork[] _trusted;

    public ClientIdentity(IEnumerable<string> networks) =>
        _trusted = networks.Select(ParseNetwork).ToArray();

    public IPAddress Resolve(IPAddress? remote, StringValues forwarded)
    {
        var peer = Normalize(remote ?? IPAddress.None);
        if (!Trusted(peer)) return peer;
        IPAddress current = peer;
        int hops = 0;
        for (int i = forwarded.Count - 1; i >= 0; i--)
        {
            ReadOnlySpan<char> value = forwarded[i].AsSpan();
            while (true)
            {
                int comma = value.LastIndexOf(',');
                var raw = value[(comma + 1)..].Trim();
                if (++hops > 32 || raw.IsEmpty || raw.Contains('%')) return peer;
                if (!IPAddress.TryParse(raw, out var address))
                {
                    if (!IPEndPoint.TryParse(raw, out var endpoint)) return peer;
                    address = endpoint.Address;
                }
                current = Normalize(address);
                if (!Trusted(current)) return current;
                if (comma < 0) break;
                value = value[..comma];
            }
        }
        return current;
    }

    internal string Scheme(HttpContext context)
    {
        if (context.Connection.RemoteIpAddress is { } remote && Trusted(Normalize(remote)))
        {
            string? proto = context.Request.Headers["X-Forwarded-Proto"].LastOrDefault();
            if (proto is "http" or "https") return proto;
        }
        return context.Request.Scheme;
    }

    private bool Trusted(IPAddress address)
    {
        foreach (var network in _trusted)
            if (network.Contains(address)) return true;
        return false;
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IPNetwork ParseNetwork(string text)
    {
        if (text.Contains('/')) return IPNetwork.Parse(text);
        IPAddress address = Normalize(IPAddress.Parse(text));
        return new(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
    }
}
