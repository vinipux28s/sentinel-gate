using System.Net;
using System.Net.Sockets;
using Limiter.Core;
using Microsoft.Extensions.Primitives;

namespace Limiter.Proxy;

/// <summary>Walk from the socket towards the client, stopping at the first untrusted hop.</summary>
public sealed class ClientIdentity
{
    private readonly IPNetwork[] _trusted;
    private readonly int _ipv6PrefixLength;

    public ClientIdentity(IEnumerable<string> networks) : this(networks, 128) { }

    public ClientIdentity(IEnumerable<string> networks, int ipv6PrefixLength)
    {
        ArgumentNullException.ThrowIfNull(networks);
        if (ipv6PrefixLength is < 0 or > 128)
            throw new ArgumentOutOfRangeException(nameof(ipv6PrefixLength));
        _trusted = networks.Select(ParseNetwork).ToArray();
        _ipv6PrefixLength = ipv6PrefixLength;
    }

    public IPAddress Resolve(IPAddress? remote, StringValues forwarded)
    {
        var peer = Normalize(remote ?? IPAddress.None);
        return Trusted(peer) ? WalkForwarded(peer, forwarded) : peer;
    }

    internal ClientKey ResolveKey(IPAddress? remote, StringValues forwarded, out IPAddress? resolved, out bool trustedPeer)
    {
        if (_trusted.Length == 0)
        {
            trustedPeer = false;
            resolved = null;
            return ClientKey.FromAddress(remote ?? IPAddress.None, _ipv6PrefixLength);
        }

        IPAddress peer = Normalize(remote ?? IPAddress.None);
        trustedPeer = Trusted(peer);
        resolved = trustedPeer ? WalkForwarded(peer, forwarded) : peer;
        return ClientKey.FromAddress(resolved, _ipv6PrefixLength);
    }

    private IPAddress WalkForwarded(IPAddress peer, StringValues forwarded)
    {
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

    internal string Scheme(HttpContext context, bool? peerTrusted = null)
    {
        bool trusted = peerTrusted ?? (context.Connection.RemoteIpAddress is { } remote && Trusted(Normalize(remote)));
        if (trusted)
        {
            StringValues forwarded = context.Request.Headers["X-Forwarded-Proto"];
            for (int i = forwarded.Count - 1; i >= 0; i--)
            {
                ReadOnlySpan<char> value = forwarded[i].AsSpan();
                while (true)
                {
                    int comma = value.LastIndexOf(',');
                    ReadOnlySpan<char> proto = value[(comma + 1)..].Trim();
                    if (!proto.IsEmpty)
                    {
                        if (proto.Equals("https", StringComparison.OrdinalIgnoreCase)) return "https";
                        if (proto.Equals("http", StringComparison.OrdinalIgnoreCase)) return "http";
                        return context.Request.Scheme;
                    }
                    if (comma < 0) break;
                    value = value[..comma];
                }
            }
        }
        return context.Request.Scheme;
    }

    internal static string ForwardedHost(HttpRequest request, bool peerTrusted)
    {
        if (peerTrusted)
        {
            StringValues forwarded = request.Headers["X-Forwarded-Host"];
            int count = forwarded.Count;
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<char> span = forwarded[i].AsSpan();
                while (true)
                {
                    int comma = span.IndexOf(',');
                    ReadOnlySpan<char> token = (comma < 0 ? span : span[..comma]).Trim();
                    if (!token.IsEmpty)
                        return ValidHostToken(token) ? token.ToString() : SanitizeHost(request.Headers.Host);
                    if (comma < 0) break;
                    span = span[(comma + 1)..];
                }
            }
        }
        return SanitizeHost(request.Headers.Host);
    }

    private static string SanitizeHost(StringValues hostHeader)
    {
        if (hostHeader.Count == 0) return string.Empty;
        string? raw = hostHeader[0];
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        ReadOnlySpan<char> trimmed = raw.AsSpan().Trim();
        if (trimmed.IsEmpty || !ValidHostToken(trimmed)) return string.Empty;
        return trimmed.Length == raw.Length ? raw : trimmed.ToString();
    }

    private static bool ValidHostToken(ReadOnlySpan<char> token)
    {
        foreach (char c in token)
            if (c <= ' ' || c == '\x7f' || c == ',') return false;
        return true;
    }

    private bool Trusted(IPAddress address)
    {
        foreach (var network in _trusted)
            if (network.Contains(address)) return true;
        return false;
    }

    internal static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    internal static IPNetwork[] ParseNetworks(IEnumerable<string> networks)
    {
        ArgumentNullException.ThrowIfNull(networks);
        return networks.Select(ParseNetwork).ToArray();
    }

    internal static bool IsPeerAllowed(IPNetwork[] allowedNetworks, IPAddress? remote)
    {
        if (allowedNetworks.Length == 0) return true;
        if (remote is null) return false;
        IPAddress peer = Normalize(remote);
        foreach (var network in allowedNetworks)
            if (network.Contains(peer)) return true;
        return false;
    }

    internal static IPNetwork ParseNetwork(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Contains('/'))
        {
            IPNetwork parsed = IPNetwork.Parse(text);
            if (parsed.BaseAddress.IsIPv4MappedToIPv6 && parsed.PrefixLength >= 96)
                return new(parsed.BaseAddress.MapToIPv4(), parsed.PrefixLength - 96);
            return parsed;
        }
        IPAddress address = Normalize(IPAddress.Parse(text));
        return new(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
    }
}
