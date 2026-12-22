using System.Text.RegularExpressions;
using Bunit;
using IPop.Application.Chat;
using IPop.Application.MeetingRooms;
using IPop.Application.Search;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Tickets;
using IPop.Web.Components.Calls;
using IPop.Web.Components.Chat;
using IPop.Web.Components.HubUi;
using IPop.Web.Components.Meetings;
using IPop.Web.Components.Search;
using IPop.Web.Models;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Nobody is called by an initial ("A." for "A. Mu'in Syahputra") outside the Directory either: every module names people through
/// PersonName.First. The rule itself is covered by PersonNameTests; here, that each place uses it.
[Collection("AvatarPhotos")]
public partial class PersonFirstNameModulesTests
{
    public static TheoryData<string, string> People => new()
    {
        { "A. Mu'in Syahputra", "Mu'in" },
        { "A MUIN SYAHPUTRA", "Muin" },
        { "' AHMAD FAUZI", "Ahmad" },
        { "'IZZUDDIN AL FARUQ", "'Izzuddin" },
    };

    private static readonly Guid Me = Guid.NewGuid(), Other = Guid.NewGuid();

    private static BunitContext Context()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddScoped<PhotoViewerState>();
        return ctx;
    }

    [Theory, MemberData(nameof(People))]
    public void Calls_group_call_label(string name, string first) =>
        Assert.Equal($"Call with {first}, Beny", CallService.AdHocLabel([name, "Beny"]));

    [Theory, MemberData(nameof(People))]
    public void Calls_rooms_board_says_who_shares(string name, string first)
    {
        var room = new MeetingRoomDto("toraja", "Toraja", 20, true, true, [new MeetingRoomPerson(Other, name, true, false)],
            null, null, null, MeetingRoomAccess.Free, null, []);
        using var ctx = BookingSheetTests.Context(new BookingSheetTests.Api());
        var cut = ctx.Render<RoomsTodayBoard>(p => p.Add(c => c.Rooms, new[] { room }));
        Assert.EndsWith($"· {first} is sharing a screen", cut.Instance.StatusText(room, DateTime.Today).Sub);
    }

    [Theory, MemberData(nameof(People))]
    public void Chat_leave_strip(string name, string first)
    {
        MemberDto Member(Guid id, string n, string status) => new(id, "U", n, "member", status, null, null, "ICT");
        var room = new ChatRoomDto(Guid.NewGuid(), "dm", null, null, 2, 1, [Member(Me, "Me", "on"), Member(Other, name, "leave")], "member", []);
        using var ctx = Context();
        var cut = ctx.Render<DmLeave>(p => p.Add(c => c.Room, room).Add(c => c.CurrentUserId, Me).Add(c => c.Strip, true));
        Assert.Equal($"{first} is on leave", cut.Find(".lv-strip b").TextContent);
    }

    [Theory, MemberData(nameof(People))]
    public void Meetings_scheduled_list_organizer(string name, string first)
    {
        var start = DateTime.UtcNow.AddDays(1);
        var m = new MeetingInfo(Guid.NewGuid(), "Weekly", start, start.AddHours(1), null, "Online", null, Other, name, "N1", "aktif",
            [new(Other, name, "N1", true, "accept", null), new(Me, "Me", "N2", true, "pending", null)], 1, 0, 0, 1,
            "pending", null, "meeting-x", null, 10, null, "voice", null);
        using var ctx = BookingSheetTests.Context(new BookingSheetTests.Api());
        var cut = ctx.Render<ScheduledList>(p => p.Add(c => c.Meetings, new List<MeetingInfo> { m }).Add(c => c.Me, Me));
        Assert.EndsWith(first, cut.Find(".mk-org").TextContent);
        Assert.DoesNotContain(name, cut.Find(".mk-org").TextContent);
    }

    [Theory, MemberData(nameof(People))]
    public void Meetings_detail_organizer(string name, string first) => Assert.Equal(first, MeetingDetailModel.FirstName(name));

    [Fact]
    public void Meetings_detail_organizer_is_capitalised() => Assert.Equal("Yudi", MeetingDetailModel.FirstName("yudi arta"));

    [Theory, MemberData(nameof(People))]
    public void Tickets_notification_text(string name, string first)
    {
        Assert.Equal($"{first}: “Halo”", TicketNotificationText.ChatSentence(name, "Halo", 1));
        Assert.Null(TicketNotificationText.FirstName("  "));
    }

    [Theory, MemberData(nameof(People))]
    public void Hub_first_name(string name, string first) => Assert.Equal(first, HubText.First(name));

    [Theory, MemberData(nameof(People))]
    public void Notifications_reply_placeholder(string name, string first)
    {
        Assert.Equal($"Reply to {first}…", Notifications.ReplyPlaceholder(Row("mention", "mention.created", "You were mentioned", name)));
        Assert.Equal($"Reply to {first}…", Notifications.ReplyPlaceholder(Row("chat", "chat.message", $"{name} · 3 new messages", name)));
    }

    [Fact]   // a group row is titled with the room's name, which is not a person's
    public void Notifications_reply_placeholder_keeps_a_group_name_as_written() =>
        Assert.Equal("Reply to ICT…", Notifications.ReplyPlaceholder(Row("chat", "chat.message", "ICT SANTOS", "A. Mu'in Syahputra")));

    private static Notifications.NotificationItemDto Row(string category, string eventType, string title, string actor) =>
        new(Guid.NewGuid(), "info", title, "Halo", null, DateTime.UtcNow, false, "normal", null, null)
        { Category = category, EventType = eventType, ActorName = actor };

    [Theory, MemberData(nameof(People))]
    public void Search_frequent_people(string name, string first)
    {
        using var ctx = Context();
        var cut = ctx.Render<SearchStart>(p => p.Add(c => c.Frequent, [new FrequentContactDto(Other, name, "AM", "#000", null, "on", "k")]));
        Assert.Equal(first, cut.Find(".gs-ppl-n").TextContent);
    }

    /// The places above are the ones that render alone; this covers the rest and the next one: taking the first word of a text by hand
    /// is how the initials came back in each module.
    [Fact]
    public void No_module_takes_the_first_word_of_a_name_by_hand()
    {
        string[] notNames =
        [
            "detail[4..].Split(' ', 2)[0]",            // AndroidReleaseAdminEndpoints: version in an audit line
            "title.Split(' ', 2)[0]",                  // TicketService: count in a title
            "p.Name.Split(' ')[0].ToLowerInvariant()", // PracticeSandbox: sample e-mail address
            "Name.Split(' ', 2)[0] is { Length: > 2 }", // DashboardPhone: already falls back to the whole name
            "RowTitle(n).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()", // Notifications: a group's name
        ];
        var src = Path.Combine(RepoRoot(), "src");
        var hits = System.IO.Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs") || f.EndsWith(".razor"))
            .Select(f => (Path: Path.GetRelativePath(src, f).Replace('\\', '/'), Full: f))
            // The Notifier is its own Windows app with its own release and no reference to IPop.Application.
            .Where(f => !f.Path.StartsWith("IPop.Notifier/") && !f.Path.Contains("/obj/") && !f.Path.Contains("/bin/"))
            .SelectMany(f => File.ReadLines(f.Full).Select((line, i) => (f.Path, Line: i + 1, Text: line)))
            .Where(l => FirstWord().IsMatch(l.Text) && !notNames.Any(l.Text.Contains))
            .Select(l => $"{l.Path}:{l.Line}");
        Assert.Empty(hits);
    }

    [GeneratedRegex("""Split\((' '|" ")[^)]*\)\s*(\[0\]|\.First(OrDefault)?\(\))""")]
    private static partial Regex FirstWord();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
