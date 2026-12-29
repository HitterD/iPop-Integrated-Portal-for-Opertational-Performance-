namespace IPop.Web.Models;

/// Client mirrors of the API's connected-calendar records (#110, ExternalCalendarEndpoints / CalendarIcsEndpoints).
/// Count: all mirrored events of the calendar. Color: its Google colour (null for MDaemon). Status: synced | pending | failed | off,
/// Error: the short reason of a failed one ("Permission denied").
public record ExtCalendarInfo(string Id, string Name, bool Selected, int Count, string? Color = null, string Status = "synced", string? Error = null)
{
    public bool IsHoliday => IPop.Application.Calendar.HolidayCalendars.IsHoliday(Id, Name);
    public bool Failed => Selected && Status == "failed";
}

public record ExtAccountInfo(Guid Id, string Provider, string AccountEmail, List<ExtCalendarInfo> Calendars, bool DefaultPrivate,
    bool IsInvalid, string? LastError, DateTime? LastSyncedAt, DateTime? InvalidatedAt)
{
    public string ProviderLabel => Provider == "google" ? "Google" : "Outlook Calendar";
    public string Letter => Provider == "google" ? "G" : "O";
    public int FailedCount => Calendars.Count(c => c.Failed);
    /// A Google account whose sync stopped: it cannot be reconnected, only disconnected.
    public bool IsGoogleStopped => Provider == "google" && IsInvalid;
}

public record ExtAccountsInfo(List<ExtAccountInfo> Accounts, bool GoogleConfigured, bool MdaemonConfigured, string? MdaemonHost);

public record IcsFeedStatus(bool Exists, bool IncludeDetails, DateTime? LastFetchedAt, DateTime? CreatedAt, string? MaskedUrl);

public record IcsFeedCreated(string Url, bool IncludeDetails, string MaskedUrl);

/// One row of the rail's CONNECTED group: a picked calendar of a connected account. Key matches FeedItem.ExtKey.
public record ConnectedCalendarRow(string Key, Guid AccountId, string Provider, string Label, bool Reconnect)
{
    public string Letter => Provider == "google" ? "G" : "O";
}

public static class ExternalCalendarText
{
    /// "Synced 3m ago" / "Synced 2h ago" / "Synced yesterday".
    public static string SyncedAgo(DateTime? lastSyncedUtc, DateTime nowUtc)
    {
        if (lastSyncedUtc is not { } t) return "Not synced yet";
        var span = nowUtc - t;
        if (span < TimeSpan.FromMinutes(1)) return "Synced just now";
        if (span < TimeSpan.FromHours(1)) return $"Synced {(int)span.TotalMinutes}m ago";
        if (span < TimeSpan.FromDays(1)) return $"Synced {(int)span.TotalHours}h ago";
        return $"Synced {(int)span.TotalDays}d ago";
    }

    /// "Last checked 3 min ago" under an account.
    public static string CheckedAgo(DateTime? lastSyncedUtc, DateTime nowUtc)
    {
        if (lastSyncedUtc is not { } t) return "Not checked yet";
        var span = nowUtc - t;
        if (span < TimeSpan.FromMinutes(1)) return "Last checked just now";
        if (span < TimeSpan.FromHours(1)) return $"Last checked {(int)span.TotalMinutes} min ago";
        if (span < TimeSpan.FromDays(1)) return $"Last checked {(int)span.TotalHours} h ago";
        return $"Last checked {(int)span.TotalDays} d ago";
    }

    /// "5 events" / "1 event".
    public static string EventCount(int n) => n == 1 ? "1 event" : $"{n} events";

    /// The user's own words for a calendar's colour dot: a Google colour, else the provider's.
    public static string DotColor(ExtAccountInfo a, ExtCalendarInfo c) => c.Color ?? (a.Provider == "google" ? "#5c940d" : "#ae3ec9");

    // ── Two holiday calendars on at once (Google "Holidays in …" + "Hari libur di …") ──

    /// user-settings key: the holiday pairs the user chose to "Keep both" for (JSON array of <see cref="HolidayPairKey"/>).
    public const string KeepBothKey = "ipop.calendar.holidaysKeepBoth";

    /// The picked holiday calendars of an account, when there are two or more and the user did not choose "Keep both" for them.
    public static List<ExtCalendarInfo> DoubleHolidays(ExtAccountInfo a, ICollection<string> keepBoth)
    {
        var on = a.Calendars.Where(c => c.Selected && c.IsHoliday).ToList();
        return on.Count >= 2 && !keepBoth.Contains(HolidayPairKey(a.Id, on)) ? on : [];
    }

    /// Stable id of a set of holiday calendars of one account (order does not matter).
    public static string HolidayPairKey(Guid accountId, IEnumerable<ExtCalendarInfo> calendars) =>
        accountId.ToString("N") + ":" + string.Join("|", calendars.Select(c => c.Id).Order(StringComparer.Ordinal));

    /// The orange dot on the "Connected calendars" tab: an account to reconnect, a failed calendar, or double holiday calendars.
    public static bool NeedsAttention(ExtAccountsInfo? info, ICollection<string> keepBoth) =>
        info is not null && info.Accounts.Any(a => !a.IsGoogleStopped && (a.IsInvalid || a.FailedCount > 0 || DoubleHolidays(a, keepBoth).Count > 0));

    public static List<string> ParseKeepBoth(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (System.Text.Json.JsonException) { return []; }
    }

    /// The rail rows: every picked calendar of every account (an account that needs reconnecting keeps its rows,
    /// marked, so the user knows why its events are gone; a stopped Google account has none, it is only listed in Settings).
    public static List<ConnectedCalendarRow> Rows(IEnumerable<ExtAccountInfo> accounts) =>
        accounts.Where(a => !a.IsGoogleStopped).SelectMany(a => a.Calendars.Where(c => c.Selected)
            .Select(c => new ConnectedCalendarRow($"ext:{a.Id}:{c.Name}", a.Id, a.Provider, $"{a.ProviderLabel} · {c.Name}", a.IsInvalid))).ToList();
}
