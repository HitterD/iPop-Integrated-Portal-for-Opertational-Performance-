using Bunit;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Web.Components.Calendar;
using IPop.Web.Components.Meetings;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IPop.Api.Endpoints.CalendarEndpoints;

namespace IPop.Tests;

/// Calendar #109 PR-1: an Event with people stays an "event" (never guessed as voice / in person), keeps its place and
/// external link, and the New event dialog + meeting detail show what the organizer chose.
public class MeetingEventKindTests
{
    // ---------------------------------------------------------------- Infer is the backfill rule and does not change

    [Fact]
    public void Infer_never_returns_event_and_Of_keeps_a_stored_event()
    {
        Assert.Equal("voice", MeetingKind.Infer(null, true));
        Assert.Null(MeetingKind.Infer(null, false));
        Assert.Equal("inperson", MeetingKind.Infer("ICT office", true));
        Assert.Equal("event", MeetingKind.Of("event", null, true));
        Assert.Equal("event", MeetingKind.Of("event", "ICT office", true));
        Assert.Equal("voice", MeetingKind.Of(null, null, true));
    }

    [Theory]
    [InlineData("event", null, null, true)]
    [InlineData("event", "Ruang ICT", "https://zoom.us/j/1", true)]
    public void ResolveKind_keeps_event_and_its_place_and_link(string kind, string? location, string? link, bool people)
    {
        var (result, k, loc, l) = MeetingKindRules.ResolveKind(kind, location, link, people);
        Assert.Equal(MeetingKindRules.KindResult.Ok, result);
        Assert.Equal((MeetingKind.Event, location, link), (k, loc, l));
    }

    // ---------------------------------------------------------------- create / edit through the calendar endpoint

    private static readonly DateTime Start = SafeBookingTime.Start;

    [Fact]
    public async Task Event_with_people_stays_an_event_with_no_place()
    {
        using var t = new TestDb(); var a = t.AddUser("EA"); t.AddUser("EB");
        var (r, ev, invited) = await CreateSeriesAsync(t.Db, a.Id,
            new SaveEventRequest("Testing", Start, Start.AddHours(1), AttendeeNiks: ["EB"], Kind: "event"), default);
        Assert.Equal(SaveResult.Ok, r);
        Assert.Single(invited);
        var m = await t.Verify().Meetings.SingleAsync();
        Assert.Equal(("event", (string?)null), (m.Kind, m.Location));
        Assert.Equal("event", (await LoadDetailAsync(t.Verify(), ev!.Id, a.Id, default))!.MeetingKind);
    }

    [Fact]
    public async Task Event_keeps_the_typed_place_and_the_external_link()
    {
        using var t = new TestDb(); var a = t.AddUser("EA"); t.AddUser("EB");
        var (_, ev, _) = await CreateSeriesAsync(t.Db, a.Id,
            new SaveEventRequest("Vendor review", Start, Start.AddHours(1), Location: "Ruang ICT", Link: "https://us06web.zoom.us/j/842133", AttendeeNiks: ["EB"], Kind: "event"), default);
        var m = await t.Verify().Meetings.SingleAsync();
        Assert.Equal(("event", "Ruang ICT", "https://us06web.zoom.us/j/842133"), (m.Kind, m.Location, m.Link));
        var d = await LoadDetailAsync(t.Verify(), ev!.Id, a.Id, default);
        Assert.Equal(("event", "Ruang ICT", "https://us06web.zoom.us/j/842133"), (d!.MeetingKind, d.Location, d.Link));
    }

    [Fact]
    public async Task Event_in_a_chat_group_stays_an_event()
    {
        using var t = new TestDb(); var a = t.AddUser("EA"); var b = t.AddUser("EB");
        var room = t.AddRoom("group", "Network"); t.AddMember(room.Id, a.Id); t.AddMember(room.Id, b.Id);
        var (r, _, _) = await CreateSeriesAsync(t.Db, a.Id, new SaveEventRequest("Sync", Start, Start.AddHours(1), RoomId: room.Id, Kind: "event"), default);
        Assert.Equal(SaveResult.Ok, r);
        Assert.Equal(("event", room.Id), ((await t.Verify().Meetings.SingleAsync()).Kind, (await t.Verify().Meetings.SingleAsync()).RoomId));
    }

    [Fact]
    public async Task Editing_a_voice_meeting_to_event_saves_event_and_editing_an_event_keeps_it()
    {
        using var t = new TestDb(); var a = t.AddUser("EA"); t.AddUser("EB");
        var (_, ev, _) = await CreateSeriesAsync(t.Db, a.Id,
            new SaveEventRequest("Call", Start, Start.AddHours(1), AttendeeNiks: ["EB"], Kind: "voice"), default);
        Assert.Equal("voice", (await t.Verify().Meetings.SingleAsync()).Kind);

        var (r1, _, _) = await UpdateEventAsync(t.Verify(), ev!.Id, a.Id,
            new SaveEventRequest("Call", Start, Start.AddHours(1), Link: "https://teams.microsoft.com/l/x", AttendeeNiks: ["EB"], Kind: "event"), default);
        Assert.Equal(SaveResult.Ok, r1);
        var m = await t.Verify().Meetings.SingleAsync();
        Assert.Equal(("event", (string?)null, "https://teams.microsoft.com/l/x"), (m.Kind, m.Location is "Online · iPop Meeting" ? null : m.Location, m.Link));

        // A title edit that sends "event" again is not turned into voice by the "people but no place" guess.
        var (r2, _, _) = await UpdateEventAsync(t.Verify(), ev.Id, a.Id,
            new SaveEventRequest("Call 2", Start, Start.AddHours(1), AttendeeNiks: ["EB"], Kind: "event"), default);
        Assert.Equal(SaveResult.Ok, r2);
        Assert.Equal("event", (await t.Verify().Meetings.SingleAsync()).Kind);
    }

    [Fact]
    public async Task Adding_people_to_a_personal_event_as_event_makes_an_event_meeting()
    {
        using var t = new TestDb(); var a = t.AddUser("EA"); t.AddUser("EB");
        var (_, ev, _) = await CreateSeriesAsync(t.Db, a.Id, new SaveEventRequest("Dentist", Start, Start.AddHours(1)), default);
        Assert.Empty(await t.Verify().Meetings.ToListAsync());
        var (r, _, _) = await UpdateEventAsync(t.Verify(), ev!.Id, a.Id,
            new SaveEventRequest("Dentist", Start, Start.AddHours(1), AttendeeNiks: ["EB"], Kind: "event"), default);
        Assert.Equal(SaveResult.Ok, r);
        Assert.Equal("event", (await t.Verify().Meetings.SingleAsync()).Kind);
    }

    // ---------------------------------------------------------------- the form's payload

    [Fact]
    public void SavePlace_sends_event_for_a_meeting_and_nothing_for_a_personal_event()
    {
        Assert.Equal(("Ruang ICT", "https://zoom.us/j/1", "event"), CalendarKinds.SavePlace("", null, " Ruang ICT ", "https://zoom.us/j/1", asMeeting: true));
        Assert.Equal(((string?)null, (string?)null, "event"), CalendarKinds.SavePlace("", null, null, null, asMeeting: true));
        Assert.Equal(((string?)null, (string?)null, (string?)null), CalendarKinds.SavePlace("", null, null, null));
        // the other tiles are unchanged
        Assert.Equal("voice", CalendarKinds.SavePlace("voice", null, null, null, asMeeting: true).Kind);
        Assert.Equal("inperson", CalendarKinds.SavePlace("inperson", null, "Lantai 3", null, asMeeting: true).Kind);
    }

    [Fact]
    public void An_event_meeting_opens_on_the_Event_tile()
    {
        Assert.Equal((CalendarKinds.Event, (string?)null), CalendarKinds.FormKind("event", null, null, true));
        Assert.Equal((CalendarKinds.Event, (string?)null), CalendarKinds.FormKind("event", null, "Ruang ICT", true));
        Assert.Equal(("voice", (string?)null), CalendarKinds.FormKind(null, null, "Online · iPop Meeting", true));
    }

    [Fact]
    public void Event_items_get_the_event_style_and_icon_and_the_toast_names_the_kind()
    {
        Assert.Equal("k-event", MeetingKinds.CssClass("event", null));
        Assert.Equal("calendar", MeetingKinds.Icon("event"));
        Assert.Equal("Event", MeetingKinds.Caption("event", null));
        Assert.True(MeetingKinds.IsKnown("event"));
        Assert.Equal("Event created — invitations sent.", CalendarKinds.CreatedToast("event", true));
        Assert.Equal("Group call created — invitations sent.", CalendarKinds.CreatedToast("voice", true));
        Assert.Equal("Event created.", CalendarKinds.CreatedToast(null, false));
    }

    // ---------------------------------------------------------------- form rules

    [Theory]
    [InlineData(23, 10, 2026, 12, 17, 0)]   // 23:10 → tomorrow 00:00, never 00:00 today (already past)
    [InlineData(23, 59, 2026, 12, 17, 0)]
    [InlineData(22, 30, 2026, 12, 16, 23)]
    [InlineData(9, 5, 2026, 12, 16, 10)]
    public void DefaultStart_is_the_next_full_hour_also_after_23_00(int h, int m, int y, int mo, int d, int hour)
    {
        var now = new DateTime(2026, 12, 16, h, m, 0);
        var start = CalendarKinds.DefaultStart(now, now.Date);
        Assert.Equal(new DateTime(y, mo, d, hour, 0, 0), start);
        Assert.True(start > now);
    }

    [Fact]
    public void DefaultStart_on_another_day_is_09_00_and_a_room_ends_within_a_day()
    {
        var now = new DateTime(2026, 12, 16, 14, 0, 0);
        Assert.Equal(new DateTime(2026, 12, 20, 9, 0, 0), CalendarKinds.DefaultStart(now, new DateTime(2026, 12, 20)));
        Assert.Equal(new DateTime(2026, 12, 21), CalendarKinds.EndDateMax("room", new DateTime(2026, 12, 20, 9, 0, 0)));
        Assert.Null(CalendarKinds.EndDateMax("voice", new DateTime(2026, 12, 20)));
    }

    [Fact]
    public void All_day_is_not_allowed_for_a_meeting_room() =>
        Assert.Equal([false, true, true, true], new[] { "room", "voice", "inperson", "" }.Select(CalendarKinds.AllDayAllowed).ToArray());

    // ---------------------------------------------------------------- the dialog

    private static BunitContext Context()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddScoped<OverlayStack>();
        return ctx;
    }

    [Fact]
    public void Dialog_keeps_Save_enabled_hints_when_the_title_is_empty_and_shows_the_error_on_Save()
    {
        using var ctx = Context();
        var saved = 0;
        var cut = ctx.Render<CalendarEventDialog>(p => p.Add(c => c.Title, "").Add(c => c.OnSave, () => saved++).Add(c => c.OnCancel, () => { }));
        Assert.Equal("Title", cut.Find("label.mkp-kh").TextContent.Trim());
        Assert.False(cut.Find(".cal-drawer-foot .cal-btn.primary").HasAttribute("disabled"));
        Assert.Equal("Add a title to save", cut.Find(".cal-save-hint").TextContent.Trim());
        Assert.Empty(cut.FindAll(".cal-title-err"));

        cut.Find(".cal-drawer-foot .cal-btn.primary").Click();
        Assert.Equal(0, saved);
        Assert.Equal("Add a title", cut.Find(".cal-title-err").TextContent.Trim());
        Assert.Contains("invalid", cut.Find(".cal-title-field").ClassList);
        Assert.Equal("true", cut.Find("input.cal-title-input").GetAttribute("aria-invalid"));

        cut.Find("input.cal-title-input").Input("Standup");
        Assert.Empty(cut.FindAll(".cal-title-err"));
    }

    [Fact]
    public void Dialog_saves_with_a_title_and_autofocus_is_only_asked_for_on_desktop()
    {
        using var ctx = Context();
        var saved = 0;
        var cut = ctx.Render<CalendarEventDialog>(p => p.Add(c => c.Title, "Standup").Add(c => c.OnSave, () => saved++).Add(c => c.Autofocus, true));
        Assert.Empty(cut.FindAll(".cal-save-hint"));
        cut.Find(".cal-drawer-foot .cal-btn.primary").Click();
        Assert.Equal(1, saved);
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier.Contains("focus", StringComparison.OrdinalIgnoreCase));

        using var phone = Context();
        phone.Render<CalendarEventDialog>(p => p.Add(c => c.Title, "").Add(c => c.Autofocus, false));
        Assert.DoesNotContain(phone.JSInterop.Invocations, i => i.Identifier.Contains("focus", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Repeat_picker_notes_the_first_date_and_names_weekdays_in_English()
    {
        using var ctx = Context();
        var friday = new DateTime(2026, 12, 18);
        var cut = ctx.Render<CalendarRepeatPicker>(p => p.Add(c => c.StartDate, friday).Add(c => c.Freq, "W")
            .Add(c => c.Days, new HashSet<int> { 1, 3 }).Add(c => c.Label, "Every Mon and Wed").Add(c => c.Occurrences, 104));
        Assert.Equal("First: Mon 21 Dec · Fri 18 Dec isn't one of the chosen days", cut.Find(".cal-repeat-note").TextContent.Trim());
        Assert.Contains("After a year (max 100)", System.Text.RegularExpressions.Regex.Replace(cut.Find(".cal-repeat-ends").TextContent, @"\s+", " "));
        Assert.DoesNotContain("@if", cut.Markup);

        var includes = ctx.Render<CalendarRepeatPicker>(p => p.Add(c => c.StartDate, friday).Add(c => c.Freq, "W").Add(c => c.Days, new HashSet<int> { 5 }));
        Assert.Empty(includes.FindAll(".cal-repeat-note"));

        var monthly = ctx.Render<CalendarRepeatPicker>(p => p.Add(c => c.StartDate, friday).Add(c => c.Freq, "M").Add(c => c.Monthly, "weekday"));
        Assert.Contains("On the 3rd Friday", monthly.Find(".cal-repeat-monthly").TextContent);
        Assert.Contains("On the last Friday", monthly.Find(".cal-repeat-monthly").TextContent);

        var weekly = ctx.Render<CalendarRepeatPicker>(p => p.Add(c => c.StartDate, friday).Add(c => c.Freq, "D"));
        Assert.Contains("After a year", weekly.Find(".cal-repeat-ends").TextContent);
    }

    // ---------------------------------------------------------------- the detail panel

    private static readonly Guid Org = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Me = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002");

    private static Calendar.EventDetail Detail(string? kind, string? link = "https://us06web.zoom.us/j/842133", string? location = null,
        string? chat = null, string visibility = "busy", int? reminder = 15, bool canEdit = false, DateTime? start = null)
    {
        var s = start ?? DateTime.UtcNow.AddDays(2);
        return new Calendar.EventDetail(Guid.NewGuid(), "Vendor review", s, s.AddHours(1), false, location, link, null, reminder,
            chat is null ? null : Guid.NewGuid(), chat, Guid.NewGuid(), "aktif", "YUDI ARTA TRIRENSILA", canEdit,
            [new(Org, null, "YUDI ARTA TRIRENSILA", "accept"), new(Me, "ME1", "Bagas Me", "pending")], visibility, null, MeetingKind: kind, OwnerId: Org);
    }

    private static IRenderedComponent<MeetingDetail> Render(BunitContext ctx, Calendar.EventDetail e, Guid? me, DateTime? now = null)
    {
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton<PeopleLinks>();
        ctx.Services.AddSingleton(new HttpClient { BaseAddress = new Uri("http://localhost/") });
        ctx.Services.AddScoped<PhotoViewerState>();
        return ctx.Render<MeetingDetail>(p => p.Add(c => c.Model, MeetingDetailModel.FromEvent(e, me)).Add(c => c.Now, now ?? DateTime.UtcNow)
            .Add(c => c.OnEdit, () => { }).Add(c => c.OnCancel, () => { }).Add(c => c.OnRespond, _ => { }));
    }

    [Fact]
    public void Model_carries_link_location_chat_group_and_visibility()
    {
        var m = MeetingDetailModel.FromEvent(Detail("event", location: "Ruang ICT", chat: "Network", visibility: "private"), Me);
        Assert.Equal(("https://us06web.zoom.us/j/842133", "Ruang ICT", "Network", "Private"), (m.Link, m.Location, m.ChatGroupName, m.Visibility));
        Assert.Equal("Normal", MeetingDetailModel.FromEvent(Detail("event"), Me).Visibility);
        Assert.Equal("https://us06web.zoom.us/j/842133", m.ExternalLink);
    }

    [Theory]
    [InlineData("https://zoom.us/j/1", "https://zoom.us/j/1")]
    [InlineData("zoom.us/j/1", "https://zoom.us/j/1")]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public void External_link_is_only_ever_http_or_https(string? typed, string? opened) =>
        Assert.Equal(opened, MeetingDetailModel.ExternalUrl(typed));

    [Fact]
    public void Event_detail_has_no_join_no_calls_button_and_shows_the_link_location_and_visibility()
    {
        using var ctx = Context();
        var cut = Render(ctx, Detail("event", location: "Ruang ICT", canEdit: true), Org);
        Assert.Contains("k-event", cut.Find(".band").ClassList);
        Assert.Contains("Event", cut.Find(".gcap").TextContent);
        Assert.Empty(cut.FindAll(".bigjoin"));
        Assert.Empty(cut.FindAll(".act.copy"));
        Assert.Equal(["Open link", "Edit", "Cancel"], cut.FindAll(".acts .act").Select(a => a.TextContent.Trim()).ToArray());
        var open = cut.Find(".acts .act.open");
        Assert.Equal(("https://us06web.zoom.us/j/842133", "_blank"), (open.GetAttribute("href"), open.GetAttribute("target")));
        Assert.Contains("noopener", open.GetAttribute("rel"));
        Assert.Contains("https://us06web.zoom.us/j/842133", cut.Find(".ir.link").TextContent);
        Assert.Contains("Ruang ICT", cut.Find(".ir.location").TextContent);
        Assert.Contains("Meeting with RSVP · no iPop call", cut.Find(".ir.where").TextContent);
        Assert.Contains("Normal", cut.Find(".ir.visibility").TextContent);
        Assert.Empty(cut.FindAll(".note-s"));
    }

    [Fact]
    public void Invitee_sees_who_can_change_it_Join_time_and_Reminder_set_by_the_organizer()
    {
        using var ctx = Context();
        var start = DateTime.UtcNow.AddDays(1);
        var cut = Render(ctx, Detail("voice", link: null, chat: "Network", start: start), Me, start.AddMinutes(-30));
        Assert.Contains("Only Yudi can change or cancel this. Message host to ask.", System.Text.RegularExpressions.Regex.Replace(cut.Find(".note-s").TextContent, @"\s+", " "));
        Assert.Contains("Message host", cut.Find(".note-s a").TextContent);
        var join = cut.Find(".joinbar .bigjoin");
        Assert.Equal($"Join opens at {(start.ToLocalTime() - TimeSpan.FromMinutes(10)):HH\\:mm}", join.QuerySelector("small")!.TextContent.Trim());
        var reply = cut.Find(".ir.reply");
        Assert.Contains("Let Yudi know", reply.TextContent);
        Assert.DoesNotContain("No response", reply.TextContent);
        var reminder = cut.Find(".ir.reminder").TextContent;
        Assert.Contains("Set by organizer · 15 min before", reminder);
        Assert.DoesNotContain("email", reminder, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(cut.FindAll(".ir.reminder .selv"));
        Assert.Contains("Network", cut.Find(".ir.chatgroup").TextContent);
    }

    [Fact]
    public void Reminder_is_hidden_after_can_not_go_and_when_the_reminder_time_has_already_passed()
    {
        using var ctx = Context();
        var start = DateTime.UtcNow.AddDays(1);
        var model = MeetingDetailModel.FromEvent(Detail("voice", start: start), Me);
        Assert.True(model.ShowsReminder(start.AddMinutes(-30)));
        Assert.False(model.ShowsReminder(start.AddMinutes(-10)));            // made 10 min before: no reminder was ever scheduled
        Assert.False((model with { MyResponse = "decline" }).ShowsReminder(start.AddMinutes(-30)));
        var cut = Render(ctx, Detail("voice", start: start), Me, start.AddMinutes(-5));
        Assert.Empty(cut.FindAll(".ir.reminder"));
    }

    [Fact]
    public void Organizer_gets_no_role_note_and_an_in_person_meeting_keeps_its_link()
    {
        using var ctx = Context();
        var cut = Render(ctx, Detail("inperson", location: "Gudang 2", canEdit: true), Org);
        Assert.Empty(cut.FindAll(".note-s"));
        Assert.Contains("Gudang 2", cut.Find(".ir.where").TextContent);
        Assert.Contains("zoom.us", cut.Find(".ir.link").TextContent);
        Assert.Equal("Notification · 15 min before", cut.Find(".ir.reminder .t span").TextContent.Trim());
    }
}
