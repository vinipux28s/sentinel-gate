using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Limiter.Core;
using Microsoft.Extensions.Primitives;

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

    internal static void CopyRequest(
        HttpContext context,
        HttpRequestMessage outbound,
        HttpContent? bodyContent,
        IPAddress client,
        string scheme,
        string forwardedHost)
    {
        HttpRequest request = context.Request;
        if (bodyContent is not null)
            outbound.Content = bodyContent;
        else if (!IsBodylessMethod(request.Method) && (request.ContentLength == 0 || request.ContentType != null))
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

            StringValues value = header.Value;
            int count = value.Count;
            if (count == 1)
            {
                string? single = value[0];
                if (!outbound.Headers.TryAddWithoutValidation(name, single))
                    outbound.Content?.Headers.TryAddWithoutValidation(name, single);
            }
            else if (count > 1)
            {
                string?[] values = value.ToArray();
                if (!outbound.Headers.TryAddWithoutValidation(name, values))
                    outbound.Content?.Headers.TryAddWithoutValidation(name, values);
            }
        }
        outbound.Headers.TryAddWithoutValidation("X-Forwarded-For", client.ToString());
        outbound.Headers.TryAddWithoutValidation("X-Forwarded-Proto", scheme);
        if (forwardedHost.Length > 0)
            outbound.Headers.TryAddWithoutValidation("X-Forwarded-Host", forwardedHost);
    }

    internal static void CopyResponse(HttpResponse response, HttpResponseMessage upstream, TimeProvider clock)
    {
        response.StatusCode = (int)upstream.StatusCode;
        HashSet<string>? excluded = upstream.Headers.NonValidated.TryGetValues("Connection", out var connection)
            ? ConnectionTokens(connection)
            : null;
        Copy(upstream.Headers, response.Headers, excluded);
        Copy(upstream.Content.Headers, response.Headers, excluded);
        if (upstream.StatusCode == HttpStatusCode.TooManyRequests)
            NormalizeRetryAfter(response.Headers, upstream.Headers, clock);
    }

    private static bool IsBodylessMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) ||
        HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method);

    private static void NormalizeRetryAfter(IHeaderDictionary headers, HttpResponseHeaders upstream, TimeProvider clock)
    {
        string value = headers.RetryAfter.ToString();
        if (ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return;

        long seconds = 1;
        if (RetryConditionHeaderValue.TryParse(value, out var retry) && retry.Date is { } retryAt)
        {
            // Interpret both HTTP dates against the same origin clock when possible.
            var originTime = upstream.Date ?? clock.GetUtcNow();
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
            HeaderStringValues values = header.Value;
            int count = values.Count;
            if (count == 1)
            {
                foreach (string single in values)
                {
                    target[header.Key] = single;
                    break;
                }
            }
            else if (count > 1)
            {
                var array = new string[count];
                int i = 0;
                foreach (string item in values) array[i++] = item;
                target[header.Key] = new StringValues(array);
            }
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

    private static HashSet<string>? ConnectionTokens(StringValues fields)
    {
        HashSet<string>? names = null;
        int count = fields.Count;
        for (int i = 0; i < count; i++)
            AddTokens(ref names, fields[i]);
        return names;
    }

    private static HashSet<string>? ConnectionTokens(HeaderStringValues fields)
    {
        HashSet<string>? names = null;
        foreach (string field in fields)
            AddTokens(ref names, field);
        return names;
    }

    private static void AddTokens(ref HashSet<string>? names, string? field)
    {
        if (string.IsNullOrEmpty(field)) return;
        ReadOnlySpan<char> span = field.AsSpan();
        while (true)
        {
            int comma = span.IndexOf(',');
            ReadOnlySpan<char> token = (comma < 0 ? span : span[..comma]).Trim();
            if (!token.IsEmpty && !HopByHop.GetAlternateLookup<ReadOnlySpan<char>>().Contains(token))
                (names ??= new(StringComparer.OrdinalIgnoreCase)).Add(token.ToString());
            if (comma < 0) break;
            span = span[(comma + 1)..];
        }
    }
}
