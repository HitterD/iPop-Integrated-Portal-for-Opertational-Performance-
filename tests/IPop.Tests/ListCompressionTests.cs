using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using IPop.Api.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests;

/// Only list reads marked CompressList() are compressed; anything that can hold a token stays as it is (B105).
public class ListCompressionTests
{
    private static readonly string[] People = Enumerable.Range(0, 500).Select(i => $"Person {i}, Department {i % 7}").ToArray();

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync()
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddListCompression();
        var app = b.Build();
        app.UseListCompression();
        app.MapGet("/list", () => Results.Ok(People)).CompressList();
        app.MapGet("/api/auth/refresh", () => Results.Ok(People));
        await app.StartAsync();
        return (app, new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? accept)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (accept is not null) req.Headers.TryAddWithoutValidation("Accept-Encoding", accept);
        return await client.SendAsync(req);
    }

    [Fact]
    public async Task A_marked_list_is_gzipped_and_reads_the_same()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;
        var plain = await GetAsync(client, "/list", null);
        Assert.Empty(plain.Content.Headers.ContentEncoding);   // a client that cannot unpack it gets plain JSON
        var zipped = await GetAsync(client, "/list", "gzip, deflate, br");
        Assert.Equal(["gzip"], zipped.Content.Headers.ContentEncoding);
        Assert.Contains("Accept-Encoding", zipped.Headers.Vary);
        var bytes = await zipped.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length * 3 < (await plain.Content.ReadAsByteArrayAsync()).Length);
        using var unzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        Assert.Equal(People, await System.Text.Json.JsonSerializer.DeserializeAsync<string[]>(unzip));
    }

    [Fact]
    public async Task An_unmarked_endpoint_is_never_compressed()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;
        var res = await GetAsync(client, "/api/auth/refresh", "gzip, deflate, br");
        Assert.Empty(res.Content.Headers.ContentEncoding);
        Assert.Equal(People, await res.Content.ReadFromJsonAsync<string[]>());
    }

    /// Adding a route here means: its answer can never hold a token or a meeting passcode (see ListCompression).
    [Fact]
    public void Only_these_reads_are_marked()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        var marked = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "IPop.Api"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Select(File.ReadAllText)
            .SelectMany(s => Regex.Matches(s, @"\.CompressList\(\)").Select(m =>
                Regex.Matches(s[..m.Index], @"\.Map(\w+)\(""([^""]*)""").Last()))
            .Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}").Order(StringComparer.Ordinal);
        Assert.Equal(["Get /api/directory/dir-groups", "Get /api/directory/employees", "Get /api/directory/member-search",
            "Get /api/directory/org-tree", "Get /api/directory/structure"], marked);
    }
}
