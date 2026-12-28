using IPop.Web.Services;

namespace IPop.Web.Components.Files;

/// <summary>A listed item plus the site it lives on: Starred, Recent and search mix sites.</summary>
public sealed record FileRow(string Server, SynoItemDto Item)
{
    public string Key => Server + ":" + Item.Path;
}

public enum FileEntryKind { Row, Group, More }

/// <summary>
/// One 32 px line of the virtualised list: a file row, a site heading in search results ("SPJ · 18 results"), or a
/// "Show 11 more from SPJ" line. <paramref name="Index"/> is the line's position, which lasso and keyboard use.
/// </summary>
public sealed record FileEntry(FileEntryKind Kind, int Index, FileRow? Row = null, string Site = "", int Count = 0, int Hidden = 0);

/// <summary>Which list columns show. Name, Date Modified and Size always do; Kind is hidden where a Where column replaces it.</summary>
public sealed record FileColumns(bool Where, bool Kind, bool Owner, bool Created)
{
    /// <summary>The grid template. Widths come from CSS variables the user can drag (remembered per browser by files.js).</summary>
    public string Template()
    {
        // Each column shrinks towards a floor before the list needs to scroll sideways; Name takes what is left.
        var t = new List<string> { "minmax(160px, 1fr)" };
        if (Where) t.Add("minmax(110px, var(--w-where, .8fr))");
        t.Add("minmax(96px, var(--w-date, 136px))");
        t.Add("minmax(56px, var(--w-size, 76px))");
        if (Kind) t.Add("minmax(72px, var(--w-kind, 128px))");
        if (Owner) t.Add("minmax(72px, var(--w-owner, 140px))");
        if (Created) t.Add("minmax(96px, var(--w-created, 136px))");
        t.Add("28px");
        return string.Join(" ", t);
    }

    public int Count => 4 + (Where ? 1 : 0) + (Kind ? 1 : 0) + (Owner ? 1 : 0) + (Created ? 1 : 0);
}

/// <summary>What one site contributed to a search: shown as "SPJ 18", or "KRW not searched" with the site's status.</summary>
public sealed record SearchTally(string Site, string Label, int Count, bool Searched, bool Running, NasSiteView View);

/// <summary>A site in the Files sidebar, with its live status and (when open) its shares.</summary>
public sealed record SideSite(string Id, string Label, string Host, NasSiteView View, bool Open, bool Here, bool HereRoot,
    IReadOnlyList<string>? Shares, string? ActiveShare);
