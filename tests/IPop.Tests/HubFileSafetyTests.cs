using IPop.Application.Hub;
using IPop.Infrastructure.Hub;
using IPop.Web.Components.HubUi;
using Xunit;

namespace IPop.Tests;

/// PR #33 review: a file must never run as a page at iPop's origin. SVG/HTML are refused on upload, the stored
/// type comes from the bytes, only PNG/JPEG/GIF/WebP render inline (case-insensitive), and @mention names come
/// from the directory, never from the token text a client sent.
public class HubFileSafetyTests
{
    [Theory]
    [InlineData("a.png", "image/png", "image")]
    [InlineData("a.png", "IMAGE/PNG", "image")]
    [InlineData("a.jpg", "image/jpeg; charset=binary", "image")]
    [InlineData("x.svg", "image/svg+xml", "file")]
    [InlineData("x.svg", "image/SVG+xml", "file")]
    [InlineData("x.png", "image/SVG+XML", "file")]
    [InlineData("x.bmp", "image/bmp", "file")]
    [InlineData("x.html", "text/html", "file")]
    [InlineData("r.pdf", "application/pdf", "pdf")]
    [InlineData("v.mp4", "video/mp4", "video")]
    public void Only_raster_pictures_render_inline(string name, string type, string kind) =>
        Assert.Equal(kind, HubText.KindOf(name, type));

    [Theory]
    [InlineData("logo.svg", "image/png", true)]
    [InlineData("LOGO.SVG", null, true)]
    [InlineData("page.html", "text/plain", true)]
    [InlineData("page.XHTML", null, true)]
    [InlineData("pic.png", "image/SVG+xml", true)]
    [InlineData("pic.png", "Text/HTML; charset=utf-8", true)]
    [InlineData("data.xml", "text/xml", true)]
    [InlineData("plan.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", false)]
    [InlineData("sheet.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", false)]
    [InlineData("pic.png", "image/png", false)]
    public void Svg_and_html_uploads_are_refused(string name, string? type, bool blocked) =>
        Assert.Equal(blocked, HubFileTypes.IsBlocked(name, type));

    [Fact]
    public void The_stored_type_comes_from_the_bytes()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0];
        Assert.Equal("image/png", HubFileTypes.Resolve("whatever.bin", png));
        Assert.Equal("image/jpeg", HubFileTypes.Resolve("a.jpg", [0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("image/gif", HubFileTypes.Resolve("a.gif", "GIF89a.."u8));
        Assert.Equal("image/webp", HubFileTypes.Resolve("a.webp", "RIFF\0\0\0\0WEBPVP8 "u8));
        Assert.Equal("application/pdf", HubFileTypes.Resolve("a.pdf", "%PDF-1.7"u8));
        // A "picture" that is really text is just a file; a fake PDF too.
        Assert.Equal(HubFileTypes.Fallback, HubFileTypes.Resolve("a.png", "<svg onload=alert(1)>"u8));
        Assert.Equal(HubFileTypes.Fallback, HubFileTypes.Resolve("a.pdf", "<html>"u8));
        Assert.Equal("application/vnd.openxmlformats-officedocument.wordprocessingml.document", HubFileTypes.Resolve("a.docx", "PK\u0003\u0004"u8));
    }

    [Fact]
    public void Over_the_limit_message_never_rounds_down()
    {
        Assert.Contains("100.3 MB", IPop.Api.Endpoints.HubEndpoints.TooLarge("a.mp4", (long)(100.25 * 1024 * 1024)));
        Assert.Contains("148.0 MB", IPop.Api.Endpoints.HubEndpoints.TooLarge("a.mp4", 148L * 1024 * 1024));
    }

    [Fact]
    public async Task Mention_names_are_taken_from_the_directory_not_the_token()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var forged = $"Please approve @[The CEO](u:{w.Dedi.Id:D}) and @[Board](d:{w.Finance.Id:D}) and @[Ghost](u:{Guid.NewGuid():D})";
        var r = await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest(forged, null, null, null), default);
        var post = r.Value!.Posts.Last();
        Assert.Contains($"@[Dedi Prakoso](u:{w.Dedi.Id:D})", post.Body);
        Assert.Contains($"@[Finance](d:{w.Finance.Id:D})", post.Body);
        Assert.Contains("@Ghost", post.Body);                          // unknown id: plain text, not a mention
        Assert.DoesNotContain("The CEO", post.Body);
        var seg = HubMentions.Parse(post.Body).OfType<HubSegment.Person>().Single();
        Assert.Equal("Dedi Prakoso", r.Value.NameFor(seg));
        Assert.DoesNotContain(w.Gw.Sent, s => s.Message.Contains("The CEO"));
    }

    [Theory]
    [InlineData("https://ipop.santos.co.id/api/media/view/CfDJ8abc/plan.pdf", true)]
    [InlineData("https://ipop.santos.co.id/api/attachments/1f2e", false)]
    [InlineData("blob:https://ipop.santos.co.id/1234", false)]
    [InlineData(null, false)]
    public void Pdfs_are_framed_only_from_a_view_ticket(string? url, bool ok) => Assert.Equal(ok, HubText.IsViewTicket(url));
}
