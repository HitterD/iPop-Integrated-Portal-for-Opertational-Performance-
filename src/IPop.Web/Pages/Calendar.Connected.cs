// Calendar page — connected calendars (#110, mockup s6–s10): MDaemon/Google rows in the rail's CONNECTED group,
// the M/G badge on chips, Read-only detail with Private | Normal, and ?settings= after Google sends the user back.
using IPop.Web.Models;
using IPop.Web.Services;

namespace IPop.Web.Pages;

public partial class Calendar
{
    [Microsoft.AspNetCore.Components.SupplyParameterFromQuery(Name = "settings")] public string? SettingsQuery { get; set; }

    internal List<ConnectedCalendarRow> connected = [];
    internal string? lastSettingsQuery;

    internal async Task LoadConnectedAsync()
    {
        try
        {
            var res = await Auth.GetAsync<ExtAccountsInfo>("/api/calendar/external/accounts");
            connected = res is null ? [] : ExternalCalendarText.Rows(res.Accounts);
        }
        catch { connected = []; }
    }

    /// An account needs reconnecting: the folded "Show on my calendar" header shows a small orange dot.
    internal bool ConnectedNeedsReconnect => connected.Any(c => c.Reconnect);

    /// Items of one connected calendar inside the range on screen.
    internal int ExtCount(string key)
    {
        var (from, to) = ViewRange();
        return Visible.Count(i => i.ExtKey == key && i.Start < to && i.End > from);
    }

    /// "M" (MDaemon) / "G" (Google) for imported items, else null.
    internal static string? ExtLetter(FeedItem i) => i.Source switch { "ext-mdaemon" => "M", "ext-google" => "G", _ => null };

    /// Back from Google (or a link): open Settings at Connected calendars and say what happened.
    internal void ApplySettingsQuery()
    {
        if (PersonMode || string.IsNullOrEmpty(SettingsQuery) || SettingsQuery == lastSettingsQuery) return;
        lastSettingsQuery = SettingsQuery;
        OpenSettings();
        switch (SettingsQuery)
        {
            case "connected": Toasts.Show("Google Calendar connected. Events show up in a moment.", ToastKind.Success); break;
            case "google-cancelled": Toasts.Show("Google sign-in was cancelled.", ToastKind.Info); break;
            case "google-expired": Toasts.Show("That Google sign-in expired. Try Reconnect again.", ToastKind.Warning); break;
            case "google-error": Toasts.Show("Couldn't connect Google Calendar. Try again.", ToastKind.Error); break;
            case "google-other-account": Toasts.Show("Sign in with the same Google account to reconnect. Nothing was changed.", ToastKind.Warning); break;
        }
    }

    /// Mirrored events keep their times and details from the other system; only Private | Normal is the owner's.
    internal async Task SetExternalVisibilityAsync(string next)
    {
        if (detail is not { External: not null } d || d.Visibility == next) return;
        var res = await Auth.SendAsync(HttpMethod.Put, $"/api/calendar/events/{d.Id}",
            new { title = d.Title, startAt = d.StartAt, endAt = d.EndAt, visibility = next });
        if (!res.IsSuccessStatusCode) { Toasts.Show("Couldn't change the visibility. Try again.", ToastKind.Error); return; }
        detail = await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<EventDetail>(res.Content) ?? d;
        Toasts.Show(next == "private" ? "Now private — others only see Busy" : "Back to normal", ToastKind.Success);
        await LoadAsync();
    }

    internal async Task OnConnectedChangedAsync()
    {
        await LoadConnectedAsync();
        await LiveRefreshAsync();
        StateHasChanged();
    }
}
