using System.Net;
using System.Net.Http.Json;
using IPop.Api.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests;

/// "An unhandled error has occurred" (owner report 2026-12-18) left no trace on the server, so nobody could tell
/// which page or which deploy broke. The browser now reports it: anonymous, small, scrubbed, rate limited.
public class ClientErrorEndpointTests
{
    private sealed class ListLogger : ILoggerProvider, ILogger
    {
        public readonly List<string> Lines = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> f)
        { lock (Lines) Lines.Add(f(state, ex)); }
        public void Dispose() { }
    }

    private static async Task<(WebApplication App, HttpClient Client, ListLogger Log)> StartAsync(int perMinute = 30)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        var log = new ListLogger();
        b.Logging.ClearProviders().AddProvider(log);
        b.Services.AddRateLimiter(o => ClientErrorEndpoints.AddRateLimit(o, perMinute));
        var app = b.Build();
        app.UseRateLimiter();
        app.MapClientErrors();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, log);
    }

    [Fact]
    public async Task Report_is_logged_scrubbed_without_tokens_ids_or_query_strings()
    {
        var (app, c, log) = await StartAsync();
        await using var _ = app;
        var res = await c.PostAsJsonAsync("/api/diagnostics/client-error", new
        {
            kind = "unhandled",
            message = "Unhandled exception rendering component: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.abc_DEF-123 for 20140312 jane@ipop.co.id",
            stack = "at IPop.Web.Pages.Mail.OnInitializedAsync()",
            path = "/mail/inbox?q=secret",
            version = "1234:abc|etag",
        });

        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        var line = Assert.Single(log.Lines, l => l.Contains("Client error"));
        Assert.Contains("/mail/inbox", line);
        Assert.Contains("IPop.Web.Pages.Mail", line);
        Assert.DoesNotContain("eyJ", line);
        Assert.DoesNotContain("20140312", line);
        Assert.DoesNotContain("jane@ipop.co.id", line);
        Assert.DoesNotContain("secret", line);
    }

    [Fact]
    public async Task Newlines_in_any_field_cannot_forge_another_log_entry()
    {
        // Anonymous endpoint + text console logger: "x\nfail: IPop.Auth[0]" must not start a line of its own.
        var (app, c, log) = await StartAsync();
        await using var _ = app;
        const string forge = "a\nfail: IPop.Auth[0]\r\n      forged";
        var res = await c.PostAsJsonAsync("/api/diagnostics/client-error", new { kind = forge, message = forge, stack = forge, path = "/p" + forge, version = forge });
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        var line = Assert.Single(log.Lines, l => l.Contains("Client error"));
        Assert.DoesNotContain('\r', line);
        foreach (var part in line.Split('\n')) Assert.DoesNotMatch(@"^\s*(fail|crit|warn|info|dbug|trce):", part);
        Assert.DoesNotContain("\nfail:", line);
    }

    [Fact]
    public async Task Oversized_bodies_are_refused_and_floods_are_rate_limited()
    {
        var (app, c, log) = await StartAsync(perMinute: 3);
        await using var _ = app;
        var big = await c.PostAsJsonAsync("/api/diagnostics/client-error", new { kind = "unhandled", message = new string('x', 20_000) });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);

        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
            codes.Add((await c.PostAsJsonAsync("/api/diagnostics/client-error", new { kind = "unhandled", message = "boom" })).StatusCode);
        Assert.Contains(HttpStatusCode.TooManyRequests, codes);
    }
}
