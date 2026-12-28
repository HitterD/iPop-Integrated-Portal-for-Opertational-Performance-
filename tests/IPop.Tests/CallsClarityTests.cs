using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Api.Endpoints;
using IPop.Application.MeetingRooms;
using IPop.Infrastructure.Persistence;
using IPop.Web.Components.Admin;
using IPop.Web.Components.Calls;
using IPop.Web.Components.Meetings;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Calls clarity (owner-approved mockup): action cards, Join + attendee status on Scheduled, the "Rooms today" board with
/// its quick booking sheet, and the admin-filled seats and facilities.
[Collection("AvatarPhotos")]
public class CallsClarityTests
{
    private static readonly TimeZoneInfo Wib = TimeZoneInfo.CreateCustomTimeZone("WIB", TimeSpan.FromHours(7), "WIB", "WIB");
    /// 2026-12-15 at hh:mm WIB, in UTC.
    private static DateTime At(int h, int m = 0) => new DateTime(2026, 12, 15, h, m, 0, DateTimeKind.Utc).AddHours(-7);
    private static RoomBlockDto Block(int h1, int m1, int h2, int m2, string title = "Budget", bool mine = false, bool visible = true) =>
        new(Guid.NewGuid(), visible ? title : "Booked", At(h1, m1), At(h2, m2), mine, visible);

    // ---------------------------------------------------------------- RoomDay rules

    [Fact]
    public void Free_slots_are_future_30_minute_cells_without_a_booking_and_merge_into_ranges()
    {
        var win = RoomDay.Window(new DateTime(2026, 12, 15), Wib);
        Assert.Equal((At(8), At(18)), (win.Start, win.End));
        var blocks = new[] { Block(10, 0, 11, 0), Block(13, 30, 14, 0) };
        var slots = RoomDay.FreeSlots(blocks, win, At(9, 42));
        Assert.Equal(At(11, 0), slots[0].Start);                                      // 09:30 has begun, 10:00–11:00 is booked
        Assert.DoesNotContain(slots, s => s.Start < At(9, 42));                      // past and the running cell
        Assert.DoesNotContain(slots, s => s.Start >= At(10) && s.Start < At(11));    // booked
        Assert.Contains(slots, s => s.Start == At(11) && s.End == At(11, 30));       // back-to-back is free
        var ranges = RoomDay.Merge(slots);
        Assert.Equal([(At(11), At(13, 30)), (At(14), At(18))], ranges.Select(r => (r.Start, r.End)).ToArray());
        Assert.Equal(60, RoomDay.DefaultLength(ranges[0]));
        Assert.Equal(30, RoomDay.DefaultLength(new RoomDay.Range(At(15), At(15, 30))));
    }

    [Fact]
    public void Free_until_and_fits_follow_the_next_booking_and_the_day()
    {
        var blocks = new[] { Block(13, 30, 14, 0) };
        Assert.Equal(At(13, 30), RoomDay.FreeUntil(blocks, At(10)));
        Assert.Null(RoomDay.FreeUntil(blocks, At(14)));
        Assert.True(RoomDay.Fits(blocks, At(12), 90, Wib));
        Assert.False(RoomDay.Fits(blocks, At(12), 120, Wib));
        Assert.False(RoomDay.Fits([], At(23), 120, Wib));                             // past midnight
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0, null)]
    [InlineData(1, "1 seat")]
    [InlineData(12, "12 seats")]
    public void Seats_text_never_shows_zero(int? seats, string? text) => Assert.Equal(text, RoomDay.SeatsText(seats));

    [Fact]
    public void Facility_codes_are_normalized_in_display_order_and_unknown_ones_refused()
    {
        Assert.Equal(["tv", "video_conf"], RoomFacilities.Normalize(["VIDEO_CONF", " tv ", "tv", "", null]));
        Assert.Equal("tv,whiteboard", RoomFacilities.Store(["whiteboard", "tv"]));
        Assert.Null(RoomFacilities.Store([]));
        Assert.Equal(["conf_mic"], RoomFacilities.Parse("conf_mic,laser"));
        Assert.Empty(RoomFacilities.Parse(null));
        Assert.True(RoomFacilities.AllKnown(["tv", "speakerphone"]));
        Assert.False(RoomFacilities.AllKnown(["tv", "coffee"]));
        Assert.Equal("Video conferencing", RoomFacilities.Label("video_conf"));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(1, true)]
    [InlineData(20, true)]
    [InlineData(0, false)]
    [InlineData(21, false)]
    public void Admin_seats_are_empty_or_1_to_the_room_limit(int? seats, bool ok) =>
        Assert.Equal(ok, MeetingRoomDetailsEndpoints.Validate(new(seats, ["tv"]), 20) is null);

    [Fact]
    public void Admin_refuses_an_unknown_facility() =>
        Assert.Equal("invalid_facilities", MeetingRoomDetailsEndpoints.Validate(new(4, ["tv", "sofa"]), 20)?.Code);

    [Fact]
    public void Migration_adds_two_nullable_columns_and_touches_no_rows()
    {
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_HallRoomSeatsFacilities")));
        var ops = migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations;
        Assert.Equal(2, ops.Count);
        var cols = ops.Cast<AddColumnOperation>().OrderBy(c => c.Name).ToArray();
        Assert.Equal(("HallRooms", "Facilities", "character varying(200)", true), (cols[0].Table, cols[0].Name, cols[0].ColumnType, cols[0].IsNullable));
        Assert.Equal(("HallRooms", "Seats", "integer", true), (cols[1].Table, cols[1].Name, cols[1].ColumnType, cols[1].IsNullable));
    }

    // ---------------------------------------------------------------- action cards

    [Fact]
    public void Three_action_cards_each_with_one_sentence_and_their_own_action()
    {
        using var ctx = BookingSheetTests.Context(new BookingSheetTests.Api());
        var hits = new List<string>();
        var cut = ctx.Render<CallsActionCards>(p => p.Add(c => c.CallOpen, true)
            .Add(c => c.OnCallNow, () => hits.Add("call")).Add(c => c.OnSchedule, () => hits.Add("sched")).Add(c => c.OnBookRoom, () => hits.Add("room")));
        var cards = cut.FindAll(".cx-act");
        Assert.Equal(["Call now", "Schedule a group call", "Book a meeting room"], cards.Select(c => c.QuerySelector("b")!.TextContent).ToArray());
        Assert.All(cards, c => Assert.EndsWith(".", c.QuerySelector(".cx-at > span")!.TextContent.Trim()));
        Assert.Contains("Calendar", cards[1].TextContent);
        Assert.Equal("true", cards[0].GetAttribute("aria-expanded"));
        Assert.Contains("open", cards[0].ClassList);
        foreach (var c in cut.FindAll(".cx-act")) c.Click();
        Assert.Equal(["call", "sched", "room"], hits);
    }

    // ---------------------------------------------------------------- Scheduled: Join + status

    [Fact]
    public void Join_is_active_from_10_minutes_before_until_the_end_and_says_why_before_that()
    {
        using var ctx = BookingSheetTests.Context(new BookingSheetTests.Api());
        IRenderedComponent<ScheduledJoinButton> R(DateTime now, List<int>? joined = null) => ctx.Render<ScheduledJoinButton>(p => p
            .Add(c => c.Start, At(10)).Add(c => c.End, At(10, 30)).Add(c => c.Now, now).Add(c => c.Title, "Weekly ICT sync")
            .Add(c => c.OnJoin, () => joined?.Add(1)));

        var off = R(At(9, 49)).Find("button");
        Assert.Contains("off", off.ClassList);
        Assert.True(off.HasAttribute("disabled"));
        Assert.Equal("Opens 10 min before", off.QuerySelector(".cx-jo")!.TextContent);

        var joined = new List<int>();
        var soon = R(At(9, 50), joined).Find("button");
        Assert.Contains("on", soon.ClassList);
        Assert.DoesNotContain("live", soon.ClassList);
        Assert.Equal("Join Weekly ICT sync", soon.GetAttribute("aria-label"));
        soon.Click();
        Assert.Single(joined);

        Assert.Contains("live", R(At(10, 5)).Find("button").ClassList);
        Assert.Empty(R(At(10, 30)).FindAll("button"));
    }

    [Fact]
    public void Attendee_status_uses_the_Calendar_groups_and_words()
    {
        using var ctx = BookingSheetTests.Context(new BookingSheetTests.Api());
        var people = new List<MeetingDetailPerson>
        {
            new("K1", "Rina Kusuma", "accept", false, true),
            new("K2", "Ayu Lestari", "maybe", false, false),
            new("K3", "Budi Hartono", "pending", false, false),
            new("K4", "Citra Dewi", "decline", false, false),
            new("K5", "Dimas Pratama", "accept", false, false),
        };
        var cut = ctx.Render<AttendeeStatus>(p => p.Add(c => c.People, people));
        Assert.Equal(["yes", "yes", "wait", "no"], cut.FindAll(".cx-st").Select(s => s.ClassList.Last()).ToArray());
        Assert.Equal("+1", cut.Find(".more").TextContent);
        Assert.Equal(["3 Going", "1 No response", "1 Not going"], cut.FindAll(".cx-c").Select(c => c.TextContent.Trim()).ToArray());
        Assert.Equal("Ayu Lestari: Going", cut.FindAll(".cx-av")[1].GetAttribute("title"));   // Maybe counts as Going
    }

    [Fact]
    public void Scheduled_rows_get_Join_status_and_the_helper_and_an_empty_list_offers_the_two_plans()
    {
        using var ctx = BookingSheetTests.Context(new BookingSheetTests.Api());
        var me = Guid.NewGuid();
        var voice = Meeting("Weekly ICT sync", At(9, 55), At(10, 30), "voice", me);
        var later = Meeting("Budget review", At(13, 30), At(14, 30), "voice", me);
        var joined = new List<string>();
        var cut = ctx.Render<ScheduledList>(p => p.Add(c => c.Meetings, new List<MeetingInfo> { voice, later }).Add(c => c.Me, me)
            .Add(c => c.Now, At(9, 47)).Add(c => c.Zone, Wib).Add(c => c.OnJoin, m => joined.Add(m.Title)));
        Assert.Contains("Join turns on 10 minutes before the start.", cut.Find(".cx-help").TextContent);
        Assert.Contains("No response", cut.Find(".cx-help").TextContent);
        var rows = cut.FindAll(".sch-ev");
        Assert.Contains("on", rows[0].QuerySelector(".cx-jb")!.ClassList);
        Assert.Contains("off", rows[1].QuerySelector(".cx-jb")!.ClassList);
        Assert.Contains("Group call", rows[0].QuerySelector(".kb")!.TextContent);
        Assert.Contains("1 Going", rows[0].QuerySelector(".cx-counts")!.TextContent);
        rows[0].QuerySelector(".cx-jb")!.Click();
        Assert.Equal(["Weekly ICT sync"], joined);

        var hits = new List<string>();
        var empty = ctx.Render<ScheduledList>(p => p.Add(c => c.Meetings, new List<MeetingInfo>()).Add(c => c.Now, At(9))
            .Add(c => c.OnScheduleCall, () => hits.Add("call")).Add(c => c.OnBookRoom, () => hits.Add("room")));
        Assert.Equal("Nothing scheduled yet", empty.Find(".cx-empty b").TextContent);
        Assert.Contains("Calendar", empty.Find(".cx-empty p").TextContent);
        empty.Find(".cx-e-call").Click(); empty.Find(".cx-e-room").Click();
        Assert.Equal(["call", "room"], hits);
        Assert.Empty(empty.FindAll(".cx-help"));
    }

    private static MeetingInfo Meeting(string title, DateTime start, DateTime end, string kind, Guid organizer) =>
        new(Guid.NewGuid(), title, start, end, null, "Online · iPop Meeting", null, organizer, "Rina Kusuma", "K1", "aktif",
            [new MeetingAttendeeInfo(organizer, "Rina Kusuma", "K1", true, "accept", null), new MeetingAttendeeInfo(Guid.NewGuid(), "Ayu Lestari", "K2", true, "pending", null)],
            1, 0, 0, 1, "accept", RoomName: $"meeting-{Guid.NewGuid():N}", Kind: kind);

    // ---------------------------------------------------------------- Rooms today board + quick sheet

    private static MeetingRoomDto Room(string key, string name, int? seats = null, IReadOnlyList<string>? facilities = null) =>
        new(key, name, 20, true, true, [], null, null, null, MeetingRoomAccess.Free, seats, facilities ?? []);

    [Fact]
    public void Board_shows_seats_and_facilities_only_when_filled_in_and_a_free_slot_opens_the_sheet()
    {
        var api = new BookingSheetTests.Api();
        api.Days["kalosi"] = new RoomDayDto("kalosi", "Kalosi", 20, new DateOnly(2026, 12, 15), At(7), At(19), [Block(13, 30, 14, 30, "Budget Q1")]);
        using var ctx = BookingSheetTests.Context(api);
        BoardPick? picked = null;
        var cut = ctx.Render<RoomsTodayBoard>(p => p.Add(c => c.Rooms, new[] { Room("kalosi", "Kalosi", 20, ["tv", "whiteboard"]), Room("toraja", "Toraja") })
            .Add(c => c.Now, At(9, 42)).Add(c => c.Zone, Wib).Add(c => c.OnSlot, s => picked = new(s.Room.Key, s.Start, s.Minutes)));
        cut.WaitForAssertion(() => Assert.Contains("Budget Q1", cut.Markup));
        var rows = cut.FindAll(".cx-rrow");
        Assert.Equal("20 seats", rows[0].QuerySelector(".cx-cap")!.TextContent.Trim());
        Assert.Equal(["TV screen", "Whiteboard"], rows[0].QuerySelectorAll(".cx-fac > i").Select(i => i.GetAttribute("title")).ToArray());
        Assert.Null(rows[1].QuerySelector(".cx-cap"));                                   // nothing filled in: no "0 seats"
        Assert.Null(rows[1].QuerySelector(".cx-fac"));
        Assert.Contains("until 13:30", rows[0].QuerySelector(".cx-stat")!.TextContent);           // from today's bookings
        var first = rows[0].QuerySelector(".cx-slot")!;                                 // 09:42: the 09:30 cell has begun
        Assert.Equal("Book 10:00–10:30", first.GetAttribute("data-t"));
        Assert.DoesNotContain(rows[0].QuerySelectorAll(".cx-slot"), s => s.GetAttribute("data-t") == "Book 13:30–14:00");
        first.Click();
        Assert.Equal(new BoardPick("kalosi", At(10), 30), picked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Board_filter_shows_the_rooms_free_now_or_the_ones_i_booked_today(bool phone)
    {
        var api = new BookingSheetTests.Api();
        RoomDayDto Day(string key, params RoomBlockDto[] blocks) => new(key, key, 20, new DateOnly(2026, 12, 15), At(7), At(19), blocks);
        api.Days["kalosi"] = Day("kalosi", new RoomBlockDto(Guid.NewGuid(), "Budget Q1", At(14), At(15), true, true));
        api.Days["toraja"] = Day("toraja", new RoomBlockDto(null, "Booked", At(9), At(10), false, false));
        using var ctx = BookingSheetTests.Context(api);
        ctx.Services.GetRequiredService<PhoneState>().OnPhoneChanged(phone);
        var busy = Room("toraja", "Toraja") with { Access = MeetingRoomAccess.Locked, Now = new(Guid.NewGuid(), "Booked", At(9), At(10), null) };
        var cut = ctx.Render<RoomsTodayBoard>(p => p.Add(c => c.Rooms, new[] { Room("robusta", "Robusta"), Room("kalosi", "Kalosi"), busy })
            .Add(c => c.Now, At(9, 42)).Add(c => c.Zone, Wib));
        string[] Shown() => cut.FindAll(".mrt-room-row").Select(r => r.GetAttribute("data-room")!).ToArray();
        cut.WaitForAssertion(() => Assert.Equal(["All3", "Free now2", "My bookings1"], cut.FindAll(".cx-filter button").Select(b => b.TextContent.Trim()).ToArray()));
        Assert.Equal(["robusta", "kalosi", "toraja"], Shown());

        cut.FindAll(".cx-filter button")[1].Click();
        Assert.Equal(["robusta", "kalosi"], Shown());
        cut.FindAll(".cx-filter button")[2].Click();
        Assert.Equal(["kalosi"], Shown());
        Assert.Equal("true", cut.FindAll(".cx-filter button")[2].GetAttribute("aria-pressed"));
        if (!phone) Assert.Equal("14:00", cut.Find(".cx-busy.sm em").TextContent);   // an hour or less: the start only
    }

    [Fact]
    public void Board_without_my_bookings_says_so_and_offers_to_book()
    {
        using var ctx = BookingSheetTests.Context(new BookingSheetTests.Api());
        string? booked = null;
        var cut = ctx.Render<RoomsTodayBoard>(p => p.Add(c => c.Rooms, new[] { Room("robusta", "Robusta") }).Add(c => c.Now, At(9, 42)).Add(c => c.Zone, Wib)
            .Add(c => c.OnBook, r => booked = r.Key));
        cut.FindAll(".cx-filter button")[2].Click();
        Assert.Equal("You have no bookings today", cut.Find(".cx-none b").TextContent);
        cut.Find(".cx-none button").Click();
        Assert.Equal("robusta", booked);
    }

    [Fact]
    public void Phone_opens_one_room_at_a_time()
    {
        using var ctx = BookingSheetTests.Context(new BookingSheetTests.Api());
        ctx.Services.GetRequiredService<PhoneState>().OnPhoneChanged(true);
        var cut = ctx.Render<RoomsTodayBoard>(p => p.Add(c => c.Rooms, new[] { Room("robusta", "Robusta"), Room("kalosi", "Kalosi") }).Add(c => c.Now, At(9, 42)).Add(c => c.Zone, Wib));
        string[] Open() => cut.FindAll(".cx-ph").Select(b => b.GetAttribute("aria-expanded")!).ToArray();
        Assert.Equal(["true", "false"], Open());
        cut.FindAll(".cx-ph")[1].Click();
        Assert.Equal(["false", "true"], Open());
        cut.FindAll(".cx-ph")[1].Click();
        Assert.Equal(["false", "false"], Open());
        Assert.Empty(cut.FindAll(".cx-pb"));
    }

    private sealed record BoardPick(string Key, DateTime Start, int Minutes);

    [Fact]
    public void Phone_board_is_cards_with_big_free_time_chips()
    {
        var api = new BookingSheetTests.Api();
        api.Days["robusta"] = new RoomDayDto("robusta", "Robusta", 20, new DateOnly(2026, 12, 15), At(7), At(19), [Block(11, 0, 12, 30)]);
        using var ctx = BookingSheetTests.Context(api);
        ctx.Services.GetRequiredService<PhoneState>().OnPhoneChanged(true);
        var cut = ctx.Render<RoomsTodayBoard>(p => p.Add(c => c.Rooms, new[] { Room("robusta", "Robusta", 12, ["video_conf"]) })
            .Add(c => c.Now, At(9, 42)).Add(c => c.Zone, Wib));
        cut.WaitForAssertion(() => Assert.Equal(["10:00–11:00", "12:30–18:00"], cut.FindAll(".cx-chip").Select(c => c.TextContent.Trim()).ToArray()));
        Assert.Empty(cut.FindAll(".cx-board"));
        Assert.Equal("Video conferencing", cut.Find(".cx-pr .cx-fac em").TextContent);
    }

    [Fact]
    public void Quick_sheet_books_the_clicked_slot_and_offers_only_lengths_that_fit()
    {
        var api = new BookingSheetTests.Api();
        var day = new RoomDayDto("kalosi", "Kalosi", 20, new DateOnly(2026, 12, 15), At(7), At(19), [Block(11, 0, 12, 0)]);
        using var ctx = BookingSheetTests.Context(api);
        var booked = new List<string>();
        var cut = ctx.Render<RoomSlotSheet>(p => p.Add(c => c.Room, Room("kalosi", "Kalosi", 20, ["tv"])).Add(c => c.Day, day)
            .Add(c => c.Start, At(10)).Add(c => c.Minutes, 30).Add(c => c.Now, At(9, 42)).Add(c => c.Zone, Wib)
            .Add(c => c.OnBooked, k => booked.Add(k)));
        Assert.Equal("Book Kalosi", cut.Find("#cx-bk-title").TextContent);
        Assert.Equal("20 seats · TV screen", cut.Find(".sh-h small").TextContent);
        Assert.Equal("10:00 – 10:30", cut.Find(".cx-bk-time").TextContent);
        Assert.Contains("Kalosi is free from 10:00 until 11:00", cut.Find(".cx-bk-ok").TextContent);
        var lens = cut.FindAll(".cx-bk-len .qc");
        Assert.Equal([false, false, true], lens.Select(b => b.HasAttribute("disabled")).ToArray());   // 2 h hits 11:00
        lens[1].Click();
        Assert.Equal("Book 10:00–11:00", cut.Find(".cx-bk-go").TextContent.Trim());
        Assert.Contains("everyone’s Calendar", cut.Find(".note-s").TextContent);
        cut.Find(".cx-bk-go").Click();
        cut.WaitForAssertion(() => Assert.Equal(["kalosi"], booked));
        var body = JsonDocument.Parse(api.EventBodies.Single()).RootElement;
        Assert.Equal("room", body.GetProperty("kind").GetString());
        Assert.Equal("Meeting in Kalosi", body.GetProperty("title").GetString());
        Assert.Equal(At(10), body.GetProperty("startAt").GetDateTime().ToUniversalTime());
        Assert.Equal(At(11), body.GetProperty("endAt").GetDateTime().ToUniversalTime());
        Assert.Equal(10, body.GetProperty("reminderMinutes").GetInt32());
    }

    [Fact]
    public void Quick_sheet_says_so_when_someone_booked_the_time_meanwhile_and_reloads_the_day()
    {
        var api = new BookingSheetTests.Api { EventAnswer = (HttpStatusCode.Conflict, """{"code":"room_booked","message":"x"}""") };
        var day = new RoomDayDto("toraja", "Toraja", 20, new DateOnly(2026, 12, 15), At(7), At(19), []);
        using var ctx = BookingSheetTests.Context(api);
        var conflicts = new List<string>();
        var cut = ctx.Render<RoomSlotSheet>(p => p.Add(c => c.Room, Room("toraja", "Toraja")).Add(c => c.Day, day).Add(c => c.Start, At(10))
            .Add(c => c.Now, At(9)).Add(c => c.Zone, Wib).Add(c => c.OnConflict, k => conflicts.Add(k)));
        Assert.Empty(cut.FindAll(".sh-h small"));                                         // no seats/facilities: no facts line
        Assert.Contains("for the rest of the day", cut.Find(".cx-bk-ok").TextContent);
        // Someone else took 10:00–11:00 meanwhile: the server refuses and the day now holds their booking.
        api.Days["toraja"] = day with { Blocks = [Block(10, 0, 11, 0, visible: false)] };
        cut.Find(".cx-bk-go").Click();
        cut.WaitForAssertion(() => Assert.Equal("Someone just booked this time. Pick another slot.", cut.Find(".cx-bk-err").TextContent));
        cut.WaitForAssertion(() => Assert.Equal(["toraja"], conflicts));
        Assert.Empty(cut.FindAll(".cx-bk-ok"));                                           // no longer claims it is free
        Assert.True(cut.Find(".cx-bk-go").HasAttribute("disabled"));
        Assert.Contains(api.Gets, g => g.StartsWith("/api/meeting-rooms/toraja/availability?date=2026-12-15"));
    }

    [Fact]
    public async Task Saving_room_details_writes_an_audit_row_and_a_refused_save_writes_none()
    {
        using var t = new TestDb();
        var bad = await MeetingRoomDetailsEndpoints.SaveAsync(t.Db, "kalosi", new(21, ["tv"]), "A1", "127.0.0.1", default);
        Assert.Equal(400, bad.Status);
        Assert.Equal(404, (await MeetingRoomDetailsEndpoints.SaveAsync(t.Db, "nope", new(4, []), "A1", null, default)).Status);
        Assert.Empty(await t.Verify().AuditLogs.ToListAsync());

        var ok = await MeetingRoomDetailsEndpoints.SaveAsync(t.Db, "kalosi", new(12, ["whiteboard", "tv"]), "A1", "127.0.0.1", default);
        Assert.Equal(200, ok.Status);
        var room = await t.Verify().HallRooms.SingleAsync(r => r.Key == "kalosi");
        Assert.Equal((12, "tv,whiteboard"), (room.Seats, room.Facilities));
        var audit = Assert.Single(await t.Verify().AuditLogs.ToListAsync());
        Assert.Equal(("meetingroom.details", "HallRoom", "kalosi", "A1"), (audit.Action, audit.Entity, audit.EntityId, audit.ActorNik));
        var detail = JsonDocument.Parse(audit.DetailJson!).RootElement;
        Assert.Equal(12, detail.GetProperty("seats").GetInt32());
        Assert.Equal(["tv", "whiteboard"], detail.GetProperty("facilities").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    // ---------------------------------------------------------------- admin

    [Fact]
    public void Admin_fills_in_seats_and_facilities_and_bad_seats_stay_unsaved()
    {
        var api = new AdminApi();
        using var ctx = BookingSheetTests.Context(new BookingSheetTests.Api());
        var http = new HttpClient(api, disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        var cut = ctx.Render<AdminRoomDetails>();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".amr-detail").Count));
        var row = cut.FindAll(".amr-detail")[0];
        Assert.Equal("", row.QuerySelector(".amr-seats input")!.GetAttribute("value"));
        Assert.True(row.QuerySelector(".amr-save")!.HasAttribute("disabled"));

        cut.FindAll(".amr-detail")[0].QuerySelector(".amr-seats input")!.Input("25");
        cut.FindAll(".amr-detail")[0].QuerySelector(".amr-save")!.Click();
        Assert.Contains("Use 1 to 20 seats", cut.Find(".amr-error").TextContent);
        Assert.Empty(api.Puts);

        cut.FindAll(".amr-detail")[0].QuerySelector(".amr-seats input")!.Input("12");
        cut.FindAll(".amr-detail")[0].QuerySelectorAll(".amr-fac").Single(b => b.TextContent.Contains("Whiteboard")).Click();
        cut.FindAll(".amr-detail")[0].QuerySelectorAll(".amr-fac").Single(b => b.TextContent.Contains("TV screen")).Click();
        cut.FindAll(".amr-detail")[0].QuerySelector(".amr-save")!.Click();
        cut.WaitForAssertion(() => Assert.Single(api.Puts));
        Assert.Equal("/api/admin/meeting-rooms/robusta/details", api.Puts[0].Path);
        var body = JsonDocument.Parse(api.Puts[0].Body).RootElement;
        Assert.Equal(12, body.GetProperty("seats").GetInt32());
        Assert.Equal(["tv", "whiteboard"], body.GetProperty("facilities").EnumerateArray().Select(e => e.GetString()).ToArray());
        cut.WaitForAssertion(() => Assert.True(cut.FindAll(".amr-detail")[0].QuerySelector(".amr-save")!.HasAttribute("disabled")));
    }

    private sealed class AdminApi : HttpMessageHandler
    {
        public List<(string Path, string Body)> Puts { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/api/admin/meeting-rooms/details")
                return Json(new[] { new RoomDetailsDto("robusta", "Robusta", null, []), new RoomDetailsDto("kalosi", "Kalosi", 20, ["tv"]) });
            if (request.Method == HttpMethod.Put)
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                lock (Puts) Puts.Add((path, body));
                return Json(new { });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json<T>(T body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json") };
    }
}
