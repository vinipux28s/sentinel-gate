using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Limiter.Core;
using Microsoft.AspNetCore.Http.Features;

namespace Limiter.Proxy;

internal static class ForwardingHeaders
{
    internal static void SetDecision(HttpResponse response, RateLimitDecision decision)
    {
        response.Headers["X-RateLimit-Limit"] = decision.Limit.ToString(CultureInfo.InvariantCulture);
        response.Headers["X-RateLimit-Remaining"] = decision.Remaining.ToString(CultureInfo.InvariantCulture);
        response.Headers["X-RateLimit-Reset"] = Seconds(decision.ResetAfterMs);
    }

    internal static string Seconds(long milliseconds) =>
        ((milliseconds + 999) / 1000).ToString(CultureInfo.InvariantCulture);

    internal static void CopyRequest(HttpContext context, HttpRequestMessage outbound, IPAddress client, string scheme)
    {
        HttpRequest request = context.Request;
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true ||
            request.ContentLength > 0)
            outbound.Content = new StreamContent(request.Body);
        else if (request.ContentLength == 0 || request.ContentType != null)
            outbound.Content = new ByteArrayContent([]);

        var excluded = ConnectionTokens(request.Headers.Connection);
        foreach (var header in request.Headers)
        {
            string name = header.Key;
            if (Skip(name, excluded) || name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase)) continue;
            if (!outbound.Headers.TryAddWithoutValidation(name, header.Value.ToArray()))
                outbound.Content?.Headers.TryAddWithoutValidation(name, header.Value.ToArray());
        }
        outbound.Headers.TryAddWithoutValidation("X-Forwarded-For", client.ToString());
        outbound.Headers.TryAddWithoutValidation("X-Forwarded-Proto", scheme);
    }

    internal static void CopyResponse(HttpResponse response, HttpResponseMessage upstream)
    {
        response.StatusCode = (int)upstream.StatusCode;
        var excluded = ConnectionTokens(upstream.Headers.Connection);
        Copy(upstream.Headers, response.Headers, excluded);
        Copy(upstream.Content.Headers, response.Headers, excluded);
        if (upstream.StatusCode == HttpStatusCode.TooManyRequests)
            NormalizeRetryAfter(response.Headers, upstream.Headers);
    }

    private static void NormalizeRetryAfter(IHeaderDictionary headers, HttpResponseHeaders upstream)
    {
        string value = headers.RetryAfter.ToString();
        if (ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return;

        long seconds = 1;
        if (RetryConditionHeaderValue.TryParse(value, out var retry) && retry.Date is { } retryAt)
        {
            // Interpret both HTTP dates against the same origin clock when possible.
            var originTime = upstream.Date ?? TimeProvider.System.GetUtcNow();
            seconds = Math.Max(0L, (long)Math.Ceiling((retryAt - originTime).TotalSeconds));
        }
        headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
    }

    private static void Copy(HttpHeaders source, IHeaderDictionary target, HashSet<string>? excluded)
    {
        foreach (var header in source.NonValidated)
        {
            if (Skip(header.Key, excluded) || header.Key.Equals("Server", StringComparison.OrdinalIgnoreCase))
                continue;
            target[header.Key] = header.Value.ToArray();
        }
    }

    // RFC 9110 section 7.6.1 also removes arbitrary fields named by Connection.
    private static bool Skip(string name, HashSet<string>? excluded) =>
        HopByHop.Contains(name) || excluded?.Contains(name) == true ||
        name.StartsWith("X-RateLimit-", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("X-Circuit-State", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade"
    };

    private static HashSet<string>? ConnectionTokens(IEnumerable<string?> fields)
    {
        HashSet<string>? names = null;
        foreach (var field in fields)
        {
            if (field == null) continue;
            foreach (var token in field.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                (names ??= new(StringComparer.OrdinalIgnoreCase)).Add(token);
        }
        return names;
    }
}
