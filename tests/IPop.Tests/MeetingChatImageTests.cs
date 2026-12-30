using System.Security.Claims;
using System.Text;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;
using FakeRoomAdmin = IPop.Tests.MeetingRoomServiceTests.FakeRoomAdmin;
using Nas = IPop.Tests.MeetingRecordingWorkerTests.Nas;

namespace IPop.Tests;

/// Pictures in the meeting chat: what is accepted, who may see and delete them, the 30 days, and what older pages receive.
public sealed class MeetingChatImageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipop-mchat-" + Guid.NewGuid().ToString("N"));
    private readonly TestDb t = new();
    private readonly FakeRoomAdmin lk = new();
    private readonly RoomOccupancyTracker occ = new(DateTime.MinValue, TimeSpan.MaxValue);
    private readonly MeetingChatRateLimiter limiter = new();
    // No NAS account: files go to a folder under _root, as on a developer PC.
    private IFileAccessService files = new Nas { HasServiceAccount = false };
    private readonly User org, inv, guest, outsider;
    private readonly Guid meetingId;

    public MeetingChatImageTests()
    {
        Directory.CreateDirectory(_root);
        org = t.AddUser("ORG"); inv = t.AddUser("INV"); guest = t.AddUser("GST"); outsider = t.AddUser("OUT");
        SafeBookingTime.BookFromMidday(t, org.Id);
        var (_, id, _) = MeetingEndpoints.ApplyCreateAsync(t.Verify(), org.Id,
            new("Weekly sync", DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(55), null, "SJA Hall · Kalosi", null, [inv.Id], null, 15, null),
            default, nowUtc: DateTime.UtcNow.AddMinutes(-6)).GetAwaiter().GetResult();
        meetingId = id!.Value;
        using var db = t.Verify();
        db.MeetingRoomGuests.Add(new MeetingRoomGuest { MeetingId = meetingId, UserId = guest.Id, AdmittedAt = DateTime.UtcNow });
        db.SaveChanges();
        lk.Put("kalosi", org.Id.ToString(), inv.Id.ToString(), guest.Id.ToString());
    }

    public void Dispose() { t.Dispose(); try { Directory.Delete(_root, true); } catch { } }


    private sealed class Env(string root) : IWebHostEnvironment
    {
        public string ContentRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "t";
        public string WebRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static readonly IConfiguration Cfg = new ConfigurationBuilder().Build();
    private MeetingChatService Chat(IPopDbContext db) => new(db, lk, limiter, occ, files: files, env: new Env(_root));

    private static DefaultHttpContext Http(User u) => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("nik", u.Nik)], "Bearer")),
        RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        Response = { Body = new MemoryStream() },
    };
    private static string? Code(IResult r) => r is IValueHttpResult { Value: { } v } && JsonSerializer.SerializeToElement(v).TryGetProperty("code", out var c) ? c.GetString() : null;

    private static byte[] Picture(string kind, int w = 40, int h = 20, ushort orientation = 1)
    {
        using var img = new Image<Rgb24>(w, h);
        if (orientation != 1) { img.Metadata.ExifProfile = new ExifProfile(); img.Metadata.ExifProfile.SetValue(ExifTag.Orientation, orientation); }
        using var ms = new MemoryStream();
        switch (kind) { case "png": img.SaveAsPng(ms); break; case "gif": img.SaveAsGif(ms); break; case "webp": img.SaveAsWebp(ms); break; case "bmp": img.SaveAsBmp(ms); break; default: img.SaveAsJpeg(ms); break; }
        return ms.ToArray();
    }

    private CancellationToken request;
    private IConfiguration config = Cfg;

    private async Task<(IResult Result, MeetingChatMessageDto? Message)> Send(User u, string? text, Guid? id = null, params (string Name, byte[] Bytes)[] pics)
    {
        var http = Http(u);
        var body = new MultipartFormDataContent { { new StringContent((id ?? Guid.NewGuid()).ToString()), "id" } };
        if (text is not null) body.Add(new StringContent(text), "text");
        foreach (var (name, bytes) in pics) body.Add(new ByteArrayContent(bytes), "files", name);
        http.Request.Method = "POST";
        http.Request.ContentType = body.Headers.ContentType!.ToString();
        http.Request.Body = new MemoryStream(await body.ReadAsByteArrayAsync());
        using var db = t.Verify();
        var r = await MeetingChatEndpoints.SendAsync("kalosi", http, db, Chat(db), files, new Env(_root), config, null, request);
        return (r, (r as IValueHttpResult)?.Value as MeetingChatMessageDto);
    }

    private async Task<(int Status, HttpResponse Response)> Get(User u, Guid image, bool thumb = false, string? etag = null)
    {
        var http = Http(u);
        if (etag is not null) http.Request.Headers.IfNoneMatch = etag;
        using var db = t.Verify();
        var r = await MeetingChatEndpoints.FileAsync(image, thumb, false, http, db, files, new Env(_root), null, default);
        await r.ExecuteAsync(http);
        return (http.Response.StatusCode, http.Response);
    }

    private async Task<string?> Delete(User u, Guid message) { using var db = t.Verify(); return await Chat(db).DeleteAsync(u.Id, message, default); }
    private int FilesOnDisk => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Count();
    private Task End(double daysAgo) => t.Verify().Meetings.Where(m => m.Id == meetingId).ExecuteUpdateAsync(s => s
        .SetProperty(m => m.StartAt, DateTime.UtcNow.AddDays(-daysAgo).AddHours(-1)).SetProperty(m => m.EndAt, DateTime.UtcNow.AddDays(-daysAgo)));
    private Task Age(double days) => t.Verify().MeetingChatMessages.ExecuteUpdateAsync(s => s.SetProperty(m => m.SentAt, DateTime.UtcNow.AddDays(-days)));
    private Task CleanUp() => MeetingChatCleanup.RunOnceAsync(t.Verify(), files, null, _root, DateTime.UtcNow, null, default);

    [Fact]
    public async Task Pictures_of_each_kind_are_one_message_with_their_real_type_and_size()
    {
        var (r, m) = await Send(org, " Server\r\nroom ", null, ("a.jpg", Picture("jpg", 40, 20, orientation: 6)), ("b.png", Picture("png")), ("c.webp", Picture("webp")), ("photo.html", Picture("gif")));
        Assert.Equal(200, (r as IStatusCodeHttpResult)?.StatusCode ?? 200);
        Assert.Equal("Server\nroom", m!.Text);
        Assert.False(m.TextIsNote);
        Assert.Equal(["image/jpeg", "image/png", "image/webp", "image/gif"], m.Images!.Select(i => i.Mime));
        Assert.Equal((20, 40), (m.Images![0].Width, m.Images[0].Height));   // the camera was held upright
        Assert.Equal("photo.gif", m.Images[3].Name);
        Assert.Equal(8, FilesOnDisk);

        using var db = t.Verify();
        var (history, _) = await Chat(db).HistoryAsync(guest.Id, "kalosi", default);
        Assert.Equal(m.Images.Select(i => i.Id), Assert.Single(history!).Images!.Select(i => i.Id));
    }

    [Fact]
    public async Task What_is_not_a_picture_is_refused_by_its_content_and_nothing_is_stored()
    {
        var svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
        foreach (var (name, bytes) in new[] { ("a.svg", svg), ("a.png", svg), ("a.jpg", Encoding.UTF8.GetBytes("<html>")), ("a.png", Picture("bmp")) })
            Assert.Equal("not_supported", Code((await Send(org, "x", null, ("ok.png", Picture("png")), (name, bytes))).Result));
        Assert.Equal("file_too_large", Code((await Send(org, "x", null, ("big.png", new byte[MeetingChat.MaxImageBytes + 1]))).Result));
        Assert.Equal("too_many_images", Code((await Send(org, "x", null, [.. Enumerable.Range(0, 6).Select(n => ($"{n}.png", Picture("png")))])).Result));
        Assert.Equal("file_required", Code((await Send(org, "x")).Result));
        Assert.Empty(t.Verify().MeetingChatMessages);
        Assert.Equal(0, FilesOnDisk);
    }

    /// A PNG that stopped halfway: the header is whole, so a browser still shows it in the tray.
    private static byte[] Cut() { var whole = Picture("png", 400, 300); return whole[..(whole.Length / 2)]; }

    [Fact]
    public async Task A_broken_picture_is_left_out_and_the_others_and_the_text_still_go()
    {
        var (r, m) = await Send(org, "look", null, ("ok.png", Picture("png")), ("cut.png", Cut()), ("stub.png", Picture("png")[..30]));
        Assert.Null(Code(r));
        Assert.Equal(["ok.png"], m!.Images!.Select(i => i.Name));
        Assert.Equal(["cut.png", "stub.png"], m.Refused);
        Assert.Equal(("look", 2), (m.Text, FilesOnDisk));

        // Nothing but broken pictures: the text goes alone.
        var id = Guid.NewGuid();
        var (_, alone) = await Send(org, "just this", id, ("cut.png", Cut()));
        Assert.Equal((id, "just this", false), (alone!.Id, alone.Text, alone.TextIsNote));
        Assert.Null(alone.Images);
        Assert.Equal(["cut.png"], alone.Refused);
        Assert.Equal(2, t.Verify().MeetingChatMessages.Count());

        // And with no text there is nothing to send.
        var (only, _) = await Send(org, null, null, ("cut.png", Cut()));
        Assert.Equal("not_supported", Code(only));
        Assert.Equal((2, 2), (t.Verify().MeetingChatMessages.Count(), FilesOnDisk));
    }

    /// Damage the decoder answers with all kinds of exceptions, not only its own "invalid content".
    [Theory]
    [InlineData("webp", 30, -1)]   // animated, cut: InvalidOperationException
    [InlineData("webp", 0, 24)]    // animated, one byte: ArgumentOutOfRangeException
    [InlineData("webp", 0, 44)]    // animated, one byte: NullReferenceException
    [InlineData("webp", 12, -1)]   // ImageFormatException
    [InlineData("jpg", 21, -1)]    // NullReferenceException
    [InlineData("png", 41, -1)]    // ArgumentOutOfRangeException
    [InlineData("png", 49, -1)]    // IndexOutOfRangeException
    public async Task No_damage_in_a_picture_fails_the_whole_message(string kind, int keep, int zeroAt)
    {
        using var img = new Image<Rgb24>(64, 48);
        for (var y = 0; y < 48; y++) for (var x = 0; x < 64; x++) img[x, y] = new Rgb24((byte)(x * 7), (byte)(y * 11), (byte)(x * y));
        using var ms = new MemoryStream();
        if (kind == "webp") { using var red = new Image<Rgb24>(64, 48, Color.Red); img.Frames.AddFrame(red.Frames.RootFrame); img.SaveAsWebp(ms); }
        else if (kind == "jpg") img.SaveAsJpeg(ms);
        else img.SaveAsPng(ms);
        var bytes = ms.ToArray();
        if (keep > 0) bytes = bytes[..keep]; else bytes[zeroAt] = 0;

        var (r, m) = await Send(org, "x", null, ("ok.png", Picture("png")), ("bad." + kind, bytes));
        Assert.Null(Code(r));
        Assert.Equal(["ok.png"], m!.Images!.Select(i => i.Name));
        Assert.Equal(["bad." + kind], m.Refused);
    }

    [Fact]
    public async Task A_file_server_that_says_nothing_fails_the_upload_and_trying_again_sends_once()
    {
        var nas = new Nas(); files = nas;
        config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["MeetingRooms:ChatUploadTimeoutSeconds"] = "1" }).Build();
        var id = Guid.NewGuid();
        foreach (var silent in new Func<string, bool>[] { f => !f.EndsWith(".thumb.jpg"), f => f.EndsWith(".thumb.jpg") })
        {
            nas.Silent = silent;
            var (r, _) = await Send(org, "x", id, ("a.png", Picture("png")), ("b.png", Picture("png"))).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("storage_unavailable", Code(r));
            Assert.Empty(t.Verify().MeetingChatMessages);
            Assert.All(nas.Uploaded, p => Assert.Contains(p, nas.Deleted));   // also the one that was cut off
        }
        nas.Silent = null;
        var (_, sent) = await Send(org, "x", id, ("a.png", Picture("png")), ("b.png", Picture("png")));
        Assert.Equal(2, sent!.Images!.Count);
        await CleanUp();
        Assert.Single(t.Verify().MeetingChatMessages);
        Assert.Equal(2, t.Verify().MeetingChatImages.Count());   // no "unsent" row is left
    }

    [Fact]
    public async Task Only_people_in_the_meeting_can_send()
    {
        Assert.Equal("not_in_room", Code((await Send(outsider, "x", null, ("a.png", Picture("png")))).Result));
        lk.Put("kalosi", org.Id.ToString(), outsider.Id.ToString());
        Assert.Equal("forbidden", Code((await Send(outsider, "x", null, ("a.png", Picture("png")))).Result));
        Assert.Equal("not_in_room", Code((await Send(inv, "x", null, ("a.png", Picture("png")))).Result));   // left the room
        Assert.Equal(0, FilesOnDisk);
    }

    [Fact]
    public async Task Pages_loaded_before_pictures_existed_still_get_a_line_they_accept()
    {
        var (_, m) = await Send(org, null, null, ("a.png", Picture("png")), ("b.png", Picture("png")));
        Assert.True(m!.TextIsNote);
        var sent = JsonDocument.Parse(lk.DataSent.Single().Payload).RootElement;
        Assert.Equal("text", sent.GetProperty("kind").GetString());
        Assert.Equal("Sent 2 pictures. Reload iPop to see them.", sent.GetProperty("text").GetString());
        Assert.Equal(2, sent.GetProperty("images").GetArrayLength());

        // The longest text in the widest letters still fits a LiveKit packet and the page's 16 KB limit.
        var name = new string('写', 150) + ".png";
        await Send(org, string.Concat(Enumerable.Repeat("写", 2000)), null, [.. Enumerable.Range(0, 5).Select(_ => (name, Picture("png")))]);
        Assert.InRange(lk.DataSent[^1].Payload.Length, 1, 15_000);
    }

    [Fact]
    public async Task Sending_again_with_the_same_id_does_not_double()
    {
        var id = Guid.NewGuid();
        var (_, first) = await Send(org, "x", id, ("a.png", Picture("png")));
        var (_, again) = await Send(org, "x", id, ("a.png", Picture("png")));
        Assert.Equal(first!.Images![0].Id, again!.Images![0].Id);
        Assert.Equal(2, FilesOnDisk);
        // Someone else's id is refused, and their copy does not stay behind.
        Assert.Equal("duplicate_id", Code((await Send(inv, "y", id, ("a.png", Picture("png")))).Result));
        Assert.Equal(2, FilesOnDisk);
        Assert.Single(t.Verify().MeetingChatMessages);
    }

    [Fact]
    public async Task Someone_taken_off_the_meeting_is_refused_everywhere_also_with_the_picture_url()
    {
        var (_, m) = await Send(inv, "mine", null, ("a.png", Picture("png")));
        var image = m!.Images![0].Id;
        foreach (var u in new[] { org, inv, guest }) { Assert.Equal(200, (await Get(u, image)).Status); Assert.Equal(200, (await Get(u, image, thumb: true)).Status); }
        var tag = (await Get(inv, image)).Response.Headers.ETag.ToString();
        Assert.Equal("private, no-cache", (await Get(inv, image)).Response.Headers.CacheControl.ToString());
        Assert.Equal(304, (await Get(inv, image, etag: tag)).Status);
        Assert.Equal(404, (await Get(outsider, image)).Status);

        using (var db = t.Verify())
        {
            db.MeetingAttendees.RemoveRange(db.MeetingAttendees.Where(a => a.MeetingId == meetingId && a.UserId == inv.Id));
            db.MeetingRemovedAttendees.Add(new MeetingRemovedAttendee { MeetingId = meetingId, UserId = inv.Id, RemovedAt = DateTime.UtcNow });
            db.SaveChanges();
        }
        Assert.Equal(404, (await Get(inv, image)).Status);
        Assert.Equal(404, (await Get(inv, image, thumb: true, etag: tag)).Status);   // not even its own cached copy
        using var v = t.Verify();
        Assert.Null(await Chat(v).SummaryAsync(inv.Id, meetingId, default));
        Assert.Null(await Chat(v).MeetingHistoryAsync(inv.Id, meetingId, default));
        Assert.Equal("not_found", await Delete(inv, m.Id));
        Assert.Equal("not_in_room", Code((await SendWithout(inv)).Result));
    }
    private Task<(IResult Result, MeetingChatMessageDto? Message)> SendWithout(User u)
    {
        lk.Put("kalosi", org.Id.ToString());
        return Send(u, "x", null, ("a.png", Picture("png")));
    }

    [Fact]
    public async Task Sender_deletes_their_own_the_organizer_any_also_after_the_meeting_and_the_files_go()
    {
        var (_, a) = await Send(inv, "secret", null, ("a.png", Picture("png")));
        var (_, b) = await Send(guest, "b", null, ("b.png", Picture("png")));
        Assert.Equal("forbidden", await Delete(guest, a!.Id));
        Assert.Equal("not_found", await Delete(outsider, a.Id));
        Assert.Equal(4, FilesOnDisk);

        Assert.Null(await Delete(inv, a.Id));
        Assert.Equal((MeetingChat.DeletedTopic, a.Id.ToString()), (lk.DataSent[^1].Topic, JsonDocument.Parse(lk.DataSent[^1].Payload).RootElement.GetProperty("id").GetString()));
        Assert.Equal(404, (await Get(inv, a.Images![0].Id)).Status);
        Assert.Equal(2, FilesOnDisk);

        await End(5);
        Assert.Null(await Delete(org, b!.Id));
        Assert.Equal(0, FilesOnDisk);
        Assert.Empty(t.Verify().MeetingChatImages);
        Assert.DoesNotContain(t.Verify().MeetingChatMessages, m => m.Text == "secret");
        using var db = t.Verify();
        var h = (await Chat(db).MeetingHistoryAsync(org.Id, meetingId, default))!;
        Assert.True(h.CanDeleteAll);
        Assert.All(h.Messages, m => { Assert.True(m.Deleted); Assert.Equal("Message deleted", m.Text); Assert.Null(m.Images); });
        Assert.Equal(0, (await Chat(db).SummaryAsync(guest.Id, meetingId, default))!.Messages);
    }

    [Fact]
    public async Task Clean_up_waits_30_days_then_takes_messages_and_files_recorded_or_not()
    {
        await Send(org, "plain", null, ("a.png", Picture("png")));
        await Send(org, "recorded", null, ("a.png", Picture("png")));
        await t.Verify().MeetingChatMessages.Where(m => m.Text == "recorded").ExecuteUpdateAsync(s => s.SetProperty(m => m.RecordingId, Guid.NewGuid()));
        await Age(31); await End(29.9);
        await CleanUp();
        Assert.Equal((2, 4), (t.Verify().MeetingChatMessages.Count(), FilesOnDisk));
        await End(30.1);
        await CleanUp();
        Assert.Equal((0, 0, 0), (t.Verify().MeetingChatMessages.Count(), t.Verify().MeetingChatImages.Count(), FilesOnDisk));
    }

    [Fact]
    public async Task Chat_that_existed_before_the_rule_is_kept_until_its_date()
    {
        await Send(org, "old", null, ("a.png", Picture("png")));
        await Age(80); await End(80);
        var until = DateTime.UtcNow.AddDays(30);
        await t.Verify().MeetingChatMessages.ExecuteUpdateAsync(s => s.SetProperty(m => m.KeepUntil, until));
        await CleanUp();
        Assert.Single(t.Verify().MeetingChatMessages);
        using (var db = t.Verify()) Assert.Equal(until, (await Chat(db).SummaryAsync(org.Id, meetingId, default))!.KeptUntil, TimeSpan.FromSeconds(1));
        await MeetingChatCleanup.RunOnceAsync(t.Verify(), files, null, _root, until.AddMinutes(1), null, default);
        Assert.Empty(t.Verify().MeetingChatMessages);
    }

    [Fact]
    public async Task A_file_server_that_is_down_postpones_the_files_not_the_deletion()
    {
        var nas = new Nas(); files = nas;
        var (_, m) = await Send(org, "x", null, ("a.png", Picture("png")));
        Assert.All(nas.Uploaded, p => Assert.StartsWith($"/home/chat/meetings/{meetingId}/", p));
        nas.FailDeletePath = nas.Uploaded[0];
        Assert.Null(await Delete(org, m!.Id));
        Assert.Equal(404, (await Get(org, m.Images![0].Id)).Status);
        Assert.Single(t.Verify().MeetingChatImages);
        nas.FailDeletePath = null;
        await CleanUp();
        Assert.Empty(t.Verify().MeetingChatImages);
        Assert.Contains(nas.Uploaded[0], nas.Deleted);

        // The second picture cannot be stored: nothing is sent and the first one is taken back.
        var before = nas.Uploaded.Count;
        nas.OnUpload = () => nas.FailUpload = nas.Uploaded.Count >= before + 2;
        Assert.Equal("storage_unavailable", Code((await Send(org, "y", null, ("a.png", Picture("png")), ("b.png", Picture("png")))).Result));
        Assert.All(nas.Uploaded.Skip(before), p => Assert.Contains(p, nas.Deleted));
        await CleanUp();
        Assert.Empty(t.Verify().MeetingChatImages);
        Assert.Empty(t.Verify().MeetingChatMessages.Where(m => m.Text == "y"));
    }

    [Fact]
    public async Task Cancelling_while_a_picture_goes_to_the_file_server_leaves_no_file_behind()
    {
        var nas = new Nas(); files = nas;
        using var stop = new CancellationTokenSource();
        request = stop.Token;
        nas.OnUpload = () => { if (nas.Uploaded.Count == 2) { stop.Cancel(); throw new OperationCanceledException(stop.Token); } };   // the second picture
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(org, "x", null, ("a.png", Picture("png")), ("b.png", Picture("png"))));
        Assert.All(nas.Uploaded, p => Assert.Contains(p, nas.Deleted));
        Assert.Equal(4, nas.Deleted.Count);   // the one that was cut off as well
        // It may still have arrived after that: the clean-up looks once more.
        var again = Assert.Single(t.Verify().MeetingChatImages);
        Assert.Equal(Guid.Empty, again.MessageId);
        await CleanUp();
        Assert.Equal(2, nas.Deleted.Count(p => p == again.StoragePath));
        Assert.Empty(t.Verify().MeetingChatImages);
        Assert.Empty(t.Verify().MeetingChatMessages);
    }

    [Fact]
    public async Task What_cannot_be_taken_back_at_once_is_taken_back_later()
    {
        var nas = new Nas { FailDelete = _ => true }; files = nas;
        nas.OnUpload = () => nas.FailUpload = nas.Uploaded.Count >= 2;
        Assert.Equal("storage_unavailable", Code((await Send(org, "y", null, ("a.png", Picture("png")), ("b.png", Picture("png")))).Result));
        Assert.Equal(2, t.Verify().MeetingChatImages.Count());
        nas.FailDelete = null;
        await CleanUp();
        Assert.Empty(t.Verify().MeetingChatImages);
        Assert.All(nas.Uploaded, p => Assert.Contains(p, nas.Deleted));
    }

    [Fact]
    public async Task Files_that_never_go_do_not_keep_the_others_waiting()
    {
        var nas = new Nas { FailDelete = p => p.Contains("stuck") }; files = nas;
        // By id: one stuck, one good, then seven stuck and three good.
        string[] names = ["stuck1", "good1", "stuck2", "stuck3", "stuck4", "stuck5", "stuck6", "stuck7", "stuck8", "good2", "good3", "good4"];
        using (var db = t.Verify())
        {
            for (var i = 0; i < names.Length; i++)
                db.MeetingChatImages.Add(new MeetingChatImage { Id = new Guid(i + 1, 0, 0, new byte[8]), MessageId = Guid.NewGuid(), MeetingId = meetingId, FileName = names[i], MimeType = "image/png", StorageServer = "ict", StoragePath = "/c/" + names[i] });
            db.SaveChanges();
        }
        var place = new MeetingChatCleanup.Position();
        Task Pass() => MeetingChatCleanup.RunOnceAsync(t.Verify(), files, null, _root, DateTime.UtcNow, null, default, place);
        await Pass();
        Assert.Equal(["/c/good1"], nas.Deleted);              // one failure is passed over; five in a row stop the pass
        await Pass();
        Assert.Equal(["/c/good1", "/c/good2", "/c/good3", "/c/good4"], nas.Deleted);   // it goes on behind them
        nas.FailDelete = null;
        await Pass();
        Assert.Empty(t.Verify().MeetingChatImages);           // and starts over from the first
    }

    [Fact]
    public async Task The_others_get_the_message_even_when_the_senders_request_ends()
    {
        using var stop = new CancellationTokenSource();
        request = stop.Token;
        await Send(org, "x", null, ("a.png", Picture("png")));
        Assert.False(lk.DataToken.CanBeCanceled);
    }

    [Fact]
    public async Task Someone_who_only_has_the_recording_learns_how_many_pictures_but_not_which()
    {
        await Send(org, null, null, ("a.png", Picture("png")), ("b.png", Picture("png")));
        var rec = new MeetingRecording { Id = Guid.NewGuid(), RoomKey = "kalosi", Title = "r", EgressId = "E", StartedById = org.Id, MeetingId = meetingId, StartedAt = DateTime.UtcNow, Status = MeetingRecordingStatus.Ready };
        using (var db = t.Verify()) { db.MeetingRecordings.Add(rec); db.MeetingChatMessages.Single().RecordingId = rec.Id; db.SaveChanges(); }
        using var v = t.Verify();
        var line = Assert.Single((await Chat(v).RecordingChatAsync(outsider.Id, admin: true, rec.Id, default))!);
        Assert.Equal((true, 2), (line.TextIsNote, line.ImageCount));
        Assert.Null(line.Images);
    }
}
