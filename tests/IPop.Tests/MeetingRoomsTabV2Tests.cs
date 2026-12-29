using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Application.MeetingRooms;
using IPop.Web.Components.Calendar;
using IPop.Web.Components.Calls;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Meeting rooms v2 (Task 8): booking-only room cards, Use now, Enter with password, recording delete and the player with
/// its chat, and the room password box in Calendar.
[Collection("AvatarPhotos")]
public class MeetingRoomsTabV2Tests
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private static string Hm(DateTime utc) => utc.ToLocalTime().ToString("HH:mm");

    private static MeetingRoomDto Room(string key, string name, string access, MeetingRoomBookingDto? now = null, MeetingRoomBookingDto? next = null,
        int people = 0) =>
        new(key, name, 20, true, true, Enumerable.Range(1, people).Select(i => new MeetingRoomPerson(Guid.NewGuid(), $"Person {i}", false, false)).ToList(),
            now, next, null, access);

    private static MeetingRoomBookingDto Booking(string title, DateTime start, DateTime end, string? organizer = "Sari Ayu", bool mine = false) =>
        new(Guid.NewGuid(), title, start, end, organizer, mine);

    private static readonly DateTime LockedStart = Now.AddMinutes(-20), LockedEnd = Now.AddMinutes(70);
    private static readonly DateTime SoonStart = Now.AddMinutes(6);
    private static readonly DateTime NextStart = Now.AddMinutes(150);
    private static bool NextIsToday => NextStart.ToLocalTime().Date == DateTime.Now.Date;

    private static List<MeetingRoomDto> Rooms() =>
    [
        Room("robusta", "Robusta", "free", next: Booking("Weekly ICT sync", NextStart, NextStart.AddHours(1))),
        Room("arabika", "Arabika", "invited", now: Booking("Production review", Now.AddMinutes(-10), Now.AddMinutes(50)), people: 6),
        Room("kalosi", "Kalosi", "locked", now: Booking("Secret board talk", LockedStart, LockedEnd, organizer: null), people: 4),
        Room("kapal-api", "Kapal Api", "starting", now: Booking("HR town hall", SoonStart, SoonStart.AddHours(1), "Hendra")),
        Room("toraja", "Toraja", "free"),
    ];

    // ---------------------------------------------------------------- card states

    [Fact]
    public void Cards_follow_the_viewers_access()
    {
        using var ctx = Context(new Api { RoomList = Rooms() });
        var cut = ctx.Render<MeetingRoomsTab>(Slow);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));
        var t = cut.FindAll(".mrt-room-row");

        // free → Use now and "Free now · until HH:mm" when the next booking is today
        Assert.Equal("Use now", t[0].QuerySelector(".mrt-act")!.TextContent.Trim());
        Assert.StartsWith("Free now", t[0].QuerySelector(".cx-stat")!.TextContent.Trim());
        if (NextIsToday) Assert.Contains($"until {Hm(NextStart)}", t[0].QuerySelector(".cx-stat")!.TextContent);
        Assert.Equal("Free now", t[4].QuerySelector(".cx-stat")!.TextContent.Trim());

        // invited → Join, "In use · until HH:mm · 6 of 20"
        Assert.Equal("Join", t[1].QuerySelector(".mrt-act")!.TextContent.Trim());
        Assert.Contains("6 of 20", t[1].QuerySelector(".cx-stat")!.TextContent);

        // locked → Password action and the booked time; never the title
        Assert.Equal("Passcode", t[2].QuerySelector(".mrt-act")!.TextContent.Trim());
        Assert.Equal("Enter Kalosi with the passcode", t[2].QuerySelector(".mrt-act")!.GetAttribute("aria-label"));
        Assert.Contains($"until {Hm(LockedEnd)}", t[2].TextContent);
        Assert.Contains("4 of 20", t[2].TextContent);
        Assert.DoesNotContain("Secret", cut.Markup);

        // starting → Starts HH:mm + Join early
        Assert.Equal($"Starts {Hm(SoonStart)}", t[3].QuerySelector(".cx-stat")!.TextContent.Trim());
        Assert.Equal("Join early", t[3].QuerySelector(".mrt-act")!.TextContent.Trim());
    }

    // ---------------------------------------------------------------- password sheet

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "wrong_password", "That passcode isn’t right.", true)]
    [InlineData(HttpStatusCode.Forbidden, "not_invited", "You’re no longer invited to this meeting. Ask the organizer to invite you again.", false)]
    [InlineData(HttpStatusCode.TooManyRequests, "too_many_attempts", "Too many tries. Wait a few minutes and try again.", false)]
    [InlineData(HttpStatusCode.Conflict, "no_booking", "This room isn’t booked. Use it now or book it first.", false)]
    public void Enter_with_password_posts_the_digits_and_maps_errors_inline(HttpStatusCode status, string code, string message, bool cleared)
    {
        var api = new Api { RoomList = Rooms() };
        api.JoinAnswers.Enqueue((status, $$"""{"code":"{{code}}"}"""));
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingRoomsTab>(Slow);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));

        cut.FindAll(".mrt-room-row")[2].QuerySelector(".mrt-act")!.Click();
        var sheet = cut.Find(".mrt-sheet");
        Assert.Equal("Kalosi is booked", sheet.QuerySelector("#mrt-sheet-t")!.TextContent);
        Assert.Contains($"Booked {Hm(LockedStart)}–{Hm(LockedEnd)}", sheet.TextContent);
        Assert.True(cut.Find(".mrt-pin-go").HasAttribute("disabled"));

        cut.Find(".mrt-pin-in").Input("48a2 917");
        // OnPin awaits JS when it filters the input, so the re-render can land after Input returns (CI flake).
        cut.WaitForAssertion(() => Assert.Equal("482917", cut.Find(".mrt-pin-in").GetAttribute("value")));
        cut.WaitForAssertion(() => Assert.Equal(["4", "8", "2", "9", "1", "7"], cut.FindAll(".mrt-pin span").Select(s => s.TextContent).ToArray()));
        cut.Find(".mrt-pin-go").Click();

        cut.WaitForAssertion(() => Assert.Equal(message, cut.Find(".mrt-pin-err").TextContent.Trim()));
        Assert.Equal(["kalosi"], api.Joins);
        Assert.Equal("482917", JsonDocument.Parse(api.JoinBodies.Single()).RootElement.GetProperty("password").GetString());
        cut.WaitForAssertion(() => Assert.Equal(cleared ? "" : "482917", cut.Find(".mrt-pin-in").GetAttribute("value")));
    }

    [Fact]
    public void Join_answered_with_password_required_opens_the_password_sheet()
    {
        var api = new Api { RoomList = Rooms() };
        api.JoinAnswers.Enqueue((HttpStatusCode.Forbidden, """{"code":"password_required"}"""));
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingRoomsTab>(Slow);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));

        cut.FindAll(".mrt-room-row")[1].QuerySelector(".mrt-act")!.Click();   // invited a second ago, removed since
        cut.WaitForAssertion(() => Assert.Equal("Arabika is booked", cut.Find("#mrt-sheet-t").TextContent));
        Assert.Equal("", JsonOrEmpty(api.JoinBodies.Single()));             // the plain Join sent no password
        Assert.Empty(cut.FindAll(".mrt-pin-err"));
    }

    [Fact]
    public void Plain_join_without_a_booking_shows_the_booking_toast()
    {
        var api = new Api { RoomList = Rooms() };
        api.JoinAnswers.Enqueue((HttpStatusCode.Conflict, """{"code":"no_booking"}"""));
        using var ctx = Context(api);
        var toasts = ctx.Services.GetRequiredService<ToastService>();
        var cut = ctx.Render<MeetingRoomsTab>(Slow);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));
        cut.FindAll(".mrt-room-row")[1].QuerySelector(".mrt-act")!.Click();
        cut.WaitForAssertion(() => Assert.Contains(toasts.Active, t => t.Message == "This room isn’t booked. Use it now or book it first."));
    }

    // ---------------------------------------------------------------- Use now

    // v3: Use now and Book open the one booking sheet (BookingSheetTests covers the sheet itself).

    [Fact]
    public void Use_now_opens_the_booking_sheet_and_books_then_joins_with_endAt()
    {
        var api = new Api { RoomList = Rooms() };
        api.UseNowAnswers.Enqueue((HttpStatusCode.OK, $$"""{"meetingId":"{{Guid.NewGuid()}}","join":null}"""));
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingRoomsTab>(Morning);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));

        cut.FindAll(".mrt-room-row")[4].QuerySelector(".mrt-act")!.Click();
        cut.WaitForAssertion(() => Assert.Equal("Book and join", cut.Find(".sheet2 .bs-go").TextContent.Trim()));
        Assert.Equal("Book Toraja", cut.Find("#bs-title").TextContent);
        Assert.Empty(cut.FindAll(".mrt-seg3"));                                      // the 30/60/90 dialog is gone
        Assert.NotNull(cut.Find(".sheet2 .ip"));                                      // the invite picker

        cut.Find(".bs-title").Input("Quick sync");
        cut.Find(".bs-go").Click();

        cut.WaitForAssertion(() => Assert.Equal(["toraja"], api.Joins));
        var body = JsonDocument.Parse(api.UseNowBodies.Single()).RootElement;
        Assert.True(body.TryGetProperty("endAt", out _));
        Assert.False(body.TryGetProperty("minutes", out _));
        Assert.Equal("Quick sync", body.GetProperty("title").GetString());
        Assert.Equal(0, body.GetProperty("attendeeNiks").GetArrayLength());
        Assert.Equal(["toraja"], api.UseNowRooms);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".sheet2")));
    }

    [Fact]
    public void Use_now_refused_with_max_minutes_shortens_the_booking_in_the_sheet()
    {
        var api = new Api { RoomList = Rooms() };
        api.UseNowAnswers.Enqueue((HttpStatusCode.Conflict, """{"code":"room_booked","maxMinutes":25}"""));
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingRoomsTab>(Morning);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));
        cut.FindAll(".mrt-room-row")[4].QuerySelector(".mrt-act")!.Click();
        cut.WaitForAssertion(() => Assert.False(cut.Find(".bs-go").HasAttribute("disabled")));
        cut.Find(".bs-go").Click();

        cut.WaitForAssertion(() => Assert.Contains("The next booking starts soon.", cut.Find(".bs-err").TextContent));
        Assert.Equal("25 min", cut.Find(".durt").TextContent.Trim());
        Assert.Empty(api.Joins);
    }

    [Fact]
    public void Use_now_refused_without_room_left_says_so_and_does_not_join()
    {
        var api = new Api { RoomList = Rooms() };
        api.UseNowAnswers.Enqueue((HttpStatusCode.Conflict, """{"code":"room_booked","maxMinutes":null}"""));
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingRoomsTab>(Morning);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));
        cut.FindAll(".mrt-room-row")[4].QuerySelector(".mrt-act")!.Click();
        cut.WaitForAssertion(() => Assert.False(cut.Find(".bs-go").HasAttribute("disabled")));
        cut.Find(".bs-go").Click();
        cut.WaitForAssertion(() => Assert.Equal("Someone just booked this room. Pick another room or book a later time.", cut.Find(".bs-err").TextContent.Trim()));
        Assert.Empty(api.Joins);
    }

    [Fact]
    public void A_free_slot_opens_the_quick_sheet_and_change_date_opens_the_full_sheet_on_the_same_start()
    {
        var api = new Api { RoomList = Rooms() };
        using var ctx = Context(api);
        var nineAm = DateTime.Today.AddHours(9).ToUniversalTime();           // a fixed morning, so free slots exist at any hour
        var cut = ctx.Render<MeetingRoomsTab>(p => { Slow(p); p.Add(c => c.Now, nineAm); });
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".mrt-room-row")[4].QuerySelectorAll(".cx-slot")));
        var slot = cut.FindAll(".mrt-room-row")[4].QuerySelectorAll(".cx-slot").First();
        var label = slot.GetAttribute("data-t")!;                     // "Book 10:00–10:30"
        slot.Click();
        cut.WaitForAssertion(() => Assert.Equal("Book Toraja", cut.Find("#cx-bk-title").TextContent));
        Assert.Equal(label, cut.Find(".cx-bk-go").TextContent.Trim());
        var nav = ctx.Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>();
        Assert.DoesNotContain("/calendar", nav.Uri);
        cut.Find(".cx-bk-more").Click();
        cut.WaitForAssertion(() => Assert.Equal("Book Toraja", cut.Find("#bs-title").TextContent));
        Assert.Equal("09:00", label[5..10]);
        Assert.Equal("09:00", cut.Find("button.dp-pill.bs-start").TextContent.Trim());
        cut.FindAll(".sh-f .btn.gray").Single(b => b.TextContent.Trim() == "Cancel").Click();
        Assert.Empty(cut.FindAll(".sheet2"));
    }

    // ---------------------------------------------------------------- recordings

    private static MeetingRecordingDto Rec(string title, bool canDelete, int chat = 0, string status = "ready") =>
        new(Guid.NewGuid(), "robusta", "Robusta", title, "Yudi", Now.AddMinutes(-30), 39, 14L * 1024 * 1024, 5, status, Now.AddDays(90), canDelete, chat);

    [Fact]
    public void Recording_rows_show_full_hd_chat_count_and_delete_only_when_allowed()
    {
        var mine = Rec("Robusta · ad-hoc", canDelete: true, chat: 12);
        var other = Rec("Production review", canDelete: false);
        using var ctx = Context(new Api { RoomList = Rooms(), Recordings = [mine, other] });
        var cut = ctx.Render<MeetingRecordings>(p => p.Add(c => c.PollInterval, TimeSpan.FromHours(1)));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".mrt-rec").Count));
        var rows = cut.FindAll(".mrt-rec");
        var a = rows.Single(r => r.TextContent.Contains("ad-hoc"));
        var b = rows.Single(r => r.TextContent.Contains("Production"));
        Assert.Contains("recorded by Yudi · Full HD", a.TextContent);
        Assert.Contains("Robusta, 5 people · 12 chat messages", a.TextContent);
        Assert.DoesNotContain("chat messages", b.TextContent);
        Assert.NotNull(a.QuerySelector("button.mrt-del"));
        Assert.Null(b.QuerySelector("button.mrt-del"));
    }

    [Theory]
    [InlineData(true, "Open the chat in the meeting’s details to see them.")]
    [InlineData(false, "Only people in the meeting can open them.")]
    public void Player_says_pictures_were_sent_and_deleting_keeps_the_chat(bool mayOpen, string hint)
    {
        var rec = Rec("Production", canDelete: true, chat: 3);
        var images = mayOpen ? $$""","images":[{"id":"{{Guid.NewGuid()}}"},{"id":"{{Guid.NewGuid()}}"}]""" : "";
        var api = new Api { RoomList = Rooms(), Recordings = [rec] };
        api.Chat[rec.Id] = "[" + string.Join(",",
            $$"""{"id":"{{Guid.NewGuid()}}","userId":"{{Organizer}}","name":"Budi","text":"Sent 2 pictures. Reload iPop to see them.","sentAt":"2026-12-30T03:00:00Z","kind":"text","offsetSeconds":3,"textIsNote":true,"imageCount":2{{images}}}""",
            $$"""{"id":"{{Guid.NewGuid()}}","userId":"{{Organizer}}","name":"Budi","text":"Look here","sentAt":"2026-12-30T03:01:00Z","kind":"text","offsetSeconds":4,"imageCount":1}""",
            $$"""{"id":"{{Guid.NewGuid()}}","userId":"{{Organizer}}","name":"Budi","text":"Message deleted","sentAt":"2026-12-30T03:02:00Z","kind":"text","offsetSeconds":5,"textIsNote":true,"deleted":true}""") + "]";
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingRecordings>(p => p.Add(c => c.PollInterval, TimeSpan.FromHours(1)));
        cut.WaitForAssertion(() => cut.Find("button.mrt-play"));
        cut.Find("button.mrt-play").Click();
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".mrt-m").Count));
        var lines = cut.FindAll(".mrt-m").Select(l => l.TextContent).ToList();
        Assert.DoesNotContain("Reload", cut.Markup);
        Assert.Contains("Sent 2 pictures" + hint, lines[0]);
        Assert.Contains("Look here", lines[1]);
        Assert.Contains("Sent a picture", lines[1]);
        Assert.Contains("Message deleted", lines[2]);

        cut.Find(".mrt-player .mrt-del").Click();
        var ask = cut.Find(".mrt-alert").TextContent;
        Assert.DoesNotContain("and its chat", ask);
        Assert.Contains("The chat stays in the meeting’s details until 30 days after the meeting.", ask);
    }

    [Fact]
    public void Delete_asks_first_then_deletes_for_everyone_and_removes_the_row()
    {
        var rec = Rec("Robusta · ad-hoc", canDelete: true);
        var api = new Api { RoomList = Rooms(), Recordings = [rec] };
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingRecordings>(p => p.Add(c => c.PollInterval, TimeSpan.FromHours(1)));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".mrt-rec")));

        cut.Find(".mrt-rec button.mrt-del").Click();
        Assert.Equal("Delete this recording?", cut.Find(".mrt-alert h3").TextContent);
        Assert.Contains("“Robusta · ad-hoc” will be removed for all 5 people who were in the meeting.", cut.Find(".mrt-alert").TextContent);
        var buttons = cut.FindAll(".mrt-alert-actions button");
        Assert.Equal(["Cancel", "Delete for everyone"], buttons.Select(b => b.TextContent.Trim()).ToArray());
        Assert.Contains("mrt-danger", buttons[1].ClassName);

        buttons[0].Click();
        Assert.Empty(cut.FindAll(".mrt-alert"));
        Assert.Empty(api.Deletes);

        cut.Find(".mrt-rec button.mrt-del").Click();
        cut.Find(".mrt-alert-actions .mrt-danger").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".mrt-rec")));
        Assert.Equal([rec.Id], api.Deletes);
        Assert.Empty(cut.FindAll(".mrt-alert"));
    }

    [Fact]
    public void Delete_while_still_recording_says_stop_first_and_keeps_the_row()
    {
        var rec = Rec("Robusta · ad-hoc", canDelete: true);
        var api = new Api { RoomList = Rooms(), Recordings = [rec], DeleteStatus = HttpStatusCode.Conflict };
        using var ctx = Context(api);
        var toasts = ctx.Services.GetRequiredService<ToastService>();
        var cut = ctx.Render<MeetingRecordings>(p => p.Add(c => c.PollInterval, TimeSpan.FromHours(1)));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".mrt-rec")));
        cut.Find(".mrt-rec button.mrt-del").Click();
        cut.Find(".mrt-alert-actions .mrt-danger").Click();
        cut.WaitForAssertion(() => Assert.Contains(toasts.Active, t => t.Message == "Stop the recording first."));
        Assert.Single(cut.FindAll(".mrt-rec"));
    }

    [Fact]
    public void Deleting_the_recording_in_the_player_closes_it_with_a_toast()
    {
        var rec = Rec("Robusta · ad-hoc", canDelete: true);
        var api = new Api { RoomList = Rooms(), Recordings = [rec] };
        using var ctx = Context(api);
        var toasts = ctx.Services.GetRequiredService<ToastService>();
        var cut = ctx.Render<MeetingRecordings>(p => p.Add(c => c.PollInterval, TimeSpan.FromHours(1)));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".mrt-rec")));
        cut.Find("button.mrt-play").Click();
        cut.WaitForAssertion(() => cut.Find(".mrt-player video"));
        Assert.Contains("Full HD 1080p", cut.Find(".mrt-player-bar").TextContent);

        cut.Find(".mrt-player button.mrt-del").Click();
        cut.Find(".mrt-alert-actions .mrt-danger").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".mrt-player")));
        Assert.Contains(toasts.Active, t => t.Message == "This recording was deleted.");
        Assert.Empty(cut.FindAll(".mrt-rec"));
    }

    [Fact]
    public void Player_shows_the_meeting_chat_and_a_timestamp_seeks_the_video()
    {
        var rec = Rec("Production review", canDelete: false, chat: 3);
        var api = new Api { RoomList = Rooms(), Recordings = [rec] };
        api.Chat[rec.Id] = $$"""
            [{"id":"{{Guid.NewGuid()}}","userId":"{{Guid.Empty}}","name":"","text":"Budi started recording","sentAt":"2026-10-12T03:00:00Z","kind":"system","offsetSeconds":0},
             {"id":"{{Guid.NewGuid()}}","userId":"{{Guid.NewGuid()}}","name":"Sari Ayu","text":"Can everyone see?","sentAt":"2026-10-12T03:00:12Z","kind":"text","offsetSeconds":12},
             {"id":"{{Guid.NewGuid()}}","userId":"{{Guid.NewGuid()}}","name":"<b>Budi</b>","text":"Sheet: https://ipop.santos.co.id/files/x. javascript:alert(1)","sentAt":"2026-10-12T03:01:15Z","kind":"text","offsetSeconds":3735}]
            """;
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingRecordings>(p => p.Add(c => c.PollInterval, TimeSpan.FromHours(1)));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".mrt-rec")));
        cut.Find("button.mrt-play").Click();

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".mrt-side-chat .mrt-ts").Count));
        Assert.Equal("Chat during the meeting", cut.Find(".mrt-side-chat h4").TextContent.Trim());
        Assert.Contains("Budi started recording", cut.Find(".mrt-side-chat .mrt-sysm").TextContent);
        var ts = cut.FindAll(".mrt-side-chat .mrt-ts");
        Assert.Equal(["00:12", "1:02:15"], ts.Select(x => x.TextContent.Trim()).ToArray());
        var budi = cut.FindAll(".mrt-side-chat .mrt-m")[1];
        Assert.Contains("<b>Budi</b>", budi.TextContent);                       // names and text are plain text
        Assert.Empty(budi.QuerySelectorAll("b b"));
        var link = Assert.Single(budi.QuerySelectorAll("a"));
        Assert.Equal("https://ipop.santos.co.id/files/x", link.GetAttribute("href"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));

        ts[1].Click();
        var seek = Assert.Single(ctx.JSInterop.Invocations["ipopRooms.seek"]);
        Assert.Equal(3735, Convert.ToInt32(seek.Arguments[1]));
    }

    [Fact]
    public void Player_without_chat_has_no_side_panel()
    {
        var rec = Rec("Production review", canDelete: false);
        using var ctx = Context(new Api { RoomList = Rooms(), Recordings = [rec] });
        var cut = ctx.Render<MeetingRecordings>(p => p.Add(c => c.PollInterval, TimeSpan.FromHours(1)));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".mrt-rec")));
        cut.Find("button.mrt-play").Click();
        cut.WaitForAssertion(() => cut.Find(".mrt-player video"));
        Assert.Empty(cut.FindAll(".mrt-side-chat"));
        Assert.Empty(cut.FindAll(".mrt-player button.mrt-del"));
    }

    // ---------------------------------------------------------------- Calendar password box

    private static readonly Guid Organizer = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Attendee = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid Outsider = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Theory]
    [InlineData("organizer", true, true)]
    [InlineData("attendee", true, false)]
    [InlineData("outsider", false, false)]
    public void Calendar_password_box_shows_for_organizer_and_attendees_and_new_password_only_for_the_organizer(string who, bool box, bool regenerate)
    {
        var meetingId = Guid.NewGuid();
        var api = new Api();
        var me = who switch { "organizer" => Organizer, "attendee" => Attendee, _ => Outsider };
        // The API sends the password only to the organizer and attendees (MeetingDto.RoomPassword).
        api.Meetings[meetingId] = $$"""{"id":"{{meetingId}}","organizerId":"{{Organizer}}","roomPassword":{{(who == "outsider" ? "null" : "\"482917\"")}}}""";
        using var ctx = Context(api, me);
        var cut = ctx.Render<CalendarRoomPassword>(p => p
            .Add(c => c.MeetingId, meetingId).Add(c => c.Location, "SJA Hall · Toraja").Add(c => c.MeetingStatus, "scheduled"));

        if (!box)
        {
            cut.WaitForAssertion(() => Assert.Equal(1, api.MeetingGets));
            Assert.Empty(cut.FindAll(".minv"));
            return;
        }
        // Meeting rooms 10, PR B: the Invite panel took the place of the passcode box.
        cut.WaitForAssertion(() => Assert.Equal("482 917", cut.FindAll(".minv-kv b")[1].TextContent.Trim()));
        Assert.NotNull(cut.Find(".minv-copy"));
        // Meeting rooms 10: the organizer's Host controls replace the old "New password" button.
        Assert.Equal(regenerate, cut.FindAll(".mhc").Count == 1);
        Assert.Empty(cut.FindAll("button[title='New password']"));
        Assert.Contains("Invited people don’t need the passcode.", cut.Markup);
    }

    [Theory]
    [InlineData("Lantai 3", "scheduled")]
    [InlineData("SJA Hall · Toraja", "cancelled")]
    public void Calendar_password_box_is_not_asked_for_outside_hall_rooms_or_for_cancelled_meetings(string location, string status)
    {
        var meetingId = Guid.NewGuid();
        var api = new Api();
        api.Meetings[meetingId] = $$"""{"id":"{{meetingId}}","organizerId":"{{Organizer}}","roomPassword":"482917"}""";
        using var ctx = Context(api, Organizer);
        var cut = ctx.Render<CalendarRoomPassword>(p => p
            .Add(c => c.MeetingId, meetingId).Add(c => c.Location, location).Add(c => c.MeetingStatus, status));
        Thread.Sleep(100);
        Assert.Equal(0, api.MeetingGets);
        Assert.Empty(cut.FindAll(".minv"));
    }

    [Fact]
    public void Calendar_copy_and_change_passcode_after_confirming()
    {
        var meetingId = Guid.NewGuid();
        var api = new Api();
        api.Meetings[meetingId] = $$"""{"id":"{{meetingId}}","organizerId":"{{Organizer}}","roomPassword":"482917","meetingCode":"482193706"}""";
        api.NewPassword = "105330";
        using var ctx = Context(api, Organizer);
        ctx.JSInterop.Setup<bool>("ipopLinks.copy", _ => true).SetResult(true);
        var cut = ctx.Render<CalendarRoomPassword>(p => p
            .Add(c => c.MeetingId, meetingId).Add(c => c.Location, "SJA Hall · Toraja").Add(c => c.MeetingStatus, "scheduled"));
        cut.WaitForAssertion(() => cut.Find(".minv-copy"));
        Assert.Contains("482 193 706", cut.Find(".minv-keys").TextContent);

        cut.Find(".minv button[title='Copy passcode']").Click();
        cut.WaitForAssertion(() => Assert.Equal("482917", Assert.Single(ctx.JSInterop.Invocations["ipopLinks.copy"]).Arguments[0]));
        cut.WaitForAssertion(() => Assert.Contains("Passcode copied.", cut.Find(".minv-status").TextContent));

        // Change passcode says what happens first; Cancel changes nothing.
        cut.Find(".mhc .mhc-row .mhc-btn").Click();
        Assert.Contains("The old link and passcode stop working.", cut.Find(".mhc-confirm").TextContent);
        Assert.Contains("People already in the meeting stay connected.", cut.Find(".mhc-confirm").TextContent);
        cut.Find(".mhc-confirm .mhc-btn:not(.primary)").Click();
        Assert.Empty(api.PasswordPosts);

        cut.Find(".mhc .mhc-row .mhc-btn").Click();
        cut.Find(".mhc-confirm .mhc-btn.primary").Click();
        cut.WaitForAssertion(() => Assert.Equal("105 330", cut.FindAll(".minv-kv b")[1].TextContent.Trim()));
        Assert.Equal([meetingId], api.PasswordPosts);
    }

    // ---------------------------------------------------------------- overlay: chat link segments are cached (Task 7 minor)

    [Fact]
    public void Overlay_does_not_re_split_chat_lines_on_every_tick()
    {
        using var ctx = Context(new Api());
        var state = ctx.Services.GetRequiredService<MeetingRoomState>();
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, Organizer.ToString()));
        for (var i = 0; i < 5; i++)
            state.OnRoomChat($$"""{"id":"{{Guid.NewGuid()}}","userId":"{{Attendee}}","name":"Budi","text":"line {{i}} http://a.b/{{i}}","sentAt":"2026-10-12T03:1{{i}}:00Z","kind":"text"}""");
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-chat-btn").Click();
        Assert.Equal(5, cut.FindAll(".mr-chat .mr-m a").Count);
        var first = cut.Instance.SegmentRuns;
        Assert.Equal(5, first);
        for (var i = 0; i < 4; i++) cut.InvokeAsync(() => state.OnRoomPeople([]));   // per-second ticks / speaking updates
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mr-chat .mr-m a").Count));
        Assert.Equal(first, cut.Instance.SegmentRuns);
    }

    // ---------------------------------------------------------------- review fix round 1

    [Fact]
    public void Pin_input_keeps_only_six_digits_in_the_field_and_backspace_follows()
    {
        using var ctx = Context(new Api { RoomList = Rooms() });
        var cut = ctx.Render<MeetingRoomsTab>(Slow);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));
        cut.FindAll(".mrt-room-row")[2].QuerySelector(".mrt-act")!.Click();

        cut.Find(".mrt-pin-in").Input("123456");
        cut.Find(".mrt-pin-in").Input("1234567");                 // a 7th digit is dropped, in the field too
        cut.WaitForAssertion(() => Assert.Equal("123456", cut.Find(".mrt-pin-in").GetAttribute("value")));
        cut.Find(".mrt-pin-in").Input("12345");                   // backspace removes the last real digit
        cut.WaitForAssertion(() => Assert.Equal("12345", cut.Find(".mrt-pin-in").GetAttribute("value")));
        cut.WaitForAssertion(() => Assert.Equal(["1", "2", "3", "4", "5", "·"], cut.FindAll(".mrt-pin span").Select(s => s.TextContent).ToArray()));
        cut.Find(".mrt-pin-in").Input("12345a");                  // a letter never reaches the field
        cut.WaitForAssertion(() => Assert.Equal("12345", cut.Find(".mrt-pin-in").GetAttribute("value")));
        // The field writes back through JS so the DOM value equals the filtered digits even when Blazor skips the diff.
        Assert.Contains(ctx.JSInterop.Invocations["ipopRooms.setValue"], i => (string?)i.Arguments[1] == "12345");
    }

    [Theory]
    [InlineData("123 456")]
    [InlineData("123-456")]
    public void Pasting_the_invite_format_gives_six_digits_and_enables_enter(string pasted)
    {
        using var ctx = Context(new Api { RoomList = Rooms() });
        var cut = ctx.Render<MeetingRoomsTab>(Slow);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));
        cut.FindAll(".mrt-room-row")[2].QuerySelector(".mrt-act")!.Click();

        // The browser applies maxlength before oninput: it must leave room for "123 456", or the paste arrives as "123 45".
        var max = cut.Find(".mrt-pin-in").GetAttribute("maxlength");
        Assert.True(max is null || int.Parse(max) >= pasted.Length, $"maxlength {max} truncates \"{pasted}\"");
        cut.Find(".mrt-pin-in").Input(pasted);
        // Wait for the re-render: on a slow CI runner the first read can still see the empty field.
        cut.WaitForAssertion(() => Assert.Equal("123456", cut.Find(".mrt-pin-in").GetAttribute("value")));
        cut.WaitForAssertion(() => Assert.False(cut.Find(".mrt-pin-go").HasAttribute("disabled")));
    }

    [Fact]
    public void A_successful_password_join_clears_the_pin()
    {
        var api = new Api { RoomList = Rooms() };
        api.JoinAnswers.Enqueue((HttpStatusCode.OK, """{"key":"kalosi","name":"Kalosi","liveKitRoom":"hall-kalosi","url":"wss://x","token":"t","videoAllowed":true,"identity":"me"}"""));
        using var ctx = Context(api);
        ctx.JSInterop.Setup<bool>("ipopRooms.join", _ => true).SetResult(true);
        var cut = ctx.Render<MeetingRoomsTab>(Slow);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));
        cut.FindAll(".mrt-room-row")[2].QuerySelector(".mrt-act")!.Click();
        cut.Find(".mrt-pin-in").Input("482917");
        cut.Find(".mrt-pin-go").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".mrt-sheet")));
        var pin = typeof(MeetingRoomsTab).GetField("pin", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        Assert.Equal("", pin.GetValue(cut.Instance));
    }

    [Fact]
    public void After_use_now_the_card_is_busy_while_the_rooms_reload()
    {
        var api = new Api { RoomList = Rooms() };
        api.UseNowAnswers.Enqueue((HttpStatusCode.OK, $$"""{"meetingId":"{{Guid.NewGuid()}}","join":null}"""));
        api.JoinAnswers.Enqueue((HttpStatusCode.ServiceUnavailable, """{"code":"media_unavailable"}"""));
        using var ctx = Context(api);
        var cut = ctx.Render<MeetingRoomsTab>(Morning);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".mrt-room-row").Count));
        cut.FindAll(".mrt-room-row")[4].QuerySelector(".mrt-act")!.Click();
        cut.WaitForAssertion(() => Assert.False(cut.Find(".bs-go").HasAttribute("disabled")));
        api.RoomsGate = new TaskCompletionSource();               // the reload after booking is slow
        cut.Find(".bs-go").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".sheet2")));
        Assert.True(cut.FindAll(".mrt-room-row")[4].QuerySelector(".mrt-act")!.HasAttribute("disabled"));
        api.RoomsGate.SetResult();
        cut.WaitForAssertion(() => Assert.Equal(["toraja"], api.Joins));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void In_meeting_people_sheet_shows_the_room_password_only_to_who_the_api_gives_it(bool invited)
    {
        var meetingId = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var api = new Api();
        // GET /api/meetings/{id}: organizer/invitee get the password; a password guest is not an attendee (404).
        if (invited) api.Meetings[meetingId] = $$"""{"id":"{{meetingId}}","organizerId":"{{Organizer}}","roomPassword":"482917"}""";
        using var ctx = Context(api, Organizer);
        var state = ctx.Services.GetRequiredService<MeetingRoomState>();
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, (invited ? Organizer : Outsider).ToString()));
        state.OnRoomMetadata($$$"""{"booking":{"meetingId":"{{{meetingId}}}","organizerId":"{{{Organizer}}}","endAt":"{{{Now.AddHours(1):o}}}"}}""");
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-people-btn").Click();

        if (invited)
        {
            // The organizer gets the Host controls (Meeting rooms 10) with the passcode in them.
            cut.WaitForAssertion(() => Assert.Contains("482 917", cut.Find(".mr-people .mhc").TextContent));
            Assert.NotNull(cut.Find(".mhc .mhc-switch"));
        }
        else
        {
            cut.WaitForAssertion(() => Assert.Equal(1, api.MeetingGets));
            Assert.DoesNotContain("482", MeetingInviteUiTests.WithoutIds(cut.Markup));
        }
    }

    // ---------------------------------------------------------------- harness

    private static void Slow(ComponentParameterCollectionBuilder<MeetingRoomsTab> p) => p.Add(c => c.PollInterval, TimeSpan.FromHours(1));

    /// Slow + a clock fixed at 09:00 today: the booking sheet offers a length that stays on this day.
    private static void Morning(ComponentParameterCollectionBuilder<MeetingRoomsTab> p)
    {
        Slow(p);
        p.Add(c => c.Now, DateTime.Today.AddHours(9).ToUniversalTime());
    }

    private static string JsonOrEmpty(string body) => string.IsNullOrWhiteSpace(body) ? "" : body;

    private static BunitContext Context(Api api, Guid? me = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        if (me is { } id)
            typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth,
                new DirectoryEmployeeDto("ME", "Me", null, null, null, null, null, null, "me@x", null, null, "on", UserId: id));
        var calls = new CallState(auth, http, js);
        var toasts = new ToastService();
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(calls);
        ctx.Services.AddSingleton(new MeetingRoomState(auth, js, calls, toasts));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton<PeopleLinks>();
        ctx.Services.AddSingleton<CalendarLinks>();
        ctx.Services.AddScoped<MailComposerHost>();
        ctx.Services.AddScoped<HubApi>();
        ctx.Services.AddSingleton(new InviteApi(auth));
        ctx.Services.AddSingleton(new MeetingDraftHandoff());
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        return ctx;
    }

    private sealed class Api : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
        public List<MeetingRoomDto> RoomList { get; set; } = [];
        public volatile TaskCompletionSource? RoomsGate;
        public List<MeetingRecordingDto> Recordings { get; set; } = [];
        public Queue<(HttpStatusCode, string)> JoinAnswers { get; } = new();
        public Queue<(HttpStatusCode, string)> UseNowAnswers { get; } = new();
        public List<string> Joins { get; } = [];
        public List<string> JoinBodies { get; } = [];
        public List<string> UseNowRooms { get; } = [];
        public List<string> UseNowBodies { get; } = [];
        public List<Guid> Deletes { get; } = [];
        public HttpStatusCode DeleteStatus { get; init; } = HttpStatusCode.NoContent;
        public Dictionary<Guid, string> Chat { get; } = [];
        public Dictionary<Guid, string> Meetings { get; } = [];
        public string NewPassword { get; set; } = "000000";
        public List<Guid> PasswordPosts { get; } = [];
        private int meetingGets;
        public int MeetingGets => Volatile.Read(ref meetingGets);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var seg = path.Split('/');
            if (request.Method == HttpMethod.Get && path == "/api/meeting-rooms")
            {
                if (RoomsGate is { } gate) await gate.Task;
                return Json(RoomList);
            }
            if (request.Method == HttpMethod.Get && path == "/api/meeting-rooms/recordings") return Json(Recordings);
            if (request.Method == HttpMethod.Get && path.EndsWith("/availability"))
            {
                var name = RoomList.FirstOrDefault(r => r.Key == seg[^2])?.Name ?? seg[^2];
                var today = DateOnly.FromDateTime(DateTime.Now);
                var midnight = today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
                return Json(new RoomDayDto(seg[^2], name, 20, today, midnight, midnight.AddDays(1), []));
            }
            if (request.Method == HttpMethod.Get && path == "/api/meeting-rooms/free") return Json(Array.Empty<RoomFreeDto>());
            if (path == "/api/invite/suggestions") return Json(new InviteSuggestionsDto([], [], [], []));
            if (request.Method == HttpMethod.Get && path.StartsWith("/api/meeting-rooms/recordings/") && path.EndsWith("/chat"))
                return Raw(HttpStatusCode.OK, Chat.TryGetValue(Guid.Parse(seg[^2]), out var c) ? c : "[]");
            if (request.Method == HttpMethod.Delete && path.StartsWith("/api/meeting-rooms/recordings/"))
            {
                lock (Deletes) Deletes.Add(Guid.Parse(seg[^1]));
                return new HttpResponseMessage(DeleteStatus) { Content = new StringContent(DeleteStatus == HttpStatusCode.Conflict ? """{"code":"still_recording"}""" : "", Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/ticket"))
                return Json(new { url = $"/api/meeting-rooms/recordings/{seg[^2]}/file?t=tk" });
            if (request.Method == HttpMethod.Post && path.EndsWith("/join"))
            {
                lock (Joins) { Joins.Add(seg[^2]); JoinBodies.Add(body); }
                return JoinAnswers.TryDequeue(out var a) ? Raw(a.Item1, a.Item2) : Raw(HttpStatusCode.ServiceUnavailable, """{"code":"media_unavailable"}""");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/use-now"))
            {
                lock (UseNowRooms) { UseNowRooms.Add(seg[^2]); UseNowBodies.Add(body); }
                return UseNowAnswers.TryDequeue(out var a) ? Raw(a.Item1, a.Item2) : Raw(HttpStatusCode.ServiceUnavailable, "{}");
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/api/meetings/") && Guid.TryParse(seg[^1], out var mid))
            {
                Interlocked.Increment(ref meetingGets);
                return Meetings.TryGetValue(mid, out var m) ? Raw(HttpStatusCode.OK, m) : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/invitation"))
                return Json(new MeetingInvitationDto(Guid.Parse(seg[^2]), "482193706", PasswordPosts.Count > 0 ? NewPassword : "482917", "Sync", "toraja", "Toraja",
                    Now, Now.AddHours(1), Organizer, "Me", 420));
            if (request.Method == HttpMethod.Post && path.EndsWith("/room-password"))
            {
                lock (PasswordPosts) PasswordPosts.Add(Guid.Parse(seg[^2]));
                return Json(new { password = NewPassword });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json<T>(T body) => Raw(HttpStatusCode.OK, JsonSerializer.Serialize(body, Web));
        private static HttpResponseMessage Raw(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
