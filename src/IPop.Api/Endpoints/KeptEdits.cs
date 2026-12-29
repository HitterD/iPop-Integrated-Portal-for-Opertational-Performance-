using System.Text.Json;
using System.Globalization;
using IPop.Application.Files;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// <summary>
/// What the page and the notification get. No NAS account and no other person's name. <c>DownloadedAt</c> is the reader's own
/// and is left out of the event, which goes to everyone who edited. <c>Key</c> is the document key the editor page has in its
/// config: a path is not enough, because "/home" is another folder for another NAS account.
/// </summary>
public sealed record KeptEditDto(Guid Id, string FileName, string Server, string Folder, string Reason, string State,
    DateTime RefusedAt, DateTime ExpiresAt, bool SharedEdit, DateTime? DownloadedAt = null, string? Key = null);

/// <summary>
/// Remembers the ONLYOFFICE saves that did not reach the NAS, one row per document session, so the people who made the
/// edits can be told once and can fetch their work. The copy itself stays on the Document Server.
/// </summary>
public sealed class KeptEdits(IPopDbContext db, IRealtime realtime, ILogger<KeptEdits> logger, TimeProvider? clock = null,
    INotificationGatewayService? notifications = null, INotificationNeeds? needs = null)
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly TimeSpan Wib = TimeSpan.FromHours(7);

    /// The copy stays until the end of its last day (WIB), so "Download your copy by 28 Jan" is true all day.
    public static DateTime ExpiresAt(DateTime refusedAt) => (refusedAt + Retention + Wib).Date.AddDays(1).AddSeconds(-1) - Wib;
    /// Copies refused before this moment have expired.
    public static DateTime ExpiredBefore(DateTime now) => (now + Wib).Date - Wib - Retention;
    private DateTime Now => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    /// <summary>
    /// The people who typed, from the change history. Never from "users": for a document opened from a kept copy that is also
    /// someone who only opened it, or only pressed Save, and "notmodified" does not tell them apart (measured on 9.4.0).
    /// Such a callback has no history, so nobody new gets access to the copy.
    /// </summary>
    public static HashSet<Guid> EditorsOf(JsonElement callback)
    {
        var ids = new HashSet<Guid>();
        if (callback.TryGetProperty("history", out var history) && history.ValueKind == JsonValueKind.Object
            && history.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
            foreach (var c in changes.EnumerateArray())
                if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object
                    && user.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var g)) ids.Add(g);
        return ids;
    }

    /// <summary>
    /// Can this version differ from the copy the document was opened from? Without a history only "notmodified" tells, and it
    /// is missing when the document was opened and closed again without typing or Save (measured on 9.4.0).
    /// </summary>
    public static bool MayHaveChanged(JsonElement callback) =>
        EditorsOf(callback).Count > 0 || callback.TryGetProperty("notmodified", out var n) && n.ValueKind is JsonValueKind.True or JsonValueKind.False;

    /// <summary>The save did not reach the NAS. <paramref name="closed"/>: the last editor left, so the Document Server now keeps a copy.</summary>
    public async Task RefusedAsync(string docKey, string server, string path, string reason, IReadOnlyCollection<Guid> editors, bool closed, bool changed = true)
    {
        var known = await db.Users.Where(u => editors.Contains(u.Id)).Select(u => u.Id).ToListAsync();
        // Without a history the document came from a copy, so when no row is open it is the last one after all.
        var row = await FindAsync(docKey, open: true) ?? (known.Count == 0 ? await FindAsync(docKey, open: false) : null);
        if (row is null)
        {
            if (known.Count == 0) return;
            row = New();
            db.KeptEdits.Add(row);
            try { await SaveAsync(); return; }
            catch (DbUpdateException)   // two callbacks of one document at the same time
            {
                db.ChangeTracker.Clear();
                row = await FindAsync(docKey, open: true);
                if (row is null) throw;
            }
        }
        await SaveAsync();

        KeptEdit New() => new() { Id = Guid.NewGuid(), DocKey = docKey, Server = server, Path = path, Reason = reason, State = "", RefusedAt = Now };

        async Task SaveAsync()
        {
            if (row.ClosedAt is not null) { row.ClosedAt = null; row.State = ""; }
            var before = row.State;
            var had = row.Authors.Select(a => a.UserId).ToHashSet();
            row.Reason = reason;
            row.RefusedAt = Now;
            // A copy that is already there stays downloadable while the document is open again.
            row.State = closed || before == KeptEditStates.Available ? KeptEditStates.Available : KeptEditStates.Editing;
            // It replaces the copy they have: they are told once more. The time of that download makes the key of the new notification.
            var replaced = new Dictionary<Guid, DateTime>();
            if (closed && changed)
                foreach (var a in row.Authors.Where(a => a.DownloadedAt is not null)) { replaced[a.UserId] = a.DownloadedAt!.Value; a.DownloadedAt = null; }
            foreach (var id in known.Where(id => !had.Contains(id))) row.Authors.Add(new KeptEditAuthor { KeptEditId = row.Id, UserId = id });
            await db.SaveChangesAsync();
            // Once when it happens and once when the copy is ready, not at every Save.
            // Refused again in a document that was opened from its copy: the page that is open has to know, the state stays.
            if (!closed && before == KeptEditStates.Available) await TellAsync(row, row.Authors.Select(a => a.UserId).ToList(), KeptEditStates.Editing);
            var tell = row.State != before ? row.Authors.Select(a => a.UserId).ToList() : known.Where(id => !had.Contains(id)).ToList();
            await TellAsync(row, tell);
            if (closed) await NotifyAsync(row, replaced);
        }
    }

    /// <summary>
    /// The notification about a copy that can be downloaded: one per person (the idempotency key), and one more only when a
    /// newer copy replaces the one they downloaded. All of them open the same item, so an older one offers the newest copy. The page reads the state from the server, so this text only says what is true when it is sent.
    /// </summary>
    private async Task NotifyAsync(KeptEdit row, Dictionary<Guid, DateTime>? replaced = null)
    {
        if (notifications is null) return;
        var until = ExpiresAt(row.RefusedAt);
        var body = $"The file on the NAS is unchanged. Download your copy by {(until + Wib).ToString("d MMM", CultureInfo.InvariantCulture)}.";
        foreach (var userId in row.Authors.Select(a => a.UserId))
            try
            {
                await notifications.PublishInternalAsync("files", "files.edits_kept", $"Edits not saved: {FilePaths.NameOf(row.Path)}", body,
                    new NotificationTarget(UserId: userId), new NotificationMeta(TargetKey: KeyOf(row.Id), Needs: Need, NeedsUntil: until),
                    idempotencyKey: $"{KeyOf(row.Id)}:{userId:D}" + (replaced is not null && replaced.TryGetValue(userId, out var had) ? $":{new DateTimeOffset(DateTime.SpecifyKind(had, DateTimeKind.Utc)).ToUnixTimeMilliseconds()}" : ""), priority: "high", targetUrl: $"/notifications?open={KeyOf(row.Id)}");
            }
            catch (Exception ex) { logger.LogWarning("The notification about kept copy {Id} failed: {Error}", row.Id, ChatLogText.Failure(ex)); }
    }

    private const string Need = "download";
    private static string KeyOf(Guid id) => $"kept-edit:{id:D}";

    /// Nothing left to do about the copy: the notification no longer says "Download by".
    private Task SettleAsync(Guid id, IReadOnlyCollection<Guid> people) =>
        needs is null || people.Count == 0 ? Task.CompletedTask : needs.ResolveAsync(people, KeyOf(id), Need, CancellationToken.None);

    /// <summary>The copy of a document we thought was still open turns out to be there: the callback on closing never arrived.</summary>
    public async Task ReadyAsync(KeptEdit row, CancellationToken ct)
    {
        row.RefusedAt = Now;   // the page that closed the document waits for a copy newer than its last Save
        var changed = await db.KeptEdits.Where(k => k.Id == row.Id && k.State == KeptEditStates.Editing)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.State, KeptEditStates.Available).SetProperty(k => k.RefusedAt, row.RefusedAt), ct);
        row.State = KeptEditStates.Available;
        if (changed == 0) return;
        await TellAsync(row, row.Authors.Select(a => a.UserId).ToList());
        await NotifyAsync(row);
    }

    /// <summary>Whoever pressed Save sees on their page whether it reached the NAS, also when they typed nothing themselves.</summary>
    public Task TellSaveAsync(JsonElement callback, string? key, bool saved)
    {
        var pressed = new List<Guid>();
        if (callback.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array)
            foreach (var a in actions.EnumerateArray())
                if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("userid", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var g)) pressed.Add(g);
        return PushAsync(pressed, RealtimeEvents.DocumentSave, new { key, saved });
    }

    private Task TellAsync(KeptEdit row, List<Guid> people, string? state = null)
    {
        var dto = ToDto(row, row.Authors.Count);
        return PushAsync(people, RealtimeEvents.EditsKept, state is null ? dto : dto with { State = state });
    }

    private async Task PushAsync(List<Guid> people, string evt, object payload)
    {
        if (people.Count == 0) return;
        try { await realtime.ToUsersAsync(await db.Users.Where(u => people.Contains(u.Id)).Select(u => u.Nik).ToListAsync(), evt, payload); }
        catch (Exception ex) { logger.LogWarning("Telling the editors about a save failed: {Error}", ChatLogText.Failure(ex)); }
    }

    /// <summary>
    /// A save reached the NAS. The Document Server drops its copy only when the document is closed, so while it is open
    /// a copy that already exists stays on the list.
    /// </summary>
    public async Task SavedAsync(string docKey, bool closed)
    {
        var row = await FindAsync(docKey, open: true);
        if (row is null || !closed && row.State != KeptEditStates.Editing) return;
        row.State = KeptEditStates.Saved;
        row.ClosedAt = Now;
        await db.SaveChangesAsync();
        var people = row.Authors.Select(a => a.UserId).ToList();
        await TellAsync(row, people);
        await SettleAsync(row.Id, people);
    }

    public async Task<int> DownloadedAsync(Guid id, Guid userId, CancellationToken ct)
    {
        var n = await db.Set<KeptEditAuthor>().Where(a => a.KeptEditId == id && a.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(a => a.DownloadedAt, Now), ct);
        if (n > 0) await SettleAsync(id, [userId]);
        return n;
    }

    /// <summary>Notes that the document is in use. True: it holds edits that are not on the NAS yet, because it opens from their copy.</summary>
    public async Task<bool> OpenedAsync(string docKey, CancellationToken ct) => await
        db.KeptEdits.Where(k => k.DocKey == docKey && k.ClosedAt == null).ExecuteUpdateAsync(s => s.SetProperty(k => k.OpenedAt, Now), ct) > 0;

    public async Task GoneAsync(Guid id, string state, CancellationToken ct)
    {
        await db.KeptEdits.Where(k => k.Id == id && k.ClosedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.State, state).SetProperty(k => k.ClosedAt, Now), ct);
        await SettleAsync(id, await db.Set<KeptEditAuthor>().Where(a => a.KeptEditId == id).Select(a => a.UserId).ToListAsync(ct));
    }

    public static string ReasonOf(NasFailure? failure) => failure switch
    {
        NasFailure.AccountChanged => KeptEditReasons.AccountChanged,
        null => KeptEditReasons.NoAccess,
        NasFailure.NoCredential or NasFailure.BadCredentials or NasFailure.AccountDisabled or NasFailure.PasswordExpired or NasFailure.OtpRequired => KeptEditReasons.SignedOut,
        _ => KeptEditReasons.NasError,
    };

    internal static KeptEditDto ToDto(KeptEdit k, int people, DateTime? downloadedAt = null) => new(k.Id, FilePaths.NameOf(k.Path), k.Server.Trim().ToLowerInvariant(),
        FilePaths.ParentOf(k.Path), k.Reason, k.State, k.RefusedAt, ExpiresAt(k.RefusedAt), people > 1, downloadedAt, k.DocKey);

    private Task<KeptEdit?> FindAsync(string docKey, bool open) => db.KeptEdits.Include(k => k.Authors)
        .Where(k => k.DocKey == docKey && (k.ClosedAt == null) == open).OrderByDescending(k => k.RefusedAt).FirstOrDefaultAsync();
}
