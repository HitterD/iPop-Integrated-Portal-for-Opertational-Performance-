namespace IPop.Web.Components.Admin;

/// Client mirrors of CalendarHolidayAdmin (API). Source "manual" | "google"; Kind "national" | "cuti" | "company".
public record AdminHolidayRow(Guid Id, DateTime Date, string Title, string Kind, string Source, bool IsHidden, Guid? SiteId, string? SiteName, string? AddedBy);
public record AdminHolidaySite(Guid Id, string Name);
public record AdminHolidaySync(DateTime? LastAttemptAt, DateTime? LastSyncedAt, string? LastError, int Count);
public record AdminHolidayPage(int Year, List<AdminHolidayRow> Holidays, AdminHolidaySync Sync, List<AdminHolidaySite> Sites);

/// Words and counts of Admin → Holidays, kept out of the component so they are tested on their own.
public static class AdminHolidayText
{
    public static readonly (string Key, string Label)[] Filters =
        [("all", "All"), ("national", "National"), ("cuti", "Cuti bersama"), ("company", "Company"), ("hidden", "Hidden")];

    public static string KindLabel(string kind) => kind switch { "cuti" => "Cuti bersama", "company" => "Company", _ => "National" };

    /// All = every row (hidden ones too); a kind = its rows; Hidden = the hidden ones.
    public static List<AdminHolidayRow> Filter(IEnumerable<AdminHolidayRow>? rows, string filter) => (rows ?? []).Where(h => filter switch
    {
        "all" => true,
        "hidden" => h.IsHidden,
        "national" => h.Kind is not ("cuti" or "company"),
        _ => h.Kind == filter,
    }).ToList();

    public static int Count(IEnumerable<AdminHolidayRow>? rows, string filter) => Filter(rows, filter).Count;

    /// "16 national holidays, 8 cuti bersama, 1 company day in 2026" (hidden ones left out; nothing yet → "No holidays in 2026").
    public static string Summary(IEnumerable<AdminHolidayRow> rows, int year)
    {
        var shown = rows.Where(h => !h.IsHidden).ToList();
        var parts = new List<string>();
        var national = shown.Count(h => h.Kind is not ("cuti" or "company"));
        var cuti = shown.Count(h => h.Kind == "cuti");
        var company = shown.Count(h => h.Kind == "company");
        if (national > 0) parts.Add(AdminHumanize.Plural(national, "national holiday"));
        if (cuti > 0) parts.Add($"{cuti} cuti bersama");
        if (company > 0) parts.Add(AdminHumanize.Plural(company, "company day"));
        return parts.Count == 0 ? $"No holidays in {year}" : $"{string.Join(", ", parts)} in {year}";
    }

    /// The next holiday everyone sees (today counts), or null.
    public static AdminHolidayRow? Next(IEnumerable<AdminHolidayRow> rows, DateTime today) =>
        rows.Where(h => !h.IsHidden && h.Date.Date >= today.Date).OrderBy(h => h.Date).FirstOrDefault();

    /// The last try failed (and is newer than the last good sync).
    public static bool Failed(AdminHolidaySync s) => s.LastError is not null && (s.LastSyncedAt is null || s.LastAttemptAt > s.LastSyncedAt);

    /// "synced today 06:00" / "synced yesterday 06:00" / "synced 3 Dec 06:00" / "not synced yet" (local time).
    public static string SyncedLine(AdminHolidaySync s, DateTime nowLocal)
    {
        if (s.LastSyncedAt is not { } at) return "not synced yet";
        var local = DateTime.SpecifyKind(at, DateTimeKind.Utc).ToLocalTime();
        var day = local.Date == nowLocal.Date ? "today" : local.Date == nowLocal.Date.AddDays(-1) ? "yesterday" : local.ToString("d MMM");
        return $"synced {day} {local:HH:mm}";
    }

    public static string FirstName(string name) => name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;
}
