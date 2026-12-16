namespace IPop.Web.Models;

/// Client mirrors of the API's connected-calendar records (#110, ExternalCalendarEndpoints / CalendarIcsEndpoints).
public record ExtCalendarInfo(string Id, string Name, bool Selected, int Count);

public record ExtAccountInfo(Guid Id, string Provider, string AccountEmail, List<ExtCalendarInfo> Calendars, bool DefaultPrivate,
    bool IsInvalid, string? LastError, DateTime? LastSyncedAt, DateTime? InvalidatedAt)
{
    public string ProviderLabel => Provider == "google" ? "Google" : "MDaemon";
    public string Letter => Provider == "google" ? "G" : "M";
}

public record ExtAccountsInfo(List<ExtAccountInfo> Accounts, bool GoogleConfigured, bool MdaemonConfigured, string? MdaemonHost);

public record IcsFeedStatus(bool Exists, bool IncludeDetails, DateTime? LastFetchedAt, DateTime? CreatedAt, string? MaskedUrl);

public record IcsFeedCreated(string Url, bool IncludeDetails, string MaskedUrl);

/// One row of the rail's CONNECTED group: a picked calendar of a connected account. Key matches FeedItem.ExtKey.
public record ConnectedCalendarRow(string Key, Guid AccountId, string Provider, string Label, bool Reconnect)
{
    public string Letter => Provider == "google" ? "G" : "M";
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

    /// The rail rows: every picked calendar of every account (an account that needs reconnecting keeps its rows,
    /// marked, so the user knows why its events are gone).
    public static List<ConnectedCalendarRow> Rows(IEnumerable<ExtAccountInfo> accounts) =>
        accounts.SelectMany(a => a.Calendars.Where(c => c.Selected)
            .Select(c => new ConnectedCalendarRow($"ext:{a.Id}:{c.Name}", a.Id, a.Provider, $"{a.ProviderLabel} · {c.Name}", a.IsInvalid))).ToList();
}
