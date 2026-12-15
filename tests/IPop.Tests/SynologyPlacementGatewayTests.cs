using System.Text;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// The DSM requests behind the Files conflict flows (audit item 62): what is sent and how the answers are read.
public class SynologyPlacementGatewayTests
{
    private sealed class Handler(Func<HttpRequestMessage, string, string> answer) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Urls.Add(url);
            Bodies.Add(body);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(answer(request, url), Encoding.UTF8, "application/json") };
        }
    }

    private static HttpSynologyGateway Gateway(Handler h)
        => new(new HttpClient(h), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Synology:Servers:spj"] = "https://nas" }).Build());

    [Fact]
    public async Task Upload_without_overwrite_sends_false_and_reads_414_as_exists()
    {
        var h = new Handler((_, _) => """{"success":false,"error":{"code":414}}""");
        var ex = await Assert.ThrowsAsync<SynoException>(() =>
            Gateway(h).UploadAsync("spj", "sid", "/sja/d", "a.txt", new MemoryStream("x"u8.ToArray()), overwrite: false, default));
        Assert.Equal(HttpSynologyGateway.FileExists, ex.Code);
        Assert.Contains("name=\"overwrite\"\r\n\r\nfalse", h.Bodies[0]);
    }

    [Fact]
    public async Task Upload_without_overwrite_reads_blSkip_as_exists_too()
    {
        var h = new Handler((_, _) => """{"success":true,"data":{"blSkip":true,"file":"a.txt"}}""");
        var ex = await Assert.ThrowsAsync<SynoException>(() =>
            Gateway(h).UploadAsync("spj", "sid", "/sja/d", "a.txt", new MemoryStream("x"u8.ToArray()), overwrite: false, default));
        Assert.Equal(HttpSynologyGateway.FileExists, ex.Code);
    }

    [Fact]
    public async Task Upload_that_overwrites_still_sends_true_for_other_callers()
    {
        var h = new Handler((_, _) => """{"success":true,"data":{"blSkip":false}}""");
        await Gateway(h).UploadAsync("spj", "sid", "/sja/d", "a.txt", new MemoryStream("x"u8.ToArray()), default);
        Assert.Contains("name=\"overwrite\"\r\n\r\ntrue", h.Bodies[0]);
    }

    [Fact]
    public async Task Copy_move_waits_for_the_task_and_throws_its_error()
    {
        var polls = 0;
        var h = new Handler((_, url) =>
            url.Contains("method=start") ? """{"success":true,"data":{"taskid":"T1"}}"""
            : ++polls < 2 ? """{"success":true,"data":{"finished":false}}"""
            : """{"success":true,"data":{"finished":true,"errors":[{"code":1003,"path":"/sja/a"}]}}""");

        var ex = await Assert.ThrowsAsync<SynoException>(() =>
            Gateway(h).CopyMoveAndWaitAsync("spj", "sid", ["/sja/a, b.txt"], "/sja/out", removeSrc: true, overwrite: false, default));

        Assert.Equal(1003, ex.Code);
        Assert.Equal(2, polls);
        Assert.Contains("overwrite=false", h.Urls[0]);
        Assert.Contains("path=[\"/sja/a, b.txt\"]", h.Urls[0]); // a comma in a name stays one path
        Assert.Contains("taskid=T1", h.Urls[1]);
    }

    [Fact]
    public async Task Copy_move_returns_when_the_task_finishes()
    {
        var h = new Handler((_, url) => url.Contains("method=start") ? """{"success":true,"data":{"taskid":"T1"}}""" : """{"success":true,"data":{"finished":true}}""");
        await Gateway(h).CopyMoveAndWaitAsync("spj", "sid", ["/sja/a"], "/sja/out", removeSrc: false, overwrite: false, default);
        Assert.Equal(2, h.Urls.Count);
    }

    [Fact]
    public async Task Ensure_folder_creates_missing_parents_in_one_call()
    {
        var h = new Handler((_, _) => """{"success":true}""");
        await Gateway(h).EnsureFolderAsync("spj", "sid", "/sja/KPI/2026/", default);
        Assert.Contains("folder_path=/sja/KPI&name=2026&force_parent=true", h.Urls[0]);
    }

    [Fact]
    public async Task Delete_many_is_one_call_with_a_json_list()
    {
        var h = new Handler((_, _) => """{"success":true}""");
        await Gateway(h).DeleteManyAsync("spj", "sid", ["/sja/#recycle/a", "/sja/#recycle/b,c"], default);
        Assert.Single(h.Urls);
        Assert.Contains("method=delete", h.Urls[0]);
        Assert.Contains("path=[\"/sja/#recycle/a\",\"/sja/#recycle/b,c\"]", h.Urls[0]);
    }

    [Fact]
    public async Task Copy_move_that_outlives_the_wait_throws_instead_of_reporting_done()
    {
        var h = new Handler((_, url) => url.Contains("method=start") ? """{"success":true,"data":{"taskid":"T1"}}""" : """{"success":true,"data":{"finished":false}}""");
        var old = HttpSynologyGateway.CopyMoveWait;
        HttpSynologyGateway.CopyMoveWait = TimeSpan.FromMilliseconds(600);
        try
        {
            var ex = await Assert.ThrowsAsync<SynoException>(() =>
                Gateway(h).CopyMoveAndWaitAsync("spj", "sid", ["/sja/a"], "/sja/out", removeSrc: true, overwrite: false, default));
            Assert.Equal(HttpSynologyGateway.StillRunning, ex.Code);
        }
        finally { HttpSynologyGateway.CopyMoveWait = old; }
    }
}
