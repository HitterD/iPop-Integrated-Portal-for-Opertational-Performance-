namespace IPop.Application.Files;

/// <summary>
/// One page of a folder listing (audit item 62, F-1). <c>NextOffset</c> counts what DSM returned, before any
/// filtering by the API, so asking again from it never skips or repeats an entry.
/// </summary>
public record SynoListPage(IReadOnlyList<SynoItem> Items, int Total, int NextOffset)
{
    /// <summary>More entries wait behind this page. An empty page ends the walk even when DSM's total is higher.</summary>
    public bool HasMore => Items.Count > 0 && NextOffset < Total;

    /// <summary>A page cut from a full listing (gateways and test doubles without DSM paging).</summary>
    public static SynoListPage Slice(IReadOnlyList<SynoItem> all, int offset, int limit)
    {
        offset = Math.Clamp(offset, 0, all.Count);
        limit = Math.Max(1, limit);
        var page = all.Skip(offset).Take(limit).ToList();
        return new SynoListPage(page, all.Count, offset + page.Count);
    }
}

/// <summary>
/// A gateway that lists a folder through DSM's own offset/limit. <see cref="ISynologyGateway"/> stays unchanged;
/// a gateway without this interface is listed in full and sliced.
/// </summary>
public interface IPagedSynologyGateway
{
    Task<SynoListPage> ListFolderPageAsync(string server, string sid, string path, int offset, int limit, CancellationToken ct);
}
