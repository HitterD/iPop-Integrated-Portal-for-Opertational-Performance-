namespace IPop.Notifier.Core;

/// Where a notification on screen stands on the server now. Read = no longer unread but still in the inbox.
public enum ServerState { Unknown, Open, Read, Done, Snoozed, Deleted }

public sealed record SyncRow(Guid Id, string? TargetUrl, DateTime At, DateTime? SnoozedUntil = null)
{
    /// The server's times are UTC; some arrive without the "Z".
    public static DateTime Utc(DateTime at) => at.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : at.ToUniversalTime();
}
public sealed record SyncPage(IReadOnlyList<SyncRow> Rows, bool HasMore);
/// Something on screen: by notification id, or (a live chat card / toast carries none) by chat room.
public sealed record SyncKey(Guid? Id, string? Room, DateTime At);
public readonly record struct SyncAnswer(ServerState State, DateTime? SnoozedUntil = null);

/// Popups, the queue and toasts follow what happened elsewhere (web, phone, Inbox). "notificationsChanged" carries no
/// payload, so the inbox lists are read again and compared. Pure, no Windows parts (compiled into IPop.Tests).
public static class PopupSync
{
    public const int PageSize = 100, MaxPages = 20, ExistingMax = 200;
    /// How much older than an item a newest-first page must be before the item cannot be further down.
    private static readonly TimeSpan AgeMargin = TimeSpan.FromDays(1);

    /// The wait after "notificationsChanged": one push can reach every PC at once, so they do not all ask together
    /// (1 to 3 s, like the web).
    public static int ChangedDelayMs(Random random) => random.Next(1000, 3000);

    /// What the server says about each key; a key with no answer stays as it is. null = it could not be read (offline,
    /// an error): nothing may change then. <paramref name="deletedOnly"/>: windows the person opened themselves (only
    /// "is it still there?" matters). <paramref name="tellDone"/>: items for which Done and Read differ.
    /// <paramref name="snoozedOnly"/>: already off the screen (<see cref="ReadWatch{T}"/>), only asked "snoozed now?".
    public static async Task<IReadOnlyDictionary<SyncKey, SyncAnswer>?> ReadAsync(
        IReadOnlyCollection<SyncKey> keys, IReadOnlySet<SyncKey> deletedOnly, IReadOnlySet<SyncKey> tellDone,
        Func<string, int, Task<SyncPage?>> inbox, Func<IReadOnlyList<Guid>, Task<IReadOnlyCollection<Guid>?>> existing,
        IReadOnlySet<SyncKey>? snoozedOnly = null)
    {
        bool Watched(SyncKey k) => snoozedOnly?.Contains(k) == true;
        var answers = new Dictionary<SyncKey, SyncAnswer>();
        var unread = await FindAsync("unread", keys.Where(k => !deletedOnly.Contains(k) && !Watched(k)), inbox);
        if (unread is not { } u) return null;
        foreach (var key in u.Found.Keys) answers[key] = new(ServerState.Open);

        IReadOnlyList<SyncKey> rest = [];
        var hidden = u.Absent.Concat(keys.Where(Watched)).ToList();
        if (hidden.Count > 0)
        {
            var snoozed = await FindAsync("snoozed", hidden, inbox);
            if (snoozed is not { } s) return null;
            foreach (var (key, row) in s.Found) answers[key] = new(ServerState.Snoozed, row.SnoozedUntil);
            rest = [.. s.Absent.Where(k => !Watched(k))];
        }

        var manual = keys.Where(deletedOnly.Contains).ToList();
        var ids = rest.Concat(manual).Where(k => k.Id is not null).Select(k => k.Id!.Value).Distinct().ToList();
        HashSet<Guid>? still = [];
        foreach (var chunk in ids.Chunk(ExistingMax))
        {
            var found = await existing(chunk);
            if (found is null) { still = null; break; }
            still.UnionWith(found);
        }
        bool Deleted(SyncKey k) => k.Id is { } id && still is not null && !still.Contains(id);
        foreach (var key in rest) answers[key] = new(Deleted(key) ? ServerState.Deleted : ServerState.Read);
        foreach (var key in manual.Where(Deleted)) answers[key] = new(ServerState.Deleted);

        var maybeDone = rest.Where(k => k.Id is not null && tellDone.Contains(k) && answers[k].State == ServerState.Read).ToList();
        if (maybeDone.Count > 0 && await FindAsync("done", maybeDone, inbox) is { } done)
            foreach (var key in done.Found.Keys) answers[key] = new(ServerState.Done);
        return answers;
    }

    /// Pages a newest-first list until every key is found or cannot be further down. A key in neither result was not
    /// reached within <see cref="MaxPages"/>. null = a page failed.
    private static async Task<(Dictionary<SyncKey, SyncRow> Found, List<SyncKey> Absent)?> FindAsync(
        string status, IEnumerable<SyncKey> keys, Func<string, int, Task<SyncPage?>> inbox)
    {
        var found = new Dictionary<SyncKey, SyncRow>();
        var absent = new List<SyncKey>();
        var left = keys.Distinct().ToList();
        for (var page = 1; page <= MaxPages && left.Count > 0; page++)
        {
            if (await inbox(status, page) is not { } p) return null;
            foreach (var key in left.ToList())
            {
                if (p.Rows.FirstOrDefault(r => Matches(key, r)) is not { } row) continue;
                found[key] = row;
                left.Remove(key);
            }
            var oldest = p.Rows.Count > 0 ? p.Rows.Min(r => r.At.ToUniversalTime()) : (DateTime?)null;
            foreach (var key in left.Where(k => !p.HasMore || oldest < k.At.ToUniversalTime() - AgeMargin).ToList())
            {
                absent.Add(key);
                left.Remove(key);
            }
        }
        return (found, absent);
    }

    private static bool Matches(SyncKey key, SyncRow row) =>
        key.Id is { } id ? row.Id == id
        : key.Room is { } room && row.TargetUrl?.StartsWith("/chat/" + room, StringComparison.OrdinalIgnoreCase) == true;

    /// Items for which Done and Read differ, so the Done list has to be asked: the ones <see cref="Closes"/> keeps on
    /// Read (every one it can, or a Done would look like a Read and they would stay).
    public static bool DoneMatters(bool acted = false, bool emergency = false, bool again = false) => acted || emergency || again;

    /// Read, while the snooze had more than a minute to run: it was taken off elsewhere, so it is not due at that time
    /// any more (a snooze that only just ended also looks read, and still comes back).
    public static bool Unsnoozed(ServerState state, DateTime due, DateTime now) =>
        state == ServerState.Read && due - now > TimeSpan.FromMinutes(1);

    /// Does this popup / queued item go? <paramref name="busy"/>: being replied to or saving something.
    /// <paramref name="acted"/>: it saved an action itself, so its own flow closes it. An emergency does not leave just
    /// because it was marked read somewhere (that can be "Mark all read"), and neither does one brought back after a
    /// snooze (<paramref name="again"/>: the web marks a row read before it can be snoozed). A window the person opened
    /// themselves only goes when there is nothing left to act on.
    public static bool Closes(ServerState state, bool manual = false, bool busy = false, bool acted = false,
        bool emergency = false, bool madeUpId = false, bool seenOpen = false, bool again = false)
    {
        if (state is ServerState.Unknown or ServerState.Open) return false;
        if (busy || (madeUpId && !seenOpen)) return false;
        if (manual) return state == ServerState.Deleted;
        if (state == ServerState.Read && (emergency || acted || again)) return false;
        return !(state == ServerState.Snoozed && acted);
    }
}

/// Popups that left the screen because they were read elsewhere. The web marks a row read first and offers Snooze
/// afterwards, so a snooze can still come: then the popup is due again when it ends. In memory, like the snoozes.
public sealed class ReadWatch<T>(int max = 50) where T : class
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromHours(24);
    private readonly List<(T Item, DateTime Since)> items = [];

    public IEnumerable<T> Items => items.Select(i => i.Item);

    public void Add(T item, DateTime now)
    {
        Remove(item);
        items.Add((item, now));
        if (items.Count > max) items.RemoveRange(0, items.Count - max);
    }

    public void Remove(T item) => items.RemoveAll(i => ReferenceEquals(i.Item, item));
    public void Expire(DateTime now) => items.RemoveAll(i => now - i.Since > KeepFor);
    public void Clear() => items.Clear();
}

/// An Action Center toast the app put up, kept (also across a restart) so it can be taken down again.
public sealed class ToastRecord
{
    public string Tag { get; set; } = "";
    public string Group { get; set; } = "ipop";
    /// The notifications it stands for (several for "5 unread · …"); none for a live chat toast, which has <see cref="Room"/>.
    public List<Guid> Ids { get; set; } = [];
    public string? Room { get; set; }
    /// The link of the meeting invitation this toast shows: taken down when that meeting is answered, also after a restart.
    public string? InviteUrl { get; set; }
    public DateTime At { get; set; }
    /// The chat's inbox row was seen unread: only then does its absence mean it was read.
    public bool Seen { get; set; }

    public IEnumerable<SyncKey> Keys() => Room is { } room ? [new SyncKey(null, room, At)] : Ids.Select(id => new SyncKey(id, null, At));

    /// Everything it stands for is read, snoozed, done or deleted.
    public bool GoneBy(IReadOnlyDictionary<SyncKey, SyncAnswer> answers)
    {
        var states = Keys().Select(k => answers.TryGetValue(k, out var a) ? a.State : ServerState.Unknown).ToList();
        if (Room is not null && states.Contains(ServerState.Open)) Seen = true;
        return states.Count > 0 && (Room is null || Seen) && states.All(s => s is not (ServerState.Unknown or ServerState.Open));
    }

    /// Same tag = Windows replaced the toast, so the record is replaced too.
    public static void Remember(List<ToastRecord> list, ToastRecord next)
    {
        list.RemoveAll(t => t.Tag == next.Tag && t.Group == next.Group);
        list.Add(next);
        if (list.Count > 100) list.RemoveRange(0, list.Count - 100);
    }

    /// Windows drops a toast from the Action Center after about three days.
    public static void Expire(List<ToastRecord> list, DateTime now) => list.RemoveAll(t => now - t.At > TimeSpan.FromDays(3));
}
