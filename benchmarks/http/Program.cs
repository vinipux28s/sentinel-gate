using Limiter.Core;

var app = WebApplication.CreateBuilder(args).Build();
app.MapGet("/", () => Results.Text("ok"));
var limiter = new RateLimiter(new() { Limit = 65535, Period = TimeSpan.FromMilliseconds(1) });
app.MapGet("/limited", (HttpContext context) =>
    limiter.TryAcquire(ClientKey.FromAddress(context.Connection.RemoteIpAddress!)).IsAllowed
        ? Results.Text("ok") : Results.StatusCode(429));
app.Run();
