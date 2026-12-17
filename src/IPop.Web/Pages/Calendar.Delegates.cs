// Calendar sharing stage 2 — delegates: "Calendars I manage" in the rail switches the whole view
// to that person's calendar (yellow banner), new events are created in their name, and a full
// delegate answers the owner's invites. The owner's delegate list lives in the settings dialog.
using IPop.Web.Services;

namespace IPop.Web.Pages;

public partial class Calendar
{
    /// UserId is the key; Nik is for an admin only.
    public record ManagedCalendar(string? Nik, string Name, string? Department, string Level, Guid UserId = default);

    internal List<ManagedCalendar> managed = [];
    internal ManagedCalendar? managing;

    internal bool CanCreate => managing is null || managing.Level is "edit" or "full";

    internal string FeedUrl(DateTime from, DateTime to)
    {
        var range = $"from={Uri.EscapeDataString(from.ToUniversalTime().ToString("o"))}&to={Uri.EscapeDataString(to.ToUniversalTime().ToString("o"))}";
        return managing is null ? $"/api/calendar/feed?{range}" : $"/api/calendar/managed/{managing.UserId}/feed?{range}";
    }

    internal async Task LoadManagedAsync()
    {
        try { managed = await Auth.GetAsync<List<ManagedCalendar>>("/api/calendar/managed") ?? []; }
        catch { /* delegates are additive: the own calendar still works without them */ }
    }

    internal async Task ManageAsync(ManagedCalendar? m)
    {
        if (PersonMode) { Nav.NavigateTo(m is null ? "/calendar" : $"/calendar?manage={PLinks.Token(m.UserId)}"); return; }
        if (managing?.UserId == m?.UserId) return;
        managing = m;
        CloseDrawer();
        items = [];
        await LoadAsync();
    }

    /// ?manage= carries a tab token for the user id (or, from an old tab, a NIK an admin's list still has).
    internal ManagedCalendar? ManagedFromQuery() =>
        PLinks.UserId(ManageQuery) is { } id ? managed.FirstOrDefault(m => m.UserId == id)
        : PLinks.Nik(ManageQuery) is { } nik ? managed.FirstOrDefault(m => m.Nik == nik) : null;

    internal static string LevelLabel(string level) => level == "full" ? "You act on their behalf" : "You can edit their events";

    // ── Drawer: on-behalf labels and answering for the owner ──

    /// The invitee a full delegate may answer for (their reply row), or null. An organizer doesn't reply.
    internal Person? BehalfRow => detail is { DelegateLevel: "full", DelegateForId: { } id } && id != Auth.Me?.UserId && id != detail.OwnerId
        ? detail.Attendees.FirstOrDefault(a => a.UserId == id) : null;

    internal Task RsvpForAsync(string response) => BehalfRow is { } row ? RsvpAsync(response, row.UserId.ToString()) : Task.CompletedTask;
}
