// Calendar page — rail helpers: mini calendar, "Show on my calendar" counts, "Find a colleague…" (#109 S3–S5, K1, K2).
using IPop.Web.Components.Calendar;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;

namespace IPop.Web.Pages;

public partial class Calendar
{
    // ── For the child components (CalendarRail, CalendarWeekGrid, CalendarMonthView, CalendarAgendaView) ──
    // A child's own EventCallback re-renders only the child; callbacks made on the page re-render the page too.

    internal PeopleLinks Links => PLinks;
    internal EventCallback Cb(Action a) => EventCallback.Factory.Create(this, a);
    internal EventCallback<T> Cb<T>(Action<T> a) => EventCallback.Factory.Create<T>(this, a);
    internal EventCallback CbAsync(Func<Task> a) => EventCallback.Factory.Create(this, a);
    internal EventCallback<T> CbAsync<T>(Func<T, Task> a) => EventCallback.Factory.Create<T>(this, a);
    internal bool IsPhone => Phone.IsPhone;

    // ── Mini calendar ──

    internal async Task MiniShiftAsync(int dir)
    {
        miniMonth = miniMonth.AddMonths(dir);
        await EnsureLoadedAsync(); // the dots of the month being browsed need their items
    }

    /// Clicking the month title returns to the current month.
    internal async Task MiniThisMonthAsync()
    {
        miniMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
        await EnsureLoadedAsync();
    }

    /// 0 / 1 / 2 dots under a day: none, one or two events, three or more (followed calendars count too).
    internal int MiniDots(DateTime day) =>
        day >= loadedFrom && day < loadedTo ? CalendarLayout.MiniDots(ItemsOn(day, true).Count()) : 0;

    /// The mini calendar's week ribbon: the visible days, drawn as one band (rounded only at its ends).
    internal string MiniBand(DateTime day)
    {
        if (!InRange(day)) return "";
        var first = day == ViewRange().From || day.DayOfWeek == display.FirstDay;
        var last = day == ViewRange().To.AddDays(-1) || day.AddDays(1).DayOfWeek == display.FirstDay;
        return (first ? " band-start" : "") + (last ? " band-end" : "");
    }

    // ── Show on my calendar ──

    /// Items of a source inside the range on screen (not the whole loaded window); 0 is not shown.
    internal int SourceCount(string key)
    {
        var (from, to) = ViewRange();
        return CalendarLayout.CountInRange(Visible.Concat(OverlayItems), key, from, to);
    }

    // ── Find a colleague (view without following, or follow) ──

    internal MemberSearchRow? findPicked;

    internal void FindColleague(MemberSearchRow row) => findPicked = row.Nik == Auth.Me?.Nik ? null : row;

    internal void ViewColleague(MemberSearchRow row)
    {
        findPicked = null;
        Nav.NavigateTo(PLinks.Calendar(row.Nik));
    }

    internal async Task FollowColleagueAsync(MemberSearchRow row)
    {
        findPicked = null;
        if (others.Count >= 20) { Toasts.Show("You can follow up to 20 calendars.", ToastKind.Info); return; }
        await AddOtherAsync(row);
        Toasts.Show($"{row.Name} is in your Calendars list.", ToastKind.Success);
    }

    internal bool IsFollowed(string nik) => others.Any(o => o.Nik == nik);

    // ── Chips ──

    /// Own event marked Private (others see Busy): the chip carries a lock.
    internal static bool IsPrivateOwn(FeedItem i) => i.OwnerNik is null && i.Visibility == "private";

    /// Items that leave Calendar when opened (Projects, Tickets, News…): the chip shows a small ↗ on hover.
    internal static bool NavigatesOut(FeedItem i) => i.OwnerNik is null && i.EventId is null && i.Url is not null;

    internal static string OutLabel(FeedItem i) => $"Opens in {SourceLabel(i.Source)}";

    /// Drag-create on the Day/Week grid: the form opens with the dragged range (a range that starts in the past is treated like a click on the past).
    internal async Task CreateFromDragAsync(DateTime day, int startMin, int endMin)
    {
        if (!CanCreate || PersonMode || endMin <= startMin) return;
        await InvokeAsync(() =>
        {
            var start = day.Date.AddMinutes(startMin);
            var end = day.Date.AddMinutes(endMin);
            if (start < DateTime.Now) { start = CalendarLayout.SlotStart(day, startMin / 30, DateTime.Now); end = start.AddMinutes(Math.Max(30, endMin - startMin)); }
            OpenCreate(start);
            form.EndDate = end.Date; form.EndTime = end.Date == start.Date ? TimeOnly.FromDateTime(end) : new TimeOnly(23, 59);
            StateHasChanged();
        });
    }
}
