// Calendar access (approved mockup docs/mockups/ipop-apple/calendar-access.html): the ⚙ settings sheet, the
// one-time "now shows only busy times" card, Allow links from a request notification, "Ask to see details"
// on someone's Busy block, and viewing one person's calendar at /calendar/person/{nik}.
using System.Net.Http.Json;
using IPop.Web.Services;

namespace IPop.Web.Pages;

public partial class Calendar
{
    /// Nik is for an admin only; everyone else works with Key (the user id), which every calendar request accepts.
    public record PersonInfo(string? Nik, string Name, string? Department, string? Site, string? Access, string AccessLabel,
        bool Following, bool Self, DateTime? NowBusyUntil, DateTime? NextBusyAt, Guid Id = default, PersonLeave? Leave = null,
        string? PhotoId = null, string? AvatarColor = null)
    {
        public string Key => Nik ?? Id.ToString();
    }
    /// "On leave today · back Mon 21 Dec" (#206): a type shown to colleagues (Cuti) covers their today.
    public record PersonLeave(string Name, string Icon, string Color, DateOnly From, DateOnly Until, DateOnly BackOn);
    public record Follower(string Nik, string Name, string? Department);

    [Microsoft.AspNetCore.Components.Parameter] public string? PersonNik { get; set; }
    [Microsoft.AspNetCore.Components.SupplyParameterFromQuery(Name = "share")] public int? ShareQuery { get; set; }
    [Microsoft.AspNetCore.Components.SupplyParameterFromQuery(Name = "allow")] public string? AllowQuery { get; set; }

    internal bool settingsOpen, showIntro, introBusy;
    internal (string Nik, string Name)? allowFor;
    internal List<Follower> introFollowers = [];
    internal readonly HashSet<string> askedFor = [];

    // ── Someone's calendar ──
    internal PersonInfo? person;
    internal bool showMineBehind = true;
    internal string? loadedPersonNik;

    internal bool PersonMode => !string.IsNullOrEmpty(PersonNik);
    /// /calendar/person/{token}: links carry a per-tab token, not the NIK (office policy); old NIK links still work.
    internal string? PersonKey => PLinks.Nik(PersonNik);

    internal async Task LoadPersonAsync()
    {
        if (!PersonMode) { person = null; loadedPersonNik = null; return; }
        if (loadedPersonNik == PersonNik && person is not null) return;
        loadedPersonNik = PersonNik;
        person = await Auth.GetAsync<PersonInfo>($"/api/calendar/person/{Uri.EscapeDataString(PersonKey!)}");
        if (person is null) { Toasts.Show("That person was not found.", ToastKind.Error); Nav.NavigateTo("/calendar"); return; }
        if (person.Self) { Nav.NavigateTo("/calendar"); return; }
        // Per-tab tokens die on reload; swap the address for the user id (never the NIK) so refresh and sharing work.
        if (person.Id != Guid.Empty && PersonNik != person.Id.ToString())
        {
            loadedPersonNik = person.Id.ToString(); lastPersonNik = loadedPersonNik;
            Nav.NavigateTo($"/calendar/person/{person.Id}", replace: true);
        }
        Layout.SetHeader("Calendar", $"{person.Name}'s calendar");
    }

    /// Items shown on the person page: their blocks, plus mine faintly behind when asked.
    internal IEnumerable<FeedItem> PersonItems => otherItems.Where(i => i.OwnerNik == person?.Key);

    internal async Task FollowPersonAsync()
    {
        if (person is null) return;
        if (person.Following)
        {
            var existing = others.FirstOrDefault(o => o.Nik == person.Key);
            if (existing is not null) await RemoveOtherAsync(existing);
            person = person with { Following = false };
            Toasts.Show($"Stopped following {person.Name}.", ToastKind.Info);
            return;
        }
        await AddOtherAsync(new MemberSearchRow(person.Key, person.Name, null, person.Department));
        person = person with { Following = true };
        followPop = true;
        // Blazor has no animation-end event (a raw attribute name with @ makes older Chromium throw while rendering): drop the pop class on a timer.
        _ = Task.Delay(700).ContinueWith(_ => InvokeAsync(() => { followPop = false; StateHasChanged(); }));
        Toasts.Show($"{person.Name} is in your Calendars list.", ToastKind.Success);
    }

    internal bool followPop;

    internal string PersonPronounBusy => person?.Access switch
    {
        "titles" => "You can see event titles",
        "view" => "You can see all details",
        "edit" => "You can edit their events",
        "full" => "You act on their behalf",
        _ => "You can see when they're busy",
    };

    internal string PersonAccessIcon => person?.Access switch
    {
        "titles" => "text", "view" => "file-text", "edit" => "pencil", "full" => "user-cog", _ => "clock",
    };

    internal string? FreeLine(PersonInfo p)
    {
        if (p.Leave is { } leave) return LeaveLine(leave);
        var now = DateTime.UtcNow;
        if (p.NowBusyUntil is { } until && until > now) return $"Busy until {until.ToLocalTime():HH:mm}";
        if (p.NextBusyAt is { } next) return $"Free now · busy {next.ToLocalTime():HH:mm}";
        return "Free for the rest of today";
    }

    /// "On leave today · back Mon 21 Dec" (the leave type's own name when it is not Cuti: "Cuti today · back …").
    internal static string LeaveLine(PersonLeave l) =>
        $"{(l.Name == "Cuti" ? "On leave" : l.Name)} today · back {l.BackOn.ToDateTime(TimeOnly.MinValue):ddd d MMM}";

    // ── Settings sheet ──

    internal void OpenSettings(string? allowNik = null, string? allowName = null)
    {
        allowFor = allowNik is null ? null : (allowNik, allowName ?? allowNik);
        settingsOpen = true;
    }

    /// A Display setting changed in the sheet: working hours, week start, weekends and time format apply at once.
    internal async Task OnDisplayChangedAsync()
    {
        await LoadDisplayAsync(applyView: false);
        miniMonth = new(anchor.Year, anchor.Month, 1);
        scrollPending = true;
        await EnsureLoadedAsync();
        StateHasChanged();
    }

    internal async Task OnSettingsChangedAsync()
    {
        introFollowers = [];
        await LoadDisplayAsync(applyView: false);
        await LoadSharingAsync();
        await LoadManagedAsync();
        await LoadConnectedAsync();
    }

    internal async Task OpenFromQueryAsync()
    {
        if (PLinks.Nik(AllowQuery) is { } allowNik)
        {
            var who = await Auth.GetAsync<PersonInfo>($"/api/calendar/person/{Uri.EscapeDataString(allowNik)}");
            if (who is not null) OpenSettings(who.Key, who.Name);
        }
        else if (ShareQuery == 1) OpenSettings();
    }

    // ── One-time card ──

    internal async Task LoadIntroAsync()
    {
        try
        {
            var s = await Auth.GetAsync<SharingSettings>("/api/calendar/settings");
            if (s is null || s.SharingIntroSeen) { showIntro = false; return; }
            introFollowers = await Auth.GetAsync<List<Follower>>("/api/calendar/followers") ?? [];
            showIntro = true;
        }
        catch { showIntro = false; }
    }

    internal async Task IntroShareTitlesAsync()
    {
        introBusy = true;
        try
        {
            var done = 0;
            foreach (var f in introFollowers)
            {
                using var res = await Auth.SendAsync(HttpMethod.Put, $"/api/calendar/delegates/{Uri.EscapeDataString(f.Nik)}", new { level = "titles" });
                if (res.IsSuccessStatusCode) done++;
            }
            await DismissIntroAsync();
            Toasts.Show(done == 1 ? "1 person can see your event titles again." : $"{done} people can see your event titles again.", ToastKind.Success);
        }
        finally { introBusy = false; }
    }

    internal async Task IntroChooseAsync()
    {
        await DismissIntroAsync();
        OpenSettings();
    }

    internal async Task DismissIntroAsync()
    {
        showIntro = false;
        try { using var _ = await Auth.SendAsync(HttpMethod.Put, "/api/calendar/settings", new { sharingIntroSeen = true }); } catch { }
    }

    // ── Ask to see details ──

    internal async Task AskForDetailsAsync(string nik, string name)
    {
        var res = await Auth.SendAsync(HttpMethod.Post, $"/api/calendar/people/{Uri.EscapeDataString(nik)}/ask");
        if (!res.IsSuccessStatusCode) { Toasts.Show(await ErrorAsync(res), ToastKind.Error); return; }
        askedFor.Add(nik);
        var body = await res.Content.ReadFromJsonAsync<Dictionary<string, bool>>();
        Toasts.Show(body?.GetValueOrDefault("sent") == true ? $"Request sent to {name}." : $"You already asked {name} today.", ToastKind.Success);
    }

    /// Why someone's block shows no title — shown in the Busy popover.
    internal static string WhyBusy(FeedItem po, string name) => po.Visibility switch
    {
        "private" => $"{name} marked this event Private.",
        _ => $"{name} only shares when they're busy. Ask if you need to see what it is.",
    };
}
