// Calendar page — feed loading, view ranges, day-grid layout and the event drawer.
// _Imports.razor only reaches .razor files, so usings are restated here.
using System.Globalization;
using System.Net.Http.Json;
using IPop.Web.Components;
using IPop.Web.Components.Calendar;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Calendar
{
    [CascadingParameter] public IPop.Web.Layout.MainLayout Layout { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "date")] public string? DateQuery { get; set; }
    [SupplyParameterFromQuery(Name = "event")] public Guid? EventQuery { get; set; }
    [SupplyParameterFromQuery(Name = "manage")] public string? ManageQuery { get; set; }
    [SupplyParameterFromQuery(Name = "invite")] public string? InviteQuery { get; set; }
    /// With event=: open its form (Calls › Scheduled "Edit"), when the viewer may edit it.
    [SupplyParameterFromQuery(Name = "edit")] public int? EditQuery { get; set; }

    // ── Client-side mirrors of the API records (Web does not reference IPop.Api) ──
    public record FeedItem(string Id, string Source, string Kind, string Title, DateTime StartAt, DateTime EndAt, bool AllDay,
        string? Url, string? Subtitle, Guid? EventId, Guid? MeetingId, string? Rsvp, bool CanEdit, string? Location, string? Link,
        string? Visibility = null, Guid? OwnerId = null, string? MeetingKind = null, string? RoomKey = null, string? ExtKey = null,
        bool IsHoliday = false, EventTypeTag? Type = null)
    {
        /// Timed items are shown in local time; all-day items are calendar dates (stored as UTC midnight).
        public DateTime Start => AllDay ? StartAt.Date : StartAt.ToLocalTime();
        public DateTime End => AllDay ? EndAt.Date : EndAt.ToLocalTime();
    }
    /// Nik: admin-only (or my own); people are keyed by UserId.
    public record Person(Guid UserId, string? Nik, string Name, string Rsvp, string? RespondedBy = null);
    public record EventDetail(Guid Id, string Title, DateTime StartAt, DateTime EndAt, bool AllDay, string? Location, string? Link,
        string? Notes, int? ReminderMinutes, Guid? RoomId, string? RoomName, Guid? MeetingId, string? MeetingStatus,
        string OwnerName, bool CanEdit, List<Person> Attendees, string Visibility = "busy",
        string? OwnerNik = null, string? CreatedBy = null, string? SentBy = null, string? UpdatedBy = null, string? DelegateLevel = null,
        string? DelegateForNik = null, string? DelegateForName = null, Guid? SeriesId = null, string? Recurrence = null, string? RecurrenceText = null,
        ExternalInfo? External = null, string? MeetingKind = null, string? RoomKey = null, Guid? CustomTypeId = null, EventTypeTag? Type = null,
        Guid? OwnerId = null, Guid? DelegateForId = null);
    /// Booked in iDesk (Zoom or an ICT visit): read-only here; Url manages it there. People by name only.
    /// Label: "MDaemon · Calendar" for connected calendars (#110), null for iDesk.
    public record ExternalInfo(string Source, string? Url, List<ExternalPerson> People, bool CanSetPrivacy, string? Label = null, bool IsFree = false);
    public record ExternalPerson(string Name, Guid? UserId, bool Booker, bool Me);

    internal sealed record SourceDef(string Key, string Label, string Icon);
    internal static readonly SourceDef[] Sources =
    [
        new("personal", "My events", "calendar"),
        new("meetings", "Meetings", "video"),
        new("chat", "Chat groups", "message-circle"),
        new("projects", "Projects", "kanban"),
        new("mail", "Scheduled mail", "mail"),
        new("news", "News & Memos", "newspaper"),
        new("tickets", "Tickets", "life-buoy"),
        new("notes", "Notes to-dos", "square-check"),
        new("idesk", "iDesk bookings", "headset"),
        new("holidays", "Holidays", "party-popper"),
    ];
    internal static readonly (string, string)[] Views = [("day", "Day"), ("week", "Week"), ("month", "Month"), ("agenda", "Agenda")];
    internal static readonly (string, string)[] RsvpOptions = [("accept", "Yes"), ("maybe", "Maybe"), ("decline", "No")];
    // Built on first use: a static initializer here would run before ReminderOptions below is set.
    internal static List<AppOption>? reminderSelect;
    internal static List<AppOption> ReminderSelect => reminderSelect ??= ReminderOptions.Select(r => new AppOption(r.Item1.ToString(), r.Item2)).ToList();

    internal List<AppOption> ChatGroupSelect =>
        [new("", "None", "Just you, or invite people below", "user"),
         .. ChatSvc.GroupRooms.Select(r => new AppOption(r.Id.ToString(), r.Name ?? "Group", "Everyone in the group is invited", "message-circle"))];

    internal static readonly (int, string)[] ReminderOptions =
        [(0, "None"), (5, "5 minutes before"), (10, "10 minutes before"), (15, "15 minutes before"), (30, "30 minutes before"),
         (60, "1 hour before"), (120, "2 hours before"), (1440, "1 day before")];
    internal string[] WeekdayShort => display.WeekdayShort;
    internal const double HourPx = CalendarLayout.HourPx;
    internal const string PrefsKey = "ipop.calendar.prefs";

    internal string view = "week";
    /// Calendar settings › Display (working hours, week start, weekends, time format); see CalendarDisplay.
    internal CalendarDisplay display = CalendarDisplay.Default;
    internal DateTime anchor = DateTime.Today;
    internal DateTime miniMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    internal List<FeedItem> items = [];
    internal HashSet<string> hidden = [];
    internal bool loadingFeed, loadError, scrollPending = true;
    internal DateTime loadedFrom, loadedTo;
    internal CancellationTokenSource? loadCts;
    internal System.Threading.Timer? nowTimer;

    // Drawer state
    internal bool drawerOpen, editing, saving;
    // Exit animation: the drawer markup stays for DrawerExitMs after closing (micro-interactions #4).
    internal const int DrawerExitMs = 180;
    internal bool drawerClosing;
    internal CancellationTokenSource? drawerExitCts;
    // #10: the event just saved pops onto the grid once.
    internal Guid? justSavedId;
    internal EventDetail? detail;
    internal EventForm form = new();
    internal string? formError;

    protected override async Task OnInitializedAsync()
    {
        Layout.SetHeader("Calendar", "Everything scheduled across iPop");
        Phone.Changed += PhoneChanged;
        if (DateTime.TryParseExact(DateQuery, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) anchor = d.Date;
        miniMonth = new(anchor.Year, anchor.Month, 1);
        await LoadPrefsAsync();
        await Task.WhenAll(LoadSharingAsync(), LoadManagedAsync(), LoadIntroAsync(), LoadPersonAsync(), LoadConnectedAsync(), LoadEventTypesAsync());
        if (ManagedFromQuery() is { } mc) managing = mc;
        await LoadAsync();
        // Now line and "Awaiting reply" drift with the clock; refresh every minute.
        nowTimer = new System.Threading.Timer(_ => InvokeAsync(() => { clockNow = DateTime.UtcNow; StateHasChanged(); }), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        _ = ChatSvc.GroupRooms.Count == 0 ? ChatSvc.LoadRoomsAsync() : Task.CompletedTask;
        calendarSub = Auth.On(IPop.Application.Realtime.RealtimeEvents.CalendarChanged, OnCalendarChanged);
        // The first address is applied here, once the calendar is loaded; later ones in OnParametersSetAsync.
        lastCalendarAddress = Nav.Uri + "|" + PersonNik; lastPersonNik = PersonNik;
        initialized = true;
        await ApplyAddressQueryAsync();
    }

    /// "Invite to meeting" from a person's calendar: the form opens on the main calendar.
    internal static (Guid UserId, string Name, DateTime? Start)? pendingInvite;

    internal string? lastPersonNik;

    /// Clock for the meeting detail's countdown and Join window (the minute timer refreshes it).
    internal DateTime clockNow = DateTime.UtcNow;

    internal string? lastCalendarAddress;
    internal string? mobilePersonAddress;

    protected override async Task OnParametersSetAsync()
    {
        // Query navigation reuses this component too, not just person navigation.
        // Blazor can call this with the new address before the route parameter catches up; key on both.
        var address = Nav.Uri + "|" + PersonNik;
        if (!initialized || lastCalendarAddress == address) return;
        lastCalendarAddress = address;
        var personChanged = PersonNik != lastPersonNik;
        lastPersonNik = PersonNik;
        if (personChanged)
        {
            mobilePersonAddress = null;
            CloseDrawer(); pop = null; otherItems = []; otherMenu = null; listMenu = false;
            if (!PersonMode) Layout.SetHeader("Calendar", "Everything scheduled across iPop");
            await LoadPersonAsync();
        }
        var dateChanged = DateTime.TryParseExact(DateQuery, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d) && anchor != d.Date;
        if (dateChanged) { anchor = d.Date; miniMonth = new(anchor.Year, anchor.Month, 1); }
        var nextManaging = ManagedFromQuery();
        var managerChanged = managing != nextManaging;
        managing = nextManaging;
        if (personChanged || dateChanged || managerChanged) await LoadAsync();
        await ApplyAddressQueryAsync();
    }

    internal bool initialized;

    /// Opens whatever the address asks for: an event, a person to invite, or a prefilled new meeting.
    internal async Task ApplyAddressQueryAsync()
    {
        await OpenFromQueryAsync();
        ApplySettingsQuery();
        if (!PersonMode && pendingInvite is { } pi)
        {
            pendingInvite = null; await MeetWithAsync(pi.UserId, pi.Name, pi.Start);
        }
        else if (PLinks.Nik(InviteQuery) is { } inviteNik)
        {
            var who = await Auth.GetAsync<PersonInfo>($"/api/calendar/person/{Uri.EscapeDataString(inviteNik)}");
            if (who is not null && !who.Self && who.Id != Guid.Empty) await MeetWithAsync(who.Id, who.Name);
        }
        if (EventQuery is { } eid)
        {
            await OpenEventAsync(eid);
            if (EditQuery == 1 && detail is { CanEdit: true }) StartEdit();
        }
        else await OpenFromComposeQueryAsync();
    }

    // ── Live refresh (calendarChanged) ──
    // Someone created/moved/cancelled an event I own or attend. Re-fetch the loaded window
    // quietly (no spinner, no scroll reset); an open drawer keeps its state, and a read-only
    // drawer re-reads its event. Debounced so a burst triggers one reload.
    internal IDisposable? calendarSub;
    internal CancellationTokenSource? liveCts;

    internal void OnCalendarChanged()
    {
        liveCts?.Cancel(); liveCts?.Dispose();
        var t = new CancellationTokenSource(); liveCts = t;
        _ = InvokeAsync(async () =>
        {
            try { await Task.Delay(400, t.Token); } catch (OperationCanceledException) { return; }
            await LiveRefreshAsync();
        });
    }

    internal async Task LiveRefreshAsync()
    {
        if (loadingFeed || items.Count == 0 && loadError) return;
        var from = loadedFrom; var to = loadedTo;
        if (from == default || to <= from) return;
        try
        {
            var who = managing?.UserId;
            var res = await Auth.GetAsync<List<FeedItem>>(FeedUrl(from, to));
            // A navigation-triggered load (or a switch of managed calendar) started meanwhile: it owns the result.
            if (who != managing?.UserId) return;
            if (res is null || loadingFeed || from != loadedFrom || to != loadedTo) return;
            items = res;
            _ = LoadPeopleAsync();

            // Refresh a read-only drawer in place; never touch the editor or a save in flight.
            if (drawerOpen && !editing && !saving && detail is { } open)
            {
                var d = await Auth.GetAsync<EventDetail>($"/api/calendar/events/{open.Id}");
                if (drawerOpen && !editing && detail?.Id == open.Id)
                {
                    if (d is not null) detail = d;
                    else { CloseDrawer(); Toasts.Show("That event was removed.", ToastKind.Info); }
                }
            }
            StateHasChanged();
        }
        catch { /* background refresh — the next event or navigation will catch up */ }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await JS.InvokeVoidAsync("ipop.icons");
        await SyncPhoneCalendar();
        if (PersonMode && mobilePersonAddress != PersonNik)
        {
            mobilePersonAddress = PersonNik;
            if (await JS.InvokeAsync<bool>("ipop.mobile.isMobile") && view != "day")
            {
                // Person calendars start in Day on phones without overwriting my saved preference.
                view = "day"; scrollPending = true;
                await LoadAsync();
                StateHasChanged();
            }
        }
        if (firstRender) { shortcutsRef = DotNetObjectReference.Create(this); await JS.InvokeVoidAsync("ipop.calendar.shortcuts", shortcutsRef); }
        if (scrollPending && view is "day" or "week" && !loadingFeed)
        {
            scrollPending = false;
            // Start the hour grid 30 minutes before the working day (07:30 -> label 07:00 whole), or near "now" outside it.
            var px = CalendarLayout.InitialScrollPx(display, VisibleDays().Contains(DateTime.Today), DateTime.Now);
            await JS.InvokeVoidAsync("ipop.calendar.scrollGrid", "cal-grid-scroll", px);
        }
    }

    internal DotNetObjectReference<Calendar>? shortcutsRef;

    /// Keyboard shortcuts (T today, ←/→ period, D/W/M/A view, N new event). Deliberately not shown anywhere in the UI.
    [JSInvokable]
    public async Task OnShortcut(string key)
    {
        if (drawerOpen || settingsOpen || scopeTcs is not null || Phone.IsPhone) return;
        switch (key)
        {
            case "t": await GoToday(); break;
            case "ArrowLeft": await ShiftAsync(-1); break;
            case "ArrowRight": await ShiftAsync(1); break;
            case "d": await SetViewAsync("day"); break;
            case "w": await SetViewAsync("week"); break;
            case "m": await SetViewAsync("month"); break;
            case "a" when !PersonMode: await SetViewAsync("agenda"); break;
            case "n" when CanCreate && !PersonMode: OpenCreate(DefaultStart()); break;
        }
        StateHasChanged();
    }

    public void Dispose()
    {
        Phone.Changed -= PhoneChanged;
        if (phoneChromeHidden) _ = JS.InvokeVoidAsync("ipop.mobile.hideTabbar", false);
        nowTimer?.Dispose();
        if (shortcutsRef is not null) { _ = JS.InvokeVoidAsync("ipop.calendar.shortcutsOff").AsTask().ContinueWith(_ => { }); shortcutsRef.Dispose(); }
        loadCts?.Cancel();
        loadCts?.Dispose();
        calendarSub?.Dispose();
        liveCts?.Cancel();
        liveCts?.Dispose();
        peopleCts?.Cancel();
        drawerExitCts?.Cancel();
    }

    // ── Preferences (view + hidden sources) in localStorage ──

    internal sealed class Prefs { public string? View { get; set; } public List<string>? Hidden { get; set; } public bool SideBySide { get; set; } public bool? SourcesOpen { get; set; } }

    internal async Task LoadPrefsAsync()
    {
        try
        {
            await LoadDisplayAsync();
            var json = await Auth.GetUserSettingAsync(PrefsKey);
            if (string.IsNullOrEmpty(json)) return;
            var p = System.Text.Json.JsonSerializer.Deserialize<Prefs>(json);
            if (p?.View is "day" or "week" or "month" or "agenda") view = p.View;
            if (p?.Hidden is not null) hidden = p.Hidden.ToHashSet();
            sideBySide = p?.SideBySide ?? false;
            sourcesOpen = p?.SourcesOpen ?? true;
        }
        catch { /* corrupt prefs: keep defaults */ }
    }

    internal async Task SavePrefsAsync()
    {
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new Prefs { View = view, Hidden = hidden.ToList(), SideBySide = sideBySide, SourcesOpen = sourcesOpen });
            await Auth.SetUserSettingAsync(PrefsKey, json);
        }
        catch { }
    }

    /// Settings › Display: read at start and again whenever the settings sheet reports a change.
    /// Only once the user has saved a Display setting does its Default view replace the last-used view.
    internal async Task LoadDisplayAsync(bool applyView = true)
    {
        var saved = CalendarDisplay.Parse(await Auth.GetUserSettingAsync(CalendarDisplay.Key));
        display = saved ?? CalendarDisplay.Default;
        if (saved?.DefaultView is { } v && applyView) view = v; // only a view the user chose replaces the last-used one
    }

    internal bool sourcesOpen = true;

    internal async Task ToggleSourcesOpenAsync()
    {
        sourcesOpen = !sourcesOpen;
        await SavePrefsAsync();
    }

    internal async Task ToggleSourceAsync(string key)
    {
        if (!hidden.Remove(key)) hidden.Add(key);
        await SavePrefsAsync();
    }

    // ── Ranges & navigation ──

    internal DateTime StartOfWeek(DateTime d) => display.StartOfWeek(d);

    internal (DateTime From, DateTime To) ViewRange() => Phone.IsPhone && !phoneGrid
        ? (StartOfWeek(anchor), StartOfWeek(anchor).AddDays(7))
        : view switch
    {
        "day" => (anchor, anchor.AddDays(1)),
        "week" => (StartOfWeek(anchor), StartOfWeek(anchor).AddDays(7)),
        "month" => (MonthCells(anchor).First(), MonthCells(anchor).Last().AddDays(1)),
        _ => (anchor, anchor.AddDays(30)),
    };

    internal IEnumerable<DateTime> VisibleDays()
    {
        var (from, to) = ViewRange();
        // "Show weekends" off only trims the Week grid; Day, Month and the phone strip keep every day.
        var trim = !display.ShowWeekends && view == "week" && !(Phone.IsPhone && !phoneGrid);
        for (var d = from; d < to; d = d.AddDays(1))
            if (!trim || d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) yield return d;
    }

    internal List<DateTime> MonthCells(DateTime month)
    {
        var first = new DateTime(month.Year, month.Month, 1);
        var start = StartOfWeek(first);
        return Enumerable.Range(0, 42).Select(i => start.AddDays(i)).ToList();
    }

    internal bool InRange(DateTime d) { var (f, t) = ViewRange(); return view != "agenda" && d >= f && d < t; }

    internal string RangeLabel
    {
        get
        {
            var (from, to) = ViewRange();
            var last = to.AddDays(-1);
            return view switch
            {
                "day" => anchor.ToString("dddd, d MMMM yyyy"),
                "month" => anchor.ToString("MMMM yyyy"),
                _ when from.Year != last.Year => $"{from:d MMM yyyy} – {last:d MMM yyyy}",
                _ when from.Month != last.Month => $"{from:d MMM} – {last:d MMM yyyy}",
                _ => $"{from.Day} – {last:d MMMM yyyy}",
            };
        }
    }

    internal async Task ShiftAsync(int dir)
    {
        anchor = view switch
        {
            "day" => anchor.AddDays(dir),
            "week" => anchor.AddDays(7 * dir),
            "month" => new DateTime(anchor.Year, anchor.Month, 1).AddMonths(dir),
            _ => anchor.AddDays(7 * dir),
        };
        miniMonth = new(anchor.Year, anchor.Month, 1);
        await EnsureLoadedAsync();
    }

    internal async Task GoToday()
    {
        anchor = DateTime.Today;
        miniMonth = new(anchor.Year, anchor.Month, 1);
        scrollPending = true;
        await EnsureLoadedAsync();
    }

    internal async Task SetViewAsync(string v)
    {
        view = v;
        scrollPending = true;
        await SavePrefsAsync();
        await EnsureLoadedAsync();
    }

    internal async Task PickDate(DateTime d)
    {
        anchor = d;
        if (view == "month" && d.Month != miniMonth.Month) miniMonth = new(d.Year, d.Month, 1);
        await EnsureLoadedAsync();
    }

    internal async Task ShowAgendaAsync(DateTime d)
    {
        anchor = d;
        await SetViewAsync("agenda");
    }

    internal async Task PickDayView(DateTime d)
    {
        anchor = d;
        await SetViewAsync("day");
    }

    // ── Loading ──

    /// Loads the visible range padded to whole months so the mini calendar dots and quick
    /// navigation reuse one fetch; refetches only when the view leaves the loaded window.
    internal async Task EnsureLoadedAsync()
    {
        var (from, to) = ViewRange();
        var miniFrom = MonthCells(miniMonth).First();
        var miniTo = MonthCells(miniMonth).Last().AddDays(1);
        if (items.Count > 0 && !loadError && from >= loadedFrom && to <= loadedTo && miniFrom >= loadedFrom && miniTo <= loadedTo) return;
        await LoadAsync();
    }

    internal async Task LoadAsync()
    {
        var (from, to) = ViewRange();
        var windowFrom = new[] { from, MonthCells(miniMonth).First(), MonthCells(anchor).First() }.Min();
        var windowTo = new[] { to, MonthCells(miniMonth).Last().AddDays(1), MonthCells(anchor).Last().AddDays(1) }.Max();
        loadCts?.Cancel();
        loadCts = new CancellationTokenSource();
        var ct = loadCts.Token;
        loadingFeed = true; loadError = false;
        StateHasChanged();
        try
        {
            var res = await Auth.GetAsync<List<FeedItem>>(FeedUrl(windowFrom, windowTo), ct);
            if (ct.IsCancellationRequested) return;
            if (res is null) { loadError = true; return; }
            items = res;
            loadedFrom = windowFrom; loadedTo = windowTo;
            _ = LoadPeopleAsync();
        }
        catch (OperationCanceledException) { }
        catch { loadError = true; }
        finally
        {
            if (!ct.IsCancellationRequested) { loadingFeed = false; StateHasChanged(); }
        }
    }

    // ── Item queries ──

    /// On someone's calendar page my own items only show (faintly) when "Show my calendar too" is on.
    internal IEnumerable<FeedItem> Visible => PersonMode
        ? (showMineBehind ? items.Where(i => i.Source is "personal" or "meetings" or "chat") : [])
        : items.Where(i => !hidden.Contains(i.Source) && (i.ExtKey is null || !hidden.Contains(i.ExtKey)));

    internal static bool IsAllDayLike(FeedItem i) => i.AllDay || (i.End - i.Start).TotalHours >= 24;

    /// Whether an item shows on a local calendar day. All-day items are dates with an exclusive end (a Google holiday
    /// 2026-12-25..2026-12-26 is on the 25th only, whatever the browser's zone); a zero-length item shows on its start day.
    internal static bool OccursOn(FeedItem i, DateTime day) =>
        i.Start < day.AddDays(1) && (i.End > day || (i.End == i.Start && i.Start.Date == day));

    /// withOthers adds the checked people's busy blocks (day/week/month grids only); col narrows to
    /// one person's column in Day "Side by side".
    internal IEnumerable<FeedItem> ItemsOn(DateTime day, bool withOthers = false, GridCol? col = null) =>
        (withOthers ? Visible.Concat(OverlayItems) : Visible)
        .Where(i => InCol(col, i))
        .Where(i => OccursOn(i, day))
        .OrderBy(i => IsAllDayLike(i) ? 0 : 1).ThenBy(i => i.Start).ThenBy(i => i.Title);

    internal IEnumerable<FeedItem> AllDayOn(DateTime day, GridCol? col = null) => ItemsOn(day, true, col).Where(IsAllDayLike);

    internal bool HasItems(DateTime day) => day >= loadedFrom && day < loadedTo && ItemsOn(day).Any();

    internal List<FeedItem> UpcomingPending => items
        .Where(i => i.Rsvp == "pending" && i.End > DateTime.Now)
        .OrderBy(i => i.Start).Take(5).ToList();

    internal int MaxCols => CalendarLayout.MaxCols(view);

    /// Timed items for one day laid out in side-by-side columns (rules in CalendarLayout).
    internal List<Placed> LayoutDay(DateTime day, GridCol? gridCol = null) =>
        CalendarLayout.Place(ItemsOn(day, true, gridCol).Where(i => !IsAllDayLike(i)), day, MaxCols);

    /// Agenda groups for 30 days from the anchor: followed calendars included, and today always has a row.
    internal IEnumerable<(DateTime Day, List<FeedItem> Items)> AgendaDays()
    {
        for (var d = anchor; d < anchor.AddDays(30); d = d.AddDays(1))
        {
            var list = ItemsOn(d, true).ToList();
            if (list.Count > 0 || d == DateTime.Today) yield return (d, list);
        }
    }

    /// Sources switched off in "Show on my calendar" (the Agenda empty state offers "Show all").
    internal int HiddenSourceCount => PersonMode ? 0 : Sources.Count(s => hidden.Contains(s.Key)) + connected.Count(c => hidden.Contains(c.Key));

    internal async Task ShowAllSourcesAsync()
    {
        if (hidden.Count == 0) return;
        hidden.Clear();
        await SavePrefsAsync();
    }

    /// Does the range on screen hold today? Then "Today" has nothing to do (ghost).
    internal bool TodayInRange { get { var (f, t) = ViewRange(); return DateTime.Today >= f && DateTime.Today < t; } }

    // ── Formatting ──

    internal static string Px(double v) => v.ToString("0.##", CultureInfo.InvariantCulture) + "px";
    internal static string Pct(int n, int of) => (100.0 * n / of).ToString("0.###", CultureInfo.InvariantCulture) + "%";

    internal string TimeRange(FeedItem i) => i.End <= i.Start || i.Source is "mail" or "news"
        ? display.Time(i.Start)
        : $"{display.Time(i.Start)} – {display.Time(i.End)}";

    internal string When(FeedItem i) => IsAllDayLike(i) ? i.Start.ToString("ddd d MMM") : $"{i.Start:ddd d MMM}, {display.Time(i.Start)}";

    internal string Tooltip(FeedItem i) =>
        $"{i.Title}\n{(IsAllDayLike(i) ? "All day" : TimeRange(i))} · {(i.OwnerId is null ? SourceLabel(i.Source) : i.Subtitle)}{(i.Subtitle is null ? "" : $"\n{i.Subtitle}")}" +
        (i.Rsvp == "decline" ? "\nDeclined" : i.Rsvp == "pending" ? "\nAwaiting your reply" : "");

    internal static string SourceLabel(string source) => Sources.FirstOrDefault(s => s.Key == source)?.Label ?? source;

    /// Meeting items open the shared meeting detail (v3 §6); iDesk bookings keep their own panel.
    internal bool ShowsMeetingDetail => !editing && detail is { MeetingId: not null, External: null };

    internal bool SelectedItem(FeedItem i) => drawerOpen && detail is { } d && i.EventId == d.Id;

    internal static string IconFor(FeedItem i) => IPop.Web.Components.Meetings.CalendarKinds.ItemIcon(i) ?? i.Kind switch
    {
        "meeting" => i.Source == "chat" ? "message-circle" : "video",
        "task" => "circle-check",
        "task-overdue" => "alert-circle",
        "milestone" => "flag",
        "milestone-done" => "flag",
        "holiday" or "offday" => i.Source == "holidays" ? "party-popper" : "palmtree",
        "company-holiday" or "cuti-holiday" => "party-popper",
        "ticket-due" => "life-buoy",
        "note-todo" => "square-check",
        "scheduled-mail" => "send",
        "ack-due" => "clipboard-check",
        "news-scheduled" => "clock",
        "memo" => "file-text",
        "busy" or "busy-tentative" => i.Visibility == "private" ? "lock" : "user",
        _ when i.Source == "news" => "newspaper",
        _ => "calendar",
    };

    internal static string DetailWhen(EventDetail d)
    {
        if (d.AllDay)
        {
            var last = d.EndAt.Date.AddDays(-1);
            return last <= d.StartAt.Date ? d.StartAt.ToString("dddd, d MMMM yyyy") + " · all day"
                : $"{d.StartAt:d MMM} – {last:d MMM yyyy} · all day";
        }
        var s = d.StartAt.ToLocalTime(); var e = d.EndAt.ToLocalTime();
        return s.Date == e.Date ? $"{s:dddd, d MMMM yyyy} · {s:HH:mm} – {e:HH:mm}" : $"{s:d MMM HH:mm} – {e:d MMM yyyy HH:mm}";
    }

    internal static string ReminderLabel(int minutes) => minutes switch
    {
        >= 1440 when minutes % 1440 == 0 => $"{minutes / 1440} day{(minutes == 1440 ? "" : "s")}",
        >= 60 when minutes % 60 == 0 => $"{minutes / 60} hour{(minutes == 60 ? "" : "s")}",
        _ => $"{minutes} minutes",
    };

    internal static string RsvpLabel(string r) => r switch { "accept" => "Going", "maybe" => "Maybe", "decline" => "Declined", _ => "Invited" };

    internal string? MyRsvp => detail?.Attendees.FirstOrDefault(a => a.UserId == Auth.Me?.UserId)?.Rsvp;

    // ── Opening items ──

    internal async Task OpenItemAsync(FeedItem item, MouseEventArgs? e = null)
    {
        if (item.OwnerId is not null) { OpenPopover(item, e); return; }
        // Own/invited events open in the drawer; everything else deep-links into its module.
        if (item.EventId is { } eid) { await OpenEventAsync(eid); return; }
        if (item.Url is not null) Nav.NavigateTo(item.Url);
    }

    /// iDesk entries keep their times and details from iDesk; only Normal/Private is the owner's choice.
    internal async Task ToggleExternalPrivacyAsync()
    {
        if (detail is not { External: not null } d) return;
        var next = d.Visibility == "private" ? "busy" : "private";
        var res = await Auth.SendAsync(HttpMethod.Put, $"/api/calendar/events/{d.Id}",
            new { title = d.Title, startAt = d.StartAt, endAt = d.EndAt, visibility = next });
        if (!res.IsSuccessStatusCode) { Toasts.Show("Couldn't change the privacy. Try again.", ToastKind.Error); return; }
        detail = await res.Content.ReadFromJsonAsync<EventDetail>() ?? d;
        Toasts.Show(next == "private" ? "Now private — others only see Busy" : "Back to normal", ToastKind.Success);
        await LoadAsync();
    }

    internal static string Initials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? "?" : parts.Length == 1 ? parts[0][..1].ToUpperInvariant() : $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
    }

    internal async Task OpenEventAsync(Guid id)
    {
        CancelDrawerExit();
        drawerOpen = true; editing = false; detail = null; formError = null;
        StateHasChanged();
        detail = await Auth.GetAsync<EventDetail>($"/api/calendar/events/{id}");
        if (detail is null)
        {
            drawerOpen = false;
            Toasts.Show("That event is no longer available.", ToastKind.Error);
            return;
        }
        _ = Notifs.MarkReadByTargetAsync("calendar", id);
        if (detail.MeetingId is { } mid) _ = Notifs.MarkReadByTargetAsync("meeting", mid);
    }

    internal void CloseDrawer()
    {
        if (!drawerOpen) { editing = false; detail = null; return; }
        drawerOpen = false;
        _ = PlayDrawerExitAsync();
    }

    internal async Task PlayDrawerExitAsync()
    {
        drawerExitCts?.Cancel();
        var cts = drawerExitCts = new CancellationTokenSource();
        drawerClosing = true;
        try { await Task.Delay(DrawerExitMs, cts.Token); } catch (TaskCanceledException) { return; }
        drawerClosing = false;
        // Content is cleared only after the slide-out so the drawer doesn't flash a spinner while leaving.
        if (!drawerOpen) { editing = false; detail = null; }
        StateHasChanged();
    }

    /// Opening (or re-opening mid-exit) cancels a pending exit.
    internal void CancelDrawerExit() { drawerExitCts?.Cancel(); drawerClosing = false; }

    internal string JustSaved(FeedItem i) => justSavedId is { } id && i.EventId == id ? "cal-evpop" : "";

    internal async Task PopSavedAsync(Guid id)
    {
        justSavedId = id;
        StateHasChanged();
        await Task.Delay(600);
        if (justSavedId == id) { justSavedId = null; StateHasChanged(); }
    }

    internal async Task RsvpAsync(string response, string? onBehalfOf = null)
    {
        if (detail?.MeetingId is not { } mid) return;
        var res = await Auth.SendAsync(HttpMethod.Post, $"/api/meetings/{mid}/rsvp", new { response, onBehalfOf });
        if (!res.IsSuccessStatusCode) { Toasts.Show(onBehalfOf is null ? "Could not save your reply." : await ErrorAsync(res), ToastKind.Error); return; }
        await OpenEventAsync(detail.Id);
        await LoadAsync();
    }

    internal async Task DeleteAsync()
    {
        if (detail is null) return;
        var meeting = detail.MeetingId is not null;
        var scope = "this";
        if (InSeries)
        {
            var picked = await AskScopeAsync(meeting ? "Cancel" : "Delete");
            if (picked is null) return;
            scope = picked;
        }
        else
        {
            var ok = await Confirm.AskAsync(meeting ? "Cancel this meeting?" : "Delete this event?",
                meeting ? "Participants will be notified that it was cancelled." : $"\"{detail.Title}\" will be removed from your calendar.",
                meeting ? "Cancel meeting" : "Delete");
            if (!ok) return;
        }
        var res = await Auth.SendAsync(HttpMethod.Delete, $"/api/calendar/events/{detail.Id}?scope={scope}");
        if (!res.IsSuccessStatusCode) { Toasts.Show(await ErrorAsync(res), ToastKind.Error); return; }
        Toasts.Show(scope != "this" ? (meeting ? "Meetings cancelled." : "Events deleted.") : meeting ? "Meeting cancelled." : "Event deleted.", ToastKind.Success);
        CloseDrawer();
        await LoadAsync();
    }

    internal static async Task<string> ErrorAsync(HttpResponseMessage res)
    {
        try
        {
            var b = await res.Content.ReadFromJsonAsync<Dictionary<string, object>>();
            if (b?.GetValueOrDefault("message")?.ToString() is { Length: > 0 } m) return m;
        }
        catch { }
        return $"Request failed ({(int)res.StatusCode}).";
    }
}
