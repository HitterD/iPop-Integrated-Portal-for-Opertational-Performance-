using System.Collections;

namespace IPop.Web.Services;

/// Who is typing in the open room, one entry per PERSON (user id), shown by display name. Two colleagues called "Budi Santoso" are two
/// entries: when one stops, the other is still listed. Enumerates the display names in the order people started typing.
public sealed class TypingSet : IEnumerable<string>
{
    private readonly List<(string Key, string Name)> _items = [];

    public int Count => _items.Count;

    /// Adds the person (or just refreshes their name when they are already listed).
    public void Add(string key, string name)
    {
        var i = _items.FindIndex(x => x.Key == key);
        if (i >= 0) _items[i] = (key, name); else _items.Add((key, name));
    }

    public bool Remove(string key) => _items.RemoveAll(x => x.Key == key) > 0;

    public void Clear() => _items.Clear();

    public IEnumerator<string> GetEnumerator() => _items.Select(x => x.Name).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
