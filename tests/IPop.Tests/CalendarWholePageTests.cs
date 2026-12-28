using Bunit;
using IPop.Web.Components.Calendar;
using IPop.Web.Components.Phone.Calendar;
using Xunit;
using CalendarPage = IPop.Web.Pages.Calendar;

namespace IPop.Tests;

/// #109 PR-2: whole-page Calendar rules that live outside the page so they can be tested alone —
/// chip layout (MaxCols, one-line short events), scroll start, range counts, slots, Display prefs, and the phone week strip.
public class CalendarWholePageTests
{
    private static readonly DateTime Day = new(2026, 12, 16);

    private static CalendarPage.FeedItem Item(string title, int h, int m, int minutes, string source = "personal", string? rsvp = null, bool allDay = false,
        string? kind = null, string? room = null, string? subtitle = null, string? location = null, string? visibility = null, Guid? owner = null) =>
        new($"{title}-{h}{m}", source, "event", title, Day.AddHours(h).AddMinutes(m).ToUniversalTime(), Day.AddHours(h).AddMinutes(m + minutes).ToUniversalTime(), allDay,
            null, subtitle, Guid.NewGuid(), null, rsvp, true, location, null, visibility, owner, kind, room);

    // ---------------------------------------------------------------- layout (S6)

    [Fact]
    public void Week_holds_two_columns_and_day_four_with_a_more_marker_for_the_rest()
    {
        Assert.Equal(2, CalendarLayout.MaxCols("week"));
        Assert.Equal(4, CalendarLayout.MaxCols("day"));
        var four = Enumerable.Range(0, 4).Select(i => Item($"E{i}", 10, 0, 60)).ToList();

        var week = CalendarLayout.Place(four, Day, CalendarLayout.MaxCols("week"));
        Assert.Equal(1, week.Count(p => p.Item is not null));
        var more = Assert.Single(week, p => p.Item is null);
        Assert.Equal(3, more.Hidden);
        Assert.All(week, p => Assert.Equal(2, p.Cols));

        var dayView = CalendarLayout.Place(four, Day, CalendarLayout.MaxCols("day"));
        Assert.Equal(4, dayView.Count(p => p.Item is not null));
        Assert.DoesNotContain(dayView, p => p.Item is null);
    }

    [Fact]
    public void Short_events_are_at_least_22px_and_switch_to_one_line_under_34px()
    {
        var placed = CalendarLayout.Place([Item("Standup", 9, 0, 15), Item("Call", 13, 0, 30), Item("Review", 15, 0, 45), Item("Workshop", 17, 0, 120)], Day, 2);
        var byTitle = placed.ToDictionary(p => p.Item!.Title);
        Assert.Equal(22, byTitle["Standup"].Height);        // 15 min would be 12px: raised to the minimum
        Assert.True(CalendarLayout.IsOneLine(byTitle["Standup"].Height));
        Assert.Equal(22, byTitle["Call"].Height);            // 30 min = 24px - 2px gap
        Assert.True(CalendarLayout.IsOneLine(byTitle["Call"].Height));
        Assert.Equal(34, byTitle["Review"].Height);          // 45 min = 36px - 2px gap: two lines (title + time)
        Assert.False(CalendarLayout.IsOneLine(byTitle["Review"].Height));
        Assert.True(byTitle["Workshop"].Height >= CalendarLayout.DetailPx);
    }

    // ---------------------------------------------------------------- scroll start (S1)

    [Theory]
    [InlineData(8, 17, 10, 0, 7.5)]   // working day 08:00: the grid opens at 07:30 so the 07:00 label is whole
    [InlineData(8, 17, 20, 30, 19.5)] // after hours with today on screen: one hour before now
    [InlineData(8, 17, 5, 15, 4.25)]  // before hours with today on screen
    [InlineData(0, 17, 12, 0, 0)]     // never above midnight
    public void Grid_starts_30_minutes_before_work_or_an_hour_before_now_outside_work(int workStart, int workEnd, int nowH, int nowM, double hours)
    {
        var d = new CalendarDisplay(WorkStartMin: workStart * 60, WorkEndMin: workEnd * 60);
        Assert.Equal(hours * CalendarLayout.HourPx, CalendarLayout.InitialScrollPx(d, todayVisible: true, Day.AddHours(nowH).AddMinutes(nowM)), 3);
    }

    [Fact]
    public void Grid_ignores_the_clock_when_today_is_not_on_screen()
    {
        Assert.Equal(7.5 * CalendarLayout.HourPx, CalendarLayout.InitialScrollPx(CalendarDisplay.Default, todayVisible: false, Day.AddHours(22)));
    }

    // ---------------------------------------------------------------- counts, slots, dots (S3, S4, S11)

    [Fact]
    public void Source_counts_only_cover_the_visible_range()
    {
        var items = new[] { Item("In range", 10, 0, 60, "meetings"), Item("Next week", 10, 0, 60, "meetings") with { StartAt = Day.AddDays(8).ToUniversalTime(), EndAt = Day.AddDays(8).AddHours(1).ToUniversalTime() },
            Item("Other source", 11, 0, 60, "projects") };
        var from = new DateTime(2026, 12, 14); var to = from.AddDays(7);
        Assert.Equal(1, CalendarLayout.CountInRange(items, "meetings", from, to));
        Assert.Equal(1, CalendarLayout.CountInRange(items, "projects", from, to));
        Assert.Equal(0, CalendarLayout.CountInRange(items, "news", from, to));
        Assert.Equal(2, CalendarLayout.CountInRange(items, "meetings", from, to.AddDays(7)));
    }

    [Fact]
    public void Slots_are_30_minutes_and_a_past_slot_opens_at_the_next_full_hour()
    {
        var now = Day.AddHours(15).AddMinutes(41);
        Assert.Equal("09:30", CalendarLayout.SlotLabel(19));
        Assert.Equal(Day.AddHours(9).AddMinutes(30).AddDays(1), CalendarLayout.SlotStart(Day.AddDays(1), 19, now));
        Assert.Equal(Day.AddHours(16), CalendarLayout.SlotStart(Day, 19, now));       // 09:30 today is past: next hour is 16:00
        Assert.True(CalendarLayout.IsPast(Day, 19, now));
        Assert.False(CalendarLayout.IsPast(Day, 31, now));                             // 15:30-16:00 ends after 15:41
    }

    [Theory]
    [InlineData(0, 0)] [InlineData(1, 1)] [InlineData(2, 1)] [InlineData(3, 2)] [InlineData(9, 2)]
    public void Mini_calendar_shows_up_to_two_dots(int events, int dots) => Assert.Equal(dots, CalendarLayout.MiniDots(events));

    [Fact]
    public void Month_cells_hold_as_many_chips_as_their_height_allows()
    {
        Assert.Equal(1, CalendarLayout.MonthChipCap(60));
        Assert.Equal(3, CalendarLayout.MonthChipCap(126)); Assert.Equal(2, CalendarLayout.MonthChipCap(118));
        Assert.Equal(8, CalendarLayout.MonthChipCap(900));
        Assert.Equal(18, CalendarLayout.WeekNumber(new DateTime(2026, 4, 27)));
        Assert.Equal(51, CalendarLayout.WeekNumber(Day));
    }

    [Fact]
    public void Agenda_lines_name_the_kind_and_the_duration()
    {
        Assert.Equal("Meeting room · Arabika · Testing", CalendarLayout.AgendaSub(Item("Sync", 9, 0, 60, "meetings", kind: "room", room: "arabika", subtitle: "Testing")));
        Assert.Equal("Group call", CalendarLayout.AgendaSub(Item("Call", 9, 0, 60, "meetings", kind: "voice")));
        Assert.Equal("In person · Ruang ICT", CalendarLayout.AgendaSub(Item("Visit", 9, 0, 60, "meetings", kind: "inperson", location: "Ruang ICT")));
        Assert.Equal("Projects", CalendarLayout.AgendaSub(Item("Task", 9, 0, 60, "projects")));
        Assert.Equal("Yudi · Followed", CalendarLayout.AgendaSub(Item("Busy", 9, 0, 60, "other", subtitle: "Yudi", owner: Guid.NewGuid())));
        Assert.Equal("45m", CalendarLayout.DurationLabel(Item("a", 9, 0, 45)));
        Assert.Equal("1h", CalendarLayout.DurationLabel(Item("a", 9, 0, 60)));
        Assert.Equal("1h 30m", CalendarLayout.DurationLabel(Item("a", 9, 0, 90)));
        Assert.Null(CalendarLayout.DurationLabel(Item("a", 0, 0, 0, allDay: true)));
    }

    [Fact]
    public void Chip_helpers_mark_private_own_events_and_items_that_leave_calendar()
    {
        Assert.True(CalendarPage.IsPrivateOwn(Item("Dentist", 14, 0, 60, visibility: "private")));
        Assert.False(CalendarPage.IsPrivateOwn(Item("Dentist", 14, 0, 60, visibility: "private", owner: Guid.NewGuid())));
        var task = Item("Deploy", 10, 0, 60, "projects") with { EventId = null, Url = "/projects/1" };
        Assert.True(CalendarPage.NavigatesOut(task));
        Assert.False(CalendarPage.NavigatesOut(Item("Mine", 10, 0, 60)));
    }

    // ---------------------------------------------------------------- drag, new event start, week label

    [Fact]
    public void Dragging_to_the_last_slot_ends_at_23_59_of_the_same_day()
    {
        var now = Day.AddHours(8);
        var day = Day.AddDays(2);
        var (start, end) = CalendarLayout.DragRange(day, 22 * 60 + 30, 1440, now); // 22:30 -> the end of the 23:30 slot = midnight
        Assert.Equal(day.AddHours(22).AddMinutes(30), start);
        Assert.Equal(day.AddHours(23).AddMinutes(59), end);
        Assert.Equal(start.Date, end.Date);
        var (s2, e2) = CalendarLayout.DragRange(day, 11 * 60, 13 * 60, now);
        Assert.Equal((day.AddHours(11), day.AddHours(13)), (s2, e2));
        var (s3, e3) = CalendarLayout.DragRange(day, 23 * 60 + 30, 1440, now); // a single 23:30 slot
        Assert.Equal(day.AddHours(23).AddMinutes(30), s3);
        Assert.Equal(day.AddHours(23).AddMinutes(59), e3);
    }

    [Fact]
    public void Dragging_in_the_past_opens_at_the_next_hour_on_one_day()
    {
        var now = Day.AddHours(15).AddMinutes(41);
        var (start, end) = CalendarLayout.DragRange(Day, 9 * 60, 11 * 60, now);
        Assert.Equal(Day.AddHours(16), start);
        Assert.Equal(Day.AddHours(18), end);
        var late = Day.AddHours(23).AddMinutes(30);
        var (s2, e2) = CalendarLayout.DragRange(Day, 9 * 60, 10 * 60, late); // next hour is tomorrow 00:00
        Assert.Equal(s2.Date, e2.Date);
        Assert.True(e2 > s2 || e2.TimeOfDay == new TimeSpan(23, 59, 0));
    }

    [Fact]
    public void New_event_start_is_never_in_the_past()
    {
        var now = Day.AddHours(15).AddMinutes(41);
        Assert.Equal(Day.AddHours(16), CalendarLayout.NewEventStart(now, Day));                    // today: next hour
        Assert.Equal(Day.AddDays(3).AddHours(9), CalendarLayout.NewEventStart(now, Day.AddDays(3))); // another day ahead: 09:00
        Assert.Equal(Day.AddHours(16), CalendarLayout.NewEventStart(now, Day.AddDays(-7)));        // a past week: back to the next hour
    }

    [Fact]
    public void Week_label_uses_the_middle_of_the_range_so_a_sunday_week_gets_the_right_number()
    {
        var sunWeek = new CalendarDisplay(WeekStartsSunday: true).StartOfWeek(new DateTime(2026, 12, 22)); // Sun 20 Dec
        Assert.Equal(new DateTime(2026, 12, 20), sunWeek);
        Assert.Equal(51, CalendarLayout.WeekNumber(sunWeek));                      // the Sunday still belongs to ISO week 51
        Assert.Equal(52, CalendarLayout.WeekNumber(sunWeek.AddDays(3)));           // Wed 23 Dec: the week as people read it
    }

    // ---------------------------------------------------------------- Display prefs (K4)

    [Fact]
    public void Display_defaults_are_a_08_to_17_week_starting_monday_in_24_hours()
    {
        var d = CalendarDisplay.Default;
        Assert.Equal((null, false, 480, 1020, true, true), (d.DefaultView, d.WeekStartsSunday, d.WorkStartMin, d.WorkEndMin, d.ShowWeekends, d.Hour24));
        Assert.Null(CalendarDisplay.Parse(null));
        Assert.Null(CalendarDisplay.Parse("not json"));
    }

    [Fact]
    public void Display_round_trips_and_repairs_bad_values()
    {
        Assert.Null(new CalendarDisplay(WorkStartMin: 7 * 60).Sanitized().DefaultView); // changing only the hours never picks a view
        var saved = new CalendarDisplay("agenda", true, 7 * 60 + 30, 18 * 60, false, false);
        Assert.Equal(saved, CalendarDisplay.Parse(saved.ToJson()));
        var bad = new CalendarDisplay("sideways", false, 22 * 60 + 40, 10, true, true).Sanitized();
        Assert.Null(bad.DefaultView); // an unknown view is dropped: the last-used view stays
        Assert.Equal(22 * 60 + 30, bad.WorkStartMin);
        Assert.True(bad.WorkEndMin >= bad.WorkStartMin + 60);
        Assert.Equal(22 * 60 + 30 + 60, bad.WorkEndMin);
        Assert.Equal(1440, new CalendarDisplay(WorkStartMin: 23 * 60, WorkEndMin: 24 * 60).Sanitized().WorkEndMin);
    }

    [Fact]
    public void Display_week_start_time_format_and_hour_labels_follow_the_setting()
    {
        var wed = new DateTime(2026, 12, 16, 15, 5, 0);
        Assert.Equal(new DateTime(2026, 12, 14), CalendarDisplay.Default.StartOfWeek(wed));
        Assert.Equal(new DateTime(2026, 12, 13), new CalendarDisplay(WeekStartsSunday: true).StartOfWeek(wed));
        Assert.Equal(new DateTime(2026, 12, 13), new CalendarDisplay(WeekStartsSunday: true).StartOfWeek(new DateTime(2026, 12, 13)));
        Assert.Equal("Sun", new CalendarDisplay(WeekStartsSunday: true).WeekdayShort[0]);
        Assert.Equal("15:05", CalendarDisplay.Default.Time(wed));
        Assert.Equal("3:05 PM", new CalendarDisplay(Hour24: false).Time(wed));
        Assert.Equal("12:00 AM", new CalendarDisplay(Hour24: false).Time(new DateTime(2026, 12, 16, 0, 0, 0)));
        Assert.Equal(["", "01:00", "13:00"], new[] { 0, 1, 13 }.Select(CalendarDisplay.Default.HourLabel));
        Assert.Equal(["", "1 AM", "1 PM", "12 PM"], new[] { 0, 1, 13, 12 }.Select(new CalendarDisplay(Hour24: false).HourLabel));
        Assert.Equal(8 * 60 + 30, CalendarDisplay.ParseMinutes("08:30", 0));
        Assert.Equal(7 * 60, CalendarDisplay.ParseMinutes("07:00:00", 0)); // what a time input with a step reports
        Assert.Equal(99, CalendarDisplay.ParseMinutes("", 99));
    }

    // ---------------------------------------------------------------- phone strip (S15, K6)

    [Fact]
    public void Phone_strip_uses_three_letter_days_a_today_ring_and_at_most_two_dots()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var today = DateTime.Today;
        var many = Enumerable.Range(0, 5).Select(i => Item($"E{i}", 9 + i, 0, 30) with { StartAt = today.AddHours(9 + i).ToUniversalTime(), EndAt = today.AddHours(10 + i).ToUniversalTime() }).ToList();
        var cut = ctx.Render<WeekStripAgenda>(p => p.Add(x => x.Anchor, today).Add(x => x.Items, many));
        var heads = cut.FindAll(".m-calendar-day small").Select(s => s.TextContent.Trim()).ToArray();
        Assert.Equal(7, heads.Length);
        Assert.All(heads, h => Assert.Equal(3, h.Length));
        Assert.Equal(["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"], heads);
        var todayBtn = cut.Find(".m-calendar-day.today");
        Assert.Equal("date", todayBtn.GetAttribute("aria-current"));
        Assert.Equal(2, todayBtn.QuerySelectorAll(".m-calendar-day-dot").Length);
    }

    [Fact]
    public void Phone_strip_can_start_on_sunday_and_shows_banner_title_tap_and_new_event()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var titleTaps = 0; var newTaps = 0;
        var cut = ctx.Render<WeekStripAgenda>(p => p.Add(x => x.Anchor, new DateTime(2026, 12, 18)).Add(x => x.WeekStartsSunday, true).Add(x => x.CanCreate, true)
            .Add(x => x.Banner, b => b.AddMarkupContent(0, "<p class=\"inv\">2 invitations</p>"))
            .Add(x => x.OnTitle, () => titleTaps++).Add(x => x.OnNew, () => newTaps++));
        Assert.Equal("Sun", cut.Find(".m-calendar-day small").TextContent.Trim());
        Assert.Equal("2026-12-13", cut.Find(".m-calendar-day").GetAttribute("data-date"));
        Assert.Contains("2 invitations", cut.Find(".inv").TextContent);
        Assert.True(cut.Markup.IndexOf("inv", StringComparison.Ordinal) < cut.Markup.IndexOf("m-calendar-date", StringComparison.Ordinal)); // banner above the list
        cut.Find(".m-calendar-month").Click(); Assert.Equal(1, titleTaps);
        cut.Find(".m-calendar-new").Click(); Assert.Equal(1, newTaps);
    }

    [Fact]
    public void Phone_cards_carry_the_kind_icon_reply_badge_and_private_badge()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var d = DateTime.Today;
        var meet = Item("Testing", 9, 0, 60, "meetings", rsvp: "pending", kind: "room", room: "arabika", subtitle: "Arabika") with { Kind = "meeting", StartAt = d.AddHours(9).ToUniversalTime(), EndAt = d.AddHours(10).ToUniversalTime() };
        var priv = Item("Dentist", 11, 0, 30, visibility: "private") with { StartAt = d.AddHours(11).ToUniversalTime(), EndAt = d.AddHours(12).ToUniversalTime() };
        var cut = ctx.Render<WeekStripAgenda>(p => p.Add(x => x.Anchor, d).Add(x => x.Items, new[] { meet, priv }));
        var cards = cut.FindAll(".m-calendar-event");
        Assert.Contains("pending", cards[0].ClassList);
        Assert.Contains("r-arabika", cards[0].ClassList);
        Assert.Equal("Reply", cards[0].QuerySelector(".m-calendar-badge")!.TextContent.Trim());
        Assert.Contains("Meeting room", cards[0].TextContent);
        Assert.Contains("Private", cards[1].QuerySelector(".m-calendar-badge")!.TextContent);
    }

    [Fact]
    public void Month_picker_sheet_marks_the_week_and_reports_picks_and_month_moves()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        DateTime? picked = null; var move = 0; var todayTaps = 0;
        var cut = ctx.Render<MonthPickerSheet>(p => p.Add(x => x.Month, new DateTime(2026, 12, 1)).Add(x => x.Anchor, new DateTime(2026, 12, 18))
            .Add(x => x.HasItems, d => d.Day == 22).Add(x => x.OnPick, d => picked = d).Add(x => x.OnMonth, m => move = m).Add(x => x.OnToday, () => todayTaps++));
        Assert.Equal(42, cut.FindAll(".m-cal-picker-day").Count);
        Assert.Equal(7, cut.FindAll(".m-cal-picker-day.in-week").Count);
        Assert.Equal("true", cut.Find(".m-cal-picker-day.sel").GetAttribute("aria-label") is { } l && l.StartsWith("Friday 18 December") ? "true" : "false");
        Assert.Single(cut.FindAll(".m-cal-picker-day .dot"));
        cut.Find("button[aria-label='Friday 25 December 2026']").Click(); Assert.Equal(new DateTime(2026, 12, 25), picked);
        cut.Find("button[aria-label='Next month']").Click(); Assert.Equal(1, move);
        cut.Find(".m-cal-picker-month").Click(); Assert.Equal(1, todayTaps);
    }
}
