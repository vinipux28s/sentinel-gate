using Limiter.Core;

namespace Limiter.Proxy;

public sealed record ProxySettings
{
    public string Upstream { get; init; } = "http://127.0.0.1:9000";
    public string[] TrustedProxies { get; init; } = [];
    public string[] MetricsAllowedNetworks { get; init; } = [];
    public TimeSpan MetricsCacheDuration { get; init; } = TimeSpan.FromMilliseconds(250);
    public int IPv6PrefixLength { get; init; } = 128;
    public bool FailOpen { get; init; } = true;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan FirstByteTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan StreamIdleTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan ConnectionLifetime { get; init; } = TimeSpan.FromMinutes(5);
    public int MaxConnections { get; init; } = 256;
    public long MaxRequestBodyBytes { get; init; } = 8 * 1024 * 1024;
    public RateLimitOptions Rate { get; init; } = new();
    public CircuitOptions Circuit { get; init; } = new();

    internal string ValidateOrigin()
    {
        if (!Uri.TryCreate(Upstream, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            throw new ArgumentException("Upstream must be an HTTP(S) origin with no credentials, path or query.");
        if (MaxConnections < 1 || MaxRequestBodyBytes < 0)
            throw new ArgumentException("Invalid proxy connection or request size limit.");
        if (IPv6PrefixLength is < 0 or > 128)
            throw new ArgumentOutOfRangeException(nameof(IPv6PrefixLength), "IPv6PrefixLength must be between 0 and 128.");
        if (MetricsCacheDuration < TimeSpan.Zero || MetricsCacheDuration > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(MetricsCacheDuration), "MetricsCacheDuration must be between 0 and 1 minute.");
        foreach (TimeSpan value in new[] { ConnectTimeout, FirstByteTimeout, StreamIdleTimeout, ConnectionLifetime })
            if (value < TimeSpan.FromMilliseconds(1) || value > TimeSpan.FromDays(1))
                throw new ArgumentException("Proxy timeouts must be between 1 ms and 1 day.");
        return uri.GetLeftPart(UriPartial.Authority);
    }
}
