// Calendar sharing — "Other calendars" overlay / side by side, the busy popover, per-event
// visibility, the sharing settings dialog and the Find a time assistant in the event form.
using System.Globalization;
using System.Net.Http.Json;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Web;

namespace IPop.Web.Pages;

public partial class Calendar
{
    // ── Client-side mirrors of CalendarSharingEndpoints records ──
    /// Access = what I may see of their calendar (null = busy times only).
    public record OtherCalendar(string Nik, string Name, string? Department, string Color, bool IsVisible, string? Access = null);
    public record PersonBusy(string Nik, string Id, DateTime StartAt, DateTime EndAt, bool AllDay, bool Tentative,
        string Visibility, string? Title, string? Location, Guid? MeetingId, IPop.Web.Components.Calendar.EventTypeTag? Type = null);
    public record SharingSettings(bool NotifyDelegateChanges, bool NotifyShareRequests, bool SharingIntroSeen);
    public record FreeBusyBlock(DateTime StartAt, DateTime EndAt, bool Tentative, IPop.Web.Components.Calendar.EventTypeTag? Type = null);
    public record FreeBusyLane(string Nik, string Name, List<FreeBusyBlock> Blocks);
    public record FreeBusy(List<FreeBusyLane> Lanes, List<DateTime> Suggestions);

    internal static readonly string[] OtherPalette = ["a", "b", "c", "d", "e", "f", "g", "h"];
    internal static readonly (string Key, string Label, string Icon, string Hint)[] VisibilityOptions =
    [
        ("busy", "Normal", "eye", "Everyone sees Busy. People you share with see it as you allowed"),
        ("private", "Private", "lock", "Busy for everyone, even people you share with — except your assistant"),
    ];
    internal const int FatFromHour = 7, FatHours = 12;

    internal List<OtherCalendar> others = [];
    internal List<FeedItem> otherItems = [];
    internal bool sideBySide, listMenu;
    /// Phone: legend, sources and Calendars sit in a sheet behind the "Calendars" button so the grid gets the height.
    internal bool railOpen;
    internal string? otherMenu;
    internal CancellationTokenSource? peopleCts;

    /// One grid column: a day (overlay mode), or in Day "Side by side" one person's calendar.
    internal sealed record GridCol(DateTime Day, bool Split, OtherCalendar? Person);

    internal List<OtherCalendar> VisibleOthers => others.Where(o => o.IsVisible).ToList();
    internal bool SideBySideActive => !PersonMode && view == "day" && sideBySide && VisibleOthers.Count > 0;

    internal List<GridCol> GridColumns(List<DateTime> days) => SideBySideActive
        ? [new GridCol(days[0], true, null), .. VisibleOthers.Select(o => new GridCol(days[0], true, o))]
        : days.Select(d => new GridCol(d, false, null)).ToList();

    internal static bool InCol(GridCol? col, FeedItem i) => col is not { Split: true }
        || (col.Person is null ? i.OwnerNik is null : i.OwnerNik == col.Person.Nik);

    /// Overlay items of the checked people. A meeting I'm in already shows as my own item, so the
    /// overlay copy is dropped unless the columns are split per person.
    internal IEnumerable<FeedItem> OverlayItems
    {
        get
        {
            if (PersonMode) return PersonItems;
            var shown = VisibleOthers.Select(o => o.Nik).ToHashSet();
            var split = SideBySideActive;
            var mine = split ? [] : items.Where(i => i.MeetingId is not null).Select(i => i.MeetingId!.Value).ToHashSet();
            return otherItems.Where(o => shown.Contains(o.OwnerNik!) && (o.MeetingId is not { } m || !mine.Contains(m)));
        }
    }

    internal string ColorOf(string? nik) => others.FirstOrDefault(o => o.Nik == nik)?.Color ?? (PersonMode ? "p" : "a");

    internal string OtherClass(FeedItem i) => i.OwnerNik is null ? (PersonMode ? "mine-behind" : "")
        : i.Type is not null ? $"oc-{ColorOf(i.OwnerNik)} evtype-other has-title"
        : $"oc-{ColorOf(i.OwnerNik)} busy{(i.Kind == "busy-tentative" ? " tentative" : "")}{(i.Title is not ("Busy" or "Tentative") ? " has-title" : "")}";

    internal string OtherName(string? nik) => others.FirstOrDefault(o => o.Nik == nik)?.Name ?? (person?.Key == nik ? person?.Name : null) ?? nik ?? "";

    // ── Loading ──

    internal async Task LoadSharingAsync()
    {
        try
        {
            others = await Auth.GetAsync<List<OtherCalendar>>("/api/calendar/others") ?? [];
        }
        catch { /* sharing is additive: the own calendar still works without it */ }
    }

    internal async Task LoadPeopleAsync()
    {
        peopleCts?.Cancel();
        var cts = peopleCts = new CancellationTokenSource();
        var niks = PersonMode && person is not null ? [person.Key] : VisibleOthers.Select(o => o.Nik).ToList();
        if (niks.Count == 0 || loadedFrom == default) { otherItems = []; return; }
        try
        {
            var url = $"/api/calendar/people?niks={Uri.EscapeDataString(string.Join(',', niks))}" +
                $"&from={Uri.EscapeDataString(loadedFrom.ToUniversalTime().ToString("o"))}&to={Uri.EscapeDataString(loadedTo.ToUniversalTime().ToString("o"))}";
            var res = await Auth.GetAsync<List<PersonBusy>>(url, cts.Token);
            if (cts.IsCancellationRequested || res is null) return;
            otherItems = res.Select(ToFeedItem).ToList();
            StateHasChanged();
        }
        catch { /* overlay is best effort; the next navigation retries */ }
    }

    internal FeedItem ToFeedItem(PersonBusy p) => new(
        $"other:{p.Nik}:{p.Id}", "other", p.Tentative ? "busy-tentative" : "busy",
        p.Title ?? p.Type?.Name ?? (p.Tentative ? "Tentative" : "Busy"), p.StartAt, p.EndAt, p.AllDay,
        null, OtherName(p.Nik), null, p.MeetingId, null, false, p.Location, null, p.Visibility, p.Nik, Type: p.Type);

    // ── Other calendars list ──

    internal async Task OpenColleaguesAsync()
    {
        if (addressBook is null) return;
        var remaining = Math.Max(0, 20 - others.Count);
        if (remaining == 0) { Toasts.Show("You can follow up to 20 calendars.", ToastKind.Info); return; }
        var existing = others.Select(o => o.Nik).Append(Auth.Me?.Nik ?? "");
        var selected = await addressBook.PickAsync("Add calendar", existing, remaining, "Follow");
        foreach (var person in selected) await AddOtherAsync(person);
    }

    internal async Task AddOtherAsync(MemberSearchRow row)
    {
        if (row.Nik == Auth.Me?.Nik || others.Any(o => o.Nik == row.Nik)) return;
        try
        {
            using var res = await Auth.SendAsync(HttpMethod.Post, "/api/calendar/others", new { nik = row.Nik });
            if (!res.IsSuccessStatusCode) { Toasts.Show(await ErrorAsync(res), ToastKind.Error); return; }
            others = await res.Content.ReadFromJsonAsync<List<OtherCalendar>>() ?? others;
            await LoadPeopleAsync();
        }
        catch { Toasts.Show("Could not add that calendar. Try again.", ToastKind.Error); }
    }

    internal Task ToggleOtherAsync(OtherCalendar o) => UpdateOtherAsync(o, new { isVisible = !o.IsVisible });

    internal async Task SetOtherColorAsync(OtherCalendar o, string color)
    {
        await UpdateOtherAsync(o, new { color });
        otherMenu = null;
    }

    internal async Task UpdateOtherAsync(OtherCalendar o, object body)
    {
        var res = await Auth.SendAsync(HttpMethod.Put, $"/api/calendar/others/{Uri.EscapeDataString(o.Nik)}", body);
        if (!res.IsSuccessStatusCode) { Toasts.Show("Could not update that calendar.", ToastKind.Error); return; }
        others = await res.Content.ReadFromJsonAsync<List<OtherCalendar>>() ?? others;
        await LoadPeopleAsync();
    }

    internal async Task RemoveOtherAsync(OtherCalendar o)
    {
        otherMenu = null;
        var res = await Auth.SendAsync(HttpMethod.Delete, $"/api/calendar/others/{Uri.EscapeDataString(o.Nik)}");
        if (!res.IsSuccessStatusCode) { Toasts.Show("Could not remove that calendar.", ToastKind.Error); return; }
        others = await res.Content.ReadFromJsonAsync<List<OtherCalendar>>() ?? others;
        otherItems.RemoveAll(i => i.OwnerNik == o.Nik);
    }

    internal async Task SetSideBySideAsync(bool on)
    {
        sideBySide = on;
        listMenu = false;
        await SavePrefsAsync();
    }

    /// The short line under a followed calendar's name.
    internal static string AccessShort(string? access) => access switch
    {
        "titles" => "Titles", "view" => "All details", "edit" => "You can edit", "full" => "You act for them", _ => "Busy times only",
    };

    // ── Busy popover ──

    internal FeedItem? pop;
    internal double popX, popY;

    internal void OpenPopover(FeedItem item, MouseEventArgs? e)
    {
        pop = item;
        popX = (e?.ClientX ?? 200) + 8;
        popY = (e?.ClientY ?? 200) + 8;
    }

    internal FeedItem? PopMine => pop?.MeetingId is { } mid ? items.FirstOrDefault(i => i.MeetingId == mid && i.EventId is not null) : null;

    internal async Task OpenPopMineAsync()
    {
        var mine = PopMine; pop = null;
        if (mine is not null) await OpenItemAsync(mine);
    }

    internal async Task MeetWithAsync(string nik, string name, DateTime? start = null)
    {
        pop = null; otherMenu = null;
        if (PersonMode) { pendingInvite = (nik, name, start); anchor = (start ?? DateTime.Today).Date; Nav.NavigateTo("/calendar"); return; }
        OpenCreate(start ?? DefaultStart());
        AddPerson(new MemberSearchRow(nik, name, null, null));
        await Task.CompletedTask;
    }

    internal static string VisLabel(string? v) => v switch
    {
        "private" => "Private — Busy for everyone, except your assistant",
        _ => "Normal — people you share with see it as you allowed",
    };

    internal static string VisIcon(string? v) => v == "private" ? "lock" : "eye";

    internal const string DefaultFormVisibility = "busy";

    // ── Find a time ──

    internal FreeBusy? fat;
    internal DateTime fatDay, fatFrom;
    internal bool fatLoading;
    internal string fatKey = "";

    internal bool ShowFindATime => editing && !form.AllDay && string.IsNullOrEmpty(form.RoomIdText) && form.People.Count > 0;

    internal int FormMinutes
    {
        get
        {
            var s = form.StartDate.Date.Add(form.StartTime.ToTimeSpan());
            var e = form.EndDate.Date.Add(form.EndTime.ToTimeSpan());
            return Math.Clamp((int)(e - s).TotalMinutes, 15, 480);
        }
    }

    internal async Task LoadFreeBusyAsync(DateTime? day = null)
    {
        if (form.People.Count == 0) { fat = null; return; }
        fatDay = (day ?? form.StartDate).Date;
        if (fatDay < DateTime.Today) fatDay = DateTime.Today;
        var niks = string.Join(',', form.People.Select(p => p.Nik));
        var key = $"{niks}|{FormMinutes}|{form.MeetingId}";
        // Lanes cover a week from the first loaded day; stepping inside it needs no refetch.
        if (fat is not null && key == fatKey && fatDay >= fatFrom && fatDay < fatFrom.AddDays(7)) return;
        fatLoading = true;
        StateHasChanged();
        try
        {
            var from = fatDay; var to = fatDay.AddDays(7);
            var url = $"/api/calendar/freebusy?niks={Uri.EscapeDataString(niks)}&minutes={FormMinutes}" +
                $"&from={Uri.EscapeDataString(from.ToUniversalTime().ToString("o"))}&to={Uri.EscapeDataString(to.ToUniversalTime().ToString("o"))}" +
                (form.MeetingId is { } mid ? $"&meeting={mid}" : "");
            var res = await Auth.GetAsync<FreeBusy>(url);
            if (res is not null) { fat = res; fatFrom = from; fatKey = key; }
        }
        catch { Toasts.Show("Could not load availability.", ToastKind.Error); }
        finally { fatLoading = false; }
    }

    internal Task FatShiftAsync(int days)
    {
        var d = fatDay.AddDays(days);
        while (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) d = d.AddDays(days < 0 ? -1 : 1);
        return d < DateTime.Today ? Task.CompletedTask : LoadFreeBusyAsync(d);
    }

    internal void ApplySlot(DateTime utc)
    {
        var minutes = FormMinutes;
        var s = utc.ToLocalTime();
        var e = s.AddMinutes(minutes);
        form.StartDate = s.Date; form.StartTime = TimeOnly.FromDateTime(s);
        form.EndDate = e.Date; form.EndTime = TimeOnly.FromDateTime(e);
        fatDay = s.Date;
    }

    /// left/width (in % of the 07:00–19:00 track) of a block on <see cref="fatDay"/>, or null when outside.
    internal (string Left, string Width)? FatSpan(DateTime startUtc, DateTime endUtc)
    {
        var t0 = fatDay.AddHours(FatFromHour);
        var s = Math.Max((startUtc.ToLocalTime() - t0).TotalHours, 0);
        var e = Math.Min((endUtc.ToLocalTime() - t0).TotalHours, FatHours);
        if (e <= s) return null;
        string P(double v) => (100 * v / FatHours).ToString("0.##", CultureInfo.InvariantCulture) + "%";
        return (P(s), P(e - s));
    }

    internal (string Left, string Width)? FatProposal()
    {
        var s = form.StartDate.Date.Add(form.StartTime.ToTimeSpan());
        var e = form.EndDate.Date.Add(form.EndTime.ToTimeSpan());
        return s.Date != fatDay || e <= s ? null : FatSpan(s.ToUniversalTime(), e.ToUniversalTime());
    }

    internal bool ProposalClashes(FreeBusyLane lane)
    {
        var s = form.StartDate.Date.Add(form.StartTime.ToTimeSpan()).ToUniversalTime();
        var e = form.EndDate.Date.Add(form.EndTime.ToTimeSpan()).ToUniversalTime();
        return lane.Blocks.Any(b => b.StartAt < e && b.EndAt > s);
    }
}
