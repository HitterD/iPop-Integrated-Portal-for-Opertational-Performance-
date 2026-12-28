using System.Text;
using IPop.Api.Endpoints;
using IPop.Notifier.Core;
using IPop.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace IPop.Tests;

/// Grilled 2026-11-02: videos preview by streaming (ticket + Range) instead of a full download first, and Notifier
/// links reuse the open iPop tab / installed app instead of one more browser tab per message.
public sealed class MediaStreamAndLinksTests
{
    // ── Media tickets ──────────────────────────────────────────────────────────

    [Fact]
    public void Ticket_round_trips_and_rejects_tampering_or_another_purpose()
    {
        var dp = new EphemeralDataProtectionProvider();
        var m = new MediaStreamEndpoints.MediaRef("chat", Guid.NewGuid().ToString("N"), Guid.NewGuid(), "a.mp4", "video/mp4");
        var t = MediaStreamEndpoints.Protect(dp, m);

        Assert.Equal(m, MediaStreamEndpoints.Unprotect(dp, t));
        Assert.Null(MediaStreamEndpoints.Unprotect(dp, WithFlippedBit(t, ^1, 0)));
        Assert.Null(MediaStreamEndpoints.Unprotect(dp, null));
        Assert.Null(MediaStreamEndpoints.Unprotect(new EphemeralDataProtectionProvider(), t));
        // A ticket from another feature's protector never opens a media stream.
        var foreign = dp.CreateProtector("IPop.NewsVideo.Stream").ToTimeLimitedDataProtector().Protect("x", TimeSpan.FromHours(1));
        Assert.Null(MediaStreamEndpoints.Unprotect(dp, foreign));
    }

    // ── Named view tickets (grilled 2026-11-20: previews show the real file name) ──

    [Fact]
    public void View_ticket_round_trips_and_is_not_a_stream_ticket()
    {
        var dp = new EphemeralDataProtectionProvider();
        var m = new MediaStreamEndpoints.MediaRef("chat", Guid.NewGuid().ToString("N"), Guid.NewGuid(), "UAT Stock Opname.pdf", "application/pdf");
        var t = MediaStreamEndpoints.ProtectView(dp, m);
        Assert.Equal(m, MediaStreamEndpoints.UnprotectView(dp, t));
        Assert.Null(MediaStreamEndpoints.Unprotect(dp, t));
        Assert.Null(MediaStreamEndpoints.UnprotectView(dp, WithFlippedBit(t, ^1, 0)));
        Assert.Null(MediaStreamEndpoints.UnprotectView(new EphemeralDataProtectionProvider(), t));
        // A stream ticket never opens a view URL either.
        var stream = MediaStreamEndpoints.Protect(dp, m with { Mime = "video/mp4" });
        Assert.Null(MediaStreamEndpoints.UnprotectView(dp, stream));
    }

    // ── Changed tickets, every variation (2026-12-28) ──
    // Tickets are encrypted with a fresh random value, so replacing the last characters with a fixed "AA" changed
    // nothing when a ticket already ended in "AA" (about 1 run in 1,024) and the untouched ticket was accepted.
    // Tamper with the decoded bytes instead: a flipped bit is always a different ticket.

    private static string WithFlippedBit(string ticket, Index at, int bit)
    {
        var bytes = WebEncoders.Base64UrlDecode(ticket);
        bytes[at] ^= (byte)(1 << bit);
        return WebEncoders.Base64UrlEncode(bytes);
    }

    private static (string Ticket, Func<string, MediaStreamEndpoints.MediaRef?> Open, MediaStreamEndpoints.MediaRef Media) VideoTicket(bool view)
    {
        var dp = new EphemeralDataProtectionProvider();
        var m = new MediaStreamEndpoints.MediaRef("chat", Guid.NewGuid().ToString("N"), Guid.NewGuid(), "a.mp4", "video/mp4");
        return view
            ? (MediaStreamEndpoints.ProtectView(dp, m), x => MediaStreamEndpoints.UnprotectView(dp, x), m)
            : (MediaStreamEndpoints.Protect(dp, m), x => MediaStreamEndpoints.Unprotect(dp, x), m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_single_bit_change_is_rejected(bool view)
    {
        var (t, open, m) = VideoTicket(view);
        Assert.Equal(m, open(t));
        var length = WebEncoders.Base64UrlDecode(t).Length;
        for (var i = 0; i < length; i++)
            for (var bit = 0; bit < 8; bit++)
                Assert.True(open(WithFlippedBit(t, i, bit)) is null, $"byte {i} bit {bit} accepted");
    }

    /// All 4,096 endings: only text that decodes to the very same bytes may open, and then as the same file.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_other_ending_is_rejected_unless_it_is_the_same_bytes(bool view)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var (t, open, m) = VideoTicket(view);
        var original = WebEncoders.Base64UrlDecode(t);
        foreach (var a in alphabet)
            foreach (var b in alphabet)
            {
                var candidate = t[..^2] + a + b;
                byte[]? bytes = null;
                try { bytes = WebEncoders.Base64UrlDecode(candidate); } catch (FormatException) { }
                if (candidate == t) Assert.Equal(m, open(candidate));
                else if (bytes is not null && bytes.AsSpan().SequenceEqual(original)) Assert.Contains(open(candidate), new[] { null, m });
                else Assert.True(open(candidate) is null, $"ending {a}{b} accepted");
            }
    }

    /// A video type is allowed by both URLs, so only the separate purposes keep the two kinds of ticket apart.
    [Fact]
    public void Stream_and_view_tickets_are_not_interchangeable_even_for_a_type_both_allow()
    {
        var dp = new EphemeralDataProtectionProvider();
        var m = new MediaStreamEndpoints.MediaRef("chat", Guid.NewGuid().ToString("N"), Guid.NewGuid(), "a.mp4", "video/mp4");
        Assert.True(MediaStreamEndpoints.IsStreamable(m.Mime) && MediaStreamEndpoints.IsViewable(m.Mime));
        Assert.Null(MediaStreamEndpoints.Unprotect(dp, MediaStreamEndpoints.ProtectView(dp, m)));
        Assert.Null(MediaStreamEndpoints.UnprotectView(dp, MediaStreamEndpoints.Protect(dp, m)));
    }

    [Theory]
    [InlineData("application/pdf", true)]
    [InlineData("image/png", true)]
    [InlineData("image/svg+xml", false)]
    [InlineData("text/html", false)]
    [InlineData("application/octet-stream", false)]
    [InlineData("video/mp4", true)]
    public void Only_safe_types_are_viewable(string mime, bool ok) => Assert.Equal(ok, MediaStreamEndpoints.IsViewable(mime));

    [Fact]
    public void View_name_is_safe_and_pdf_mime_comes_from_the_extension()
    {
        Assert.Equal("a_b_c.pdf", MediaStreamEndpoints.SafeName(@"a/b\c.pdf"));
        Assert.Equal("file", MediaStreamEndpoints.SafeName("  "));
        Assert.Equal("application/pdf", MediaStreamEndpoints.ViewMime("Report.PDF", "application/octet-stream"));
        Assert.Equal("image/png", MediaStreamEndpoints.ViewMime("x.png", "image/png"));
    }

    [Theory]
    [InlineData("video/mp4", true)]
    [InlineData("audio/mpeg", true)]
    [InlineData("application/pdf", false)]
    [InlineData("text/html", false)]
    [InlineData(null, false)]
    public void Only_video_and_audio_stream(string? mime, bool ok) => Assert.Equal(ok, MediaStreamEndpoints.IsStreamable(mime));

    [Fact]
    public async Task Cache_downloads_a_NAS_file_once_even_for_concurrent_viewers()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ipop-media-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new MediaFileCache(dir);
            var fetches = 0;
            async Task<Stream> Fetch(CancellationToken _)
            {
                Interlocked.Increment(ref fetches);
                await Task.Delay(50);
                return new MemoryStream(Encoding.UTF8.GetBytes("video-bytes"));
            }
            var paths = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => cache.GetAsync("chat-x", Fetch, default)));
            Assert.Equal(1, fetches);
            Assert.All(paths, p => Assert.Equal(paths[0], p));
            Assert.Equal("video-bytes", await File.ReadAllTextAsync(paths[0]!));
            Assert.Empty(Directory.GetFiles(dir, "*.part"));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Cache_failed_download_leaves_no_partial_file_and_retries_next_time()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ipop-media-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new MediaFileCache(dir);
            await Assert.ThrowsAsync<IOException>(() => cache.GetAsync("k", _ => throw new IOException("nas down"), default));
            Assert.Empty(Directory.GetFiles(dir));
            var p = await cache.GetAsync("k", _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3])), default);
            Assert.Equal(3, new FileInfo(p!).Length);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Theory]
    [InlineData("a.mp4", true)]
    [InlineData("clip.webm", true)]
    [InlineData("iphone.mov", true)]
    [InlineData("old.avi", false)]
    [InlineData("x.mkv", false)]
    public void Playable_guess(string name, bool playable) => Assert.Equal(playable, MediaStream.LikelyPlayable(name));

    // ── Notifier links ─────────────────────────────────────────────────────────

    private static readonly Uri Web = new("https://ipop.santos.co.id/");

    [Fact]
    public void Notifier_opens_pages_through_the_handoff_page_or_the_app_protocol()
    {
        Assert.Equal("https://ipop.santos.co.id/open.html?to=%2Fchat%2Fr1%3Fm%3D2", IPopLinks.HandoffUrl(Web, "/chat/r1?m=2"));
        Assert.Equal("web+ipop://open?to=%2Fmail", IPopLinks.AppUrl("mail"));
        Assert.Equal("/notifications", IPopLinks.Normalize(null));
        Assert.Equal("/dashboard", IPopLinks.Normalize("//evil.test/x"));
    }

    [Theory]
    [InlineData("https://ipop.santos.co.id/chat/abc", true, "/chat/abc")]
    [InlineData("https://ipop.santos.co.id/mail?mailId=1#r", true, "/mail?mailId=1#r")]
    [InlineData("https://IPOP.santos.co.id/calendar", true, "/calendar")]
    [InlineData("https://ipop.santos.co.id/download/notifier/iPopNotifier-win-Setup.exe", false, "")]
    [InlineData("https://ipop.santos.co.id/api/chat/attachments/1/download", false, "")]
    [InlineData("https://ipop.santos.co.id/notifier/connect?x=1", false, "")]
    [InlineData("https://ipop.santos.co.id/files/report.pdf", false, "")]
    [InlineData("https://idesk.santos.co.id/tickets/1", false, "")]
    [InlineData("https://ipop.santos.co.id:7103/chat", false, "")]
    public void Only_iPop_pages_are_routed_to_the_open_tab(string url, bool page, string path)
    {
        Assert.Equal(page, IPopLinks.IsIPopPage(Web, new Uri(url), out var p));
        Assert.Equal(path, p);
    }

    [Fact]
    public void Handoff_page_itself_is_never_routed_again()
    {
        Assert.True(IPopLinks.IsHandoff(new Uri(IPopLinks.HandoffUrl(Web, "/chat"))));
        Assert.False(IPopLinks.IsHandoff(new Uri("https://ipop.santos.co.id/chat")));
    }

    [Fact]
    public void App_launch_command_from_Chrome_registry_fills_the_url_after_single_argument()
    {
        const string cmd = @"""C:\Users\x\Web Applications\_crx_abc\iPop.exe"" --profile-directory=Default --app-id=abc --single-argument %1";
        var launch = IPopLinks.ParseCommand(cmd, IPopLinks.AppUrl("/chat/r1"));
        Assert.NotNull(launch);
        Assert.Equal(@"C:\Users\x\Web Applications\_crx_abc\iPop.exe", launch.Value.File);
        Assert.Equal("--profile-directory=Default --app-id=abc --single-argument web+ipop://open?to=%2Fchat%2Fr1", launch.Value.Args);
        Assert.Equal((@"C:\b.exe", "\"web+ipop://open?to=%2F\""), IPopLinks.ParseCommand(@"C:\b.exe ""%1""", "web+ipop://open?to=%2F"));
        Assert.Null(IPopLinks.ParseCommand("\"unterminated", "x"));
    }

    [Fact]
    public void App_detection_can_be_forced_off_for_QA()
    {
        Environment.SetEnvironmentVariable("IPOP_NOTIFIER_APP_PROTOCOL", "0");
        try { Assert.Null(IPopLinks.AppCommand()); }
        finally { Environment.SetEnvironmentVariable("IPOP_NOTIFIER_APP_PROTOCOL", null); }
    }

    [Theory]
    [InlineData("(13) Messages — IPop - Google Chrome", true)]
    [InlineData("(13) Messages - IPop - Google Chrome", true)]
    [InlineData("Files - IPop", true)]
    [InlineData("Project Management - iPop", true)]
    [InlineData("(2) ● New in iPop · Mail — IPop", true)]
    [InlineData("Sign in — IPop", false)]
    [InlineData("report.docx - iPop Docs", false)]
    [InlineData("iPop Notifier", false)]
    [InlineData("Dashboard — IPop", true)]
    [InlineData("iPop - (13) Messages — IPop", true)]
    [InlineData("HitterD/iPop-Integrated-Portal - Google Chrome", false)]
    [InlineData("iDesk Enterprise Platform", false)]
    [InlineData("", false)]
    public void Browser_tab_title_recognises_iPop_pages(string title, bool ipop) => Assert.Equal(ipop, IPopLinks.IsIPopTitle(title));

    [Theory]
    [InlineData("● New in iPop · Mail — IPop", true)]
    [InlineData("(4) ● New in iPop · Messages — IPop - Google Chrome", true)]
    [InlineData("(4) Messages — IPop", false)]
    public void Only_the_tab_that_took_the_page_is_marked(string title, bool marked) => Assert.Equal(marked, IPopLinks.IsMarkedTitle(title));

    [Fact]
    public async Task Stream_cache_reports_copying_then_ready_and_remembers_a_NAS_failure_once()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ipop-media-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new MediaFileCache(dir);
            Assert.IsType<CacheState.Missing>(cache.State("a"));
            var gate = new TaskCompletionSource();
            cache.Start("a", async _ => { await gate.Task; return new MemoryStream([1, 2]); });
            Assert.IsType<CacheState.Copying>(cache.State("a"));
            gate.SetResult();
            for (var i = 0; i < 100 && cache.State("a") is not CacheState.Ready; i++) await Task.Delay(20);
            Assert.IsType<CacheState.Ready>(cache.State("a"));

            cache.Start("b", _ => throw new IPop.Application.Files.SynoException("no creds", authFailure: true));
            for (var i = 0; i < 100 && cache.State("b") is not CacheState.Failed; i++) await Task.Delay(20);
            Assert.IsType<CacheState.Failed>(cache.State("b"));
            cache.Forget("b");
            // The failed copy records its error before its finally drops the running-copy entry, so on a
            // busy runner "Copying" can show for a few ms after Forget; it must settle to Missing.
            for (var i = 0; i < 100 && cache.State("b") is CacheState.Copying; i++) await Task.Delay(20);
            Assert.IsType<CacheState.Missing>(cache.State("b"));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Immediate_copy_failures_do_not_leave_completed_tasks_marked_as_copying()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ipop-media-immediate-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new MediaFileCache(dir);
            for (var i = 0; i < 2000; i++)
            {
                var key = $"immediate-{i}";
                await Assert.ThrowsAsync<IOException>(() => cache.GetAsync(key,
                    _ => throw new FileNotFoundException(), CancellationToken.None));
                cache.Forget(key);
                Assert.IsType<CacheState.Missing>(cache.State(key));
            }
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Theory]
    [InlineData("clip.wmv", "video/x-ms-wmv")]
    [InlineData("old.mpg", "video/mpeg")]
    [InlineData("a.mp4", "video/mp4")]
    public void Every_video_kind_Files_offers_has_a_media_type(string name, string mime) => Assert.Equal(mime, MediaStreamEndpoints.MediaMime(name));

    [Fact]
    public async Task Media_cache_holds_its_cap_after_every_copy_and_uses_the_spare_folder_when_the_volume_is_nearly_full()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipop-media-cap-" + Guid.NewGuid().ToString("N"));
        string dir = Path.Combine(root, "main"), spare = Path.Combine(root, "spare");
        try
        {
            var cache = new MediaFileCache(dir, maxBytes: 1000, spareDir: spare);
            for (var i = 0; i < 6; i++) await cache.GetAsync($"v{i}", _ => Task.FromResult<Stream>(new MemoryStream(new byte[400])), default);
            Assert.InRange(new DirectoryInfo(dir).GetFiles().Sum(f => f.Length), 1, 1000);
            Assert.False(Directory.Exists(spare));

            var full = new MediaFileCache(dir, maxBytes: 1000, minFree: long.MaxValue / 2, spareDir: spare);
            var path = await full.GetAsync("new", _ => Task.FromResult<Stream>(new MemoryStream(new byte[7])), default);
            Assert.StartsWith(spare, path);
            Assert.IsType<CacheState.Ready>(full.State("new"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
