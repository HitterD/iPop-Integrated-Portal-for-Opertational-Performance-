namespace IPop.Web.Services;

/// <summary>
/// Collects a folder's pages into one list with each path once (PR #35 review). DSM pages by offset, so a folder that changes
/// between two requests (another iPop user's upload, an SMB edit) can hand back the boundary entry twice; rows are keyed
/// "server:path", and Blazor throws when two siblings share a key. The newest copy wins and keeps the first one's place.
/// </summary>
public sealed class FolderAccumulator
{
    private readonly List<SynoItemDto> _items = [];
    private readonly Dictionary<string, int> _at = new(StringComparer.Ordinal);

    public List<SynoItemDto> Items => _items;

    public void Add(IEnumerable<SynoItemDto> page)
    {
        foreach (var it in page)
        {
            if (_at.TryGetValue(it.Path, out var i)) _items[i] = it;
            else { _at[it.Path] = _items.Count; _items.Add(it); }
        }
    }

    /// <summary>A copy of <paramref name="list"/> with every path once (a listing saved by an older build may hold repeats).</summary>
    public static List<SynoItemDto> Dedupe(IEnumerable<SynoItemDto> list)
    {
        var acc = new FolderAccumulator();
        acc.Add(list);
        return acc._items;
    }
}
