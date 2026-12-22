using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Application.Chat;
using IPop.Application.Chat.Mentions;
using IPop.Application.Links;
using IPop.Web.Components.Chat;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// A meeting link carries its passcode in the fragment (#p=…) because browsers never send a fragment to a server. The
/// link preview used to put the whole link in GET /api/link-preview?url=…, so the passcode reached every proxy log on
/// the way. These run the REAL client service and card over a recording HTTP handler: what is asserted is the request
/// that would leave the browser, and that the link people click is still the one that was sent.
public class LinkPreviewPasscodeTests
{
    private const string Pc = "483920";
    private const string Meeting = "https://ipop.santos.co.id/calls/j/482193706#p=" + Pc;

    private sealed class Recorder : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            lock (Urls) Urls.Add(r.RequestUri!.AbsoluteUri);
            // Answers like the server: its Url has no fragment.
            var body = JsonSerializer.Serialize(new LinkPreviewDto("https://docs.example/page", "external", "Docs", null, null, null, null),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static (BunitContext Ctx, LinkPreviewService Previews, Recorder Net) Setup()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var net = new Recorder();
        var http = new HttpClient(net) { BaseAddress = new Uri("http://localhost/") };
        var previews = new LinkPreviewService(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(previews);
        return (ctx, previews, net);
    }

    [Fact]
    public async Task The_request_never_carries_the_fragment_and_fragments_share_one_cache_entry()
    {
        var (ctx, previews, net) = Setup();
        await using var _ = ctx;

        Assert.NotNull(await previews.GetAsync("https://docs.example/page?a=1#p=" + Pc));
        Assert.NotNull(await previews.GetAsync("https://docs.example/page?a=1#other"));
        Assert.True(previews.TryGetCached("https://docs.example/page?a=1", out var cached));
        Assert.NotNull(cached);

        var url = Assert.Single(net.Urls);
        Assert.EndsWith("/api/link-preview?url=https%3A%2F%2Fdocs.example%2Fpage%3Fa%3D1", url);
    }

    [Theory]
    [InlineData(Meeting)]
    [InlineData("https://ipop.santos.co.id/calls/j/482193706")]
    [InlineData("https://ipop.santos.co.id/calls/j/482193706/?x=1#p=" + Pc)]
    [InlineData("HTTPS://IPOP.SANTOS.CO.ID/Calls/J/482193706#p=" + Pc)]
    [InlineData("http://192.168.2.89:8080/calls/j/482193706#p=" + Pc)]
    // The sign-in page carries the whole link in its query, where a fragment is no longer private.
    [InlineData("https://ipop.santos.co.id/login?returnUrl=%2Fcalls%2Fj%2F482193706%23p%3D" + Pc)]
    [InlineData("https://ipop.santos.co.id/login?returnUrl=%252Fcalls%252Fj%252F482193706%2523p%253D" + Pc)]
    [InlineData("https://ipop.santos.co.id/login?returnUrl=/calls/j/482193706%23p=" + Pc)]
    [InlineData("https://ipop-staging.example/calls/j/482193706#p=" + Pc)]
    [InlineData("https://ipop.santos.co.id/calls/j/482193706%23p=" + Pc)]
    [InlineData("https://ipop.santos.co.id/%63alls/j/482193706#p=" + Pc)]
    public async Task A_meeting_link_is_never_sent_for_a_preview(string url)
    {
        var (ctx, previews, net) = Setup();
        await using var _ = ctx;

        Assert.Null(await previews.GetAsync(url));
        Assert.True(previews.TryGetCached(url, out var none));   // the card does not even start watching the viewport
        Assert.Null(none);
        Assert.Empty(net.Urls);
    }

    [Fact]
    public async Task The_card_requests_without_the_fragment_but_opens_the_original_link()
    {
        var (ctx, _, net) = Setup();
        await using var __ = ctx;
        const string url = "https://docs.example/page#section-" + Pc;

        var cut = ctx.Render<LinkPreviewCard>(p => p.Add(x => x.Url, url));
        await cut.InvokeAsync(cut.Instance.OnVisible);

        cut.WaitForAssertion(() => Assert.Equal(url, cut.Find("a.lp-card").GetAttribute("href")));
        Assert.DoesNotContain(Pc, Assert.Single(net.Urls));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_card_and_no_request_for_a_meeting_link(bool composer)
    {
        var (ctx, _, net) = Setup();
        await using var __ = ctx;

        var cut = ctx.Render<LinkPreviewCard>(p => p.Add(x => x.Url, Meeting).Add(x => x.Composer, composer));
        await cut.InvokeAsync(cut.Instance.OnVisible);

        Assert.Empty(cut.FindAll(".lp-card"));
        Assert.Empty(net.Urls);
    }

    [Fact]
    public void The_link_in_the_message_keeps_its_passcode()
    {
        var html = MentionRenderer.ToHtml("Join: " + Meeting, new NoOne(), isGroupRoom: true);
        Assert.Contains($"href=\"{Meeting}\"", html);
        Assert.Contains($">{Meeting}</a>", html);
        Assert.Equal(Meeting, MentionRenderer.FirstWebLink("Join: " + Meeting));
    }

    [Fact]
    public void A_notification_line_drops_the_passcode_and_keeps_the_rest()
    {
        Assert.Equal("Join https://ipop.santos.co.id/calls/j/482193706, now", ChatPreviewText.Notification($"Join {Meeting}, now"));
        // Cut to length after the passcode is gone, never in the middle of it.
        Assert.DoesNotContain("#p", ChatPreviewText.Notification(new string('a', 60) + " " + Meeting, 116));
        Assert.Equal("Poll: Join https://ipop.santos.co.id/calls/j/482193706?",
            ChatPreviewText.Notification("[poll]" + JsonSerializer.Serialize(new { question = $"Join {Meeting}?" })));
        Assert.Equal("See https://docs.example/page#p=2", ChatPreviewText.Notification("See https://docs.example/page#p=2"));
    }

    private sealed class NoOne : IMentionDirectory
    {
        public bool TryResolve(Guid id, out string nik, out string name, out bool active) { nik = name = ""; active = false; return false; }
    }

    [Theory]
    [InlineData("see https://x/login?returnUrl=%2Fcalls%2Fj%2F482193706%23p%3D483920, now", "see https://x/login?returnUrl=%2Fcalls%2Fj%2F482193706, now")]
    [InlineData("https://x/login?returnUrl=%252Fcalls%252Fj%252F482193706%2523p%253D483920", "https://x/login?returnUrl=%252Fcalls%252Fj%252F482193706")]
    [InlineData("https://x/login?returnUrl=%2Fcalls%3Ftab%3Drooms%23p%3D1", "https://x/login?returnUrl=%2Fcalls%3Ftab%3Drooms%23p%3D1")]
    public void A_meeting_link_inside_a_sign_in_address_loses_its_passcode_in_text(string text, string expected) =>
        Assert.Equal(expected, LinkPrivacy.WithoutMeetingPasscodes(text));
}
