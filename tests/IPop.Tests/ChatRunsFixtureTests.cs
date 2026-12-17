using System.Text.RegularExpressions;
using Bunit;
using IPop.Application.Chat;
using IPop.Web.Components.Chat;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Golden markup for tests/chat-message-runs.browser.cjs: the REAL ChatMessageList/ChatMessageRow/MessageBubble output for a fixed
/// conversation, so the browser test checks the break rules (other sender, 10 min, new day, system row) on what Blazor renders,
/// not on a hand-written copy. A mismatch means the markup changed: review it, then regenerate with
///   UPDATE_CHAT_RUNS_FIXTURE=1 dotnet test tests/IPop.Tests --filter ChatRunsFixtureTests
public class ChatRunsFixtureTests
{
    [Theory]
    [InlineData("group")]
    [InlineData("dm")]
    [InlineData("thread")]
    [InlineData("group-admin")]
    [InlineData("people")]
    public void Rendered_markup_matches_the_browser_fixture(string roomType)
    {
        var actual = roomType == "people" ? RenderPeople() : Render(roomType == "dm" ? "dm" : "group", withThread: roomType == "thread", admin: roomType == "group-admin");
        var path = Path.Combine(RepoRoot(), "tests", "fixtures", $"chat-runs-{roomType}.html");
        if (Environment.GetEnvironmentVariable("UPDATE_CHAT_RUNS_FIXTURE") == "1")
        {
            File.WriteAllText(path, actual + "\n");
            return;
        }
        Assert.True(File.Exists(path), $"missing {path}; run with UPDATE_CHAT_RUNS_FIXTURE=1");
        Assert.Equal(File.ReadAllText(path).Trim(), actual);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static DateTime At(int day, int hour, int minute, int second = 0) =>
        new DateTime(2026, 12, day, hour, minute, second, DateTimeKind.Local).ToUniversalTime();

    /// Answers GET /api/chat/messages/{id}/thread with two replies (what ThreadPanel loads); every other request is 404.
    private sealed class ThreadHandler(Func<MessageDto[]> replies) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/thread", StringComparison.Ordinal))
            {
                var items = replies();
                var json = System.Text.Json.JsonSerializer.Serialize(new PagedResult<MessageDto>(items, items.Length, 1, 50),
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"), RequestMessage = request });
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { RequestMessage = request });
        }
    }

    private static string Render(string roomType, bool withThread = false, bool admin = false)
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        MessageDto[] threadReplies = [];
        HttpClient Http() => new(new ThreadHandler(() => threadReplies)) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(Http(), ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth, System.Text.Json.JsonSerializer.Deserialize<DirectoryEmployeeDto>(
            $$"""{"nik":"U0","name":"Me","userId":"{{ChatTestIds.Of("U0")}}"}""", new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        var chat = new ChatState(auth, Http());
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(new ChatAttachments(auth, Http(), ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(sp => new IPop.Web.Services.MediaStream(sp.GetRequiredService<AuthState>(), Http()));
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<IPop.Web.Services.PeopleLinks>();
        ctx.Services.AddScoped<IPop.Web.Services.CalendarLinks>();

        // What the server sends: Department to everyone; Position only to an Admin viewer (admin fixture). Dimas has neither, so his runs
        // carry no line and no empty space. Hendra's Department is long on purpose (one line, ellipsis).
        MemberDto M(string nik, string name, string role, string? position = null, string? department = null) => new(
            ChatTestIds.Of(nik), nik, name, role, "on", null, admin ? position : null, department);
        var room = new ChatRoomDto(new Guid(900, 0, 0, new byte[8]), roomType, roomType == "group" ? "Line 2 Daily" : null, null, 4, 2,
            [M("U0", "Me", "member", "Operator", "Production"), M("U1", "Rina Kartika", "member", "Supervisor", "Production"), M("U2", "Dimas Prasetyo", "member"),
             M("U3", "Hendra Wijaya", "owner", "Asst. Manager 1", "ICT")], "member", []);
        typeof(ChatState).GetProperty(nameof(ChatState.ActiveRoom))!.SetValue(chat, room);

        var photo = new AttachmentDto(new Guid(801, 0, 0, new byte[8]), "line2.jpg", 2048, "image/jpeg", "/thumb/1.jpg");
        var photo2 = new AttachmentDto(new Guid(802, 0, 0, new byte[8]), "layout.jpg", 2048, "image/jpeg", "/thumb/2.jpg");
        var seq = 0;
        MessageDto Msg(string nik, string name, DateTime at, string text, string type = "text", AttachmentDto? a = null, ReplyPreviewDto? rp = null) => new(
            new Guid(++seq, 0, 0, new byte[8]), room.Id, ChatTestIds.Of(nik), name, nik, type, text, at, null, false, null,
            rp is null ? null : new Guid(700, 0, 0, new byte[8]), rp, null, 0, null, a is null ? [] : [a], [], [], false, new Guid(1000 + seq, 0, 0, new byte[8]));
        // Ids 1..17 in order; tests/chat-message-runs.browser.cjs names each one's expected head and why.
        var msgs = new List<MessageDto>
        {
            Msg("U1", "Rina Kartika", At(1, 16, 0), "Line 2 downtime report is ready."),                      // 1 first run
            Msg("U1", "Rina Kartika", At(1, 16, 1), "Uploading the photos now."),                             // 2 continues
            Msg("U1", "Rina Kartika", At(1, 16, 3), "(attachment)", a: photo),                                // 3 continues (picture)
            Msg("U2", "Dimas Prasetyo", At(1, 16, 6), "Thanks, forwarding to maintenance.", rp: new ReplyPreviewDto("Rina Kartika", "Photo")), // 4 other sender
            Msg("U2", "Dimas Prasetyo", At(1, 16, 14), "Rina, is the conveyor back up?"),                     // 5 8 min later: continues
            Msg("U0", "Me", At(1, 16, 15), "Approved, please proceed."),                                      // 6 own
            Msg("U0", "Me", At(1, 16, 15, 30), "I'll let the plant manager know."),                           // 7 own, continues
            Msg("U1", "Rina Kartika", At(1, 16, 16), "Yes, running since 16:30."),                            // 8 other sender
            Msg("U1", "Rina Kartika", At(1, 16, 29), "Spare belt arrives Monday."),                           // 9 13 min later: breaks
            Msg("U1", "Rina Kartika", At(2, 8, 0), "Morning all."),                                           // 10 next day: breaks
            Msg("U1", "Rina Kartika", At(2, 8, 1), "Meeting moved to 10:00, Room B."),                        // 11 continues
            Msg("U3", "Hendra Wijaya", At(2, 8, 2), "Hendra Wijaya added Bayu Pratnaya", "system"),           // 12 system row
            Msg("U3", "Hendra Wijaya", At(2, 8, 3), "(attachment)", a: photo2),                               // 13 after a system row: picture opens a run
            Msg("U3", "Hendra Wijaya", At(2, 8, 3, 30), "Layout for the new line, please review before 10."), // 14 continues
            Msg("U1", "Rina Kartika", At(2, 8, 5), "Noted, will review.", rp: new ReplyPreviewDto("Hendra Wijaya", "Layout for the new line, please review...")), // 15 reply
            Msg("U2", "Dimas Prasetyo", At(2, 8, 6), "🎉"),                                                   // 16 jumbo emoji opens a run
            Msg("U2", "Dimas Prasetyo", At(2, 8, 7), "Plain thanks"),                                         // 17 continues
        };
        // Thread fixture: message 1 has its thread open (ThreadPanel inside the row), two replies from other people.
        if (withThread)
            threadReplies =
            [
                Msg("U2", "Dimas Prasetyo", At(1, 16, 5), "Seen, checking the belt now. If the spare is not in the store I will ask purchasing to expedite it, so the line is not down over the weekend."),
                Msg("U3", "Hendra Wijaya", At(1, 16, 7), "Thanks, keep me posted."),
            ];
        var cut = ctx.Render<ChatMessageList>(p => p
            .Add(c => c.RoomId, room.Id).Add(c => c.Room, room).Add(c => c.Messages, msgs).Add(c => c.CurrentUserId, ChatTestIds.Of("U0"))
            .Add(c => c.ExpandedThreadId, withThread ? msgs[0].Id : null)
            .Add(c => c.FormatDateSep, dt => dt.ToLocalTime().Day == 1 ? "Yesterday" : "Today"));
        if (withThread) cut.WaitForAssertion(() => Assert.Contains("thread-reply", cut.Markup), TimeSpan.FromSeconds(5));
        return Normalize(cut.Markup);
    }

    /// DM header sub-line and Group info > Members rows, for a normal user and for an Admin viewer (what the server sends each of them:
    /// Position only to the Admin). tests/chat-message-runs.browser.cjs wraps each case in the real header / drawer structure.
    private static string RenderPeople()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddScoped<PhotoViewerState>();
        var html = new System.Text.StringBuilder();
        MemberDto M(int n, string name, string role, string? status, string? position, string? department, bool admin) => new(
            ChatTestIds.Of($"U{n}"), $"U{n}", name, role, status, null, admin ? position : null, department);
        foreach (var admin in new[] { false, true })
        {
            var who = admin ? "admin" : "user";
            var members = new[]
            {
                M(3, "Hendra Wijaya", "owner", "on", "Asst. Manager 1", "ICT", admin),
                M(1, "Rina Kartika", "admin", "away", "Supervisor", "Production", admin),
                M(2, "Dimas Prasetyo", "member", "on", null, null, admin),                                  // nothing to show: no line, no space
                M(4, "Bayu Pratnaya", "member", "busy", "Senior Supervisor Production Planning & Inventory Control", "PPIC", admin),   // long
                M(5, "Eka Ratnaningsih", "member", "off", "QC Inspector", null, admin),                    // Position without a Department (admin only)
            };
            foreach (var m in members)
            {
                var line = ctx.Render<DmStatusLine>(p => p.Add(c => c.Status, m.PresenceStatus).Add(c => c.Presence, m.PresenceStatus switch { "on" => "Online", "away" => "Away", "busy" => "Busy", _ => "Last seen 5 min ago" })
                    .Add(c => c.JobLine, ChatJobLine.Of(m)));
                html.Append($"<div data-case=\"dm-{who}-{m.Nik}\">{line.Markup}</div>");
            }
            var rows = string.Concat(members.Select(m => ctx.Render<MemberRow>(p => p.Add(c => c.Member, m).Add(c => c.CurrentUserId, ChatTestIds.Of("U1")).Add(c => c.CurrentUserRole, "member")).Markup));
            html.Append($"<div data-case=\"members-{who}\">{rows}</div>");
        }
        return Normalize(html.ToString());
    }

    /// Removes what is not layout: Blazor event ids, whitespace runs, and the image tile's load state (a failed or pending
    /// thumbnail fetch must not change the fixture), which becomes one fixed tile.
    private static string Normalize(string html)
    {
        html = Regex.Replace(html, @"<button type=""button"" class=""media-tile img-tile landscape[^""]*""[\s\S]*?</button>",
            @"<button type=""button"" class=""media-tile img-tile landscape"" data-fixture-image></button>");
        html = Regex.Replace(html, @" blazor:[A-Za-z:]+(=""[^""]*"")?", "");
        html = Regex.Replace(html, @"\s+", " ");
        return Regex.Replace(html, @">\s+<", "><").Trim();
    }
}
