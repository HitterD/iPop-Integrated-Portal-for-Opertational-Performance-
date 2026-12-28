using System.Text.Json;
using IPop.Application.Files;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// <summary>What the page and the notification get. No NAS account and no other person's name.</summary>
public sealed record KeptEditDto(Guid Id, string FileName, string Server, string Folder, string Reason, string State,
    DateTime RefusedAt, DateTime ExpiresAt, bool SharedEdit);

/// <summary>
/// Remembers the ONLYOFFICE saves that did not reach the NAS, one row per document session, so the people who made the
/// edits can be told once and can fetch their work. The copy itself stays on the Document Server.
/// </summary>
public sealed class KeptEdits(IPopDbContext db, IRealtime realtime, ILogger<KeptEdits> logger, TimeProvider? clock = null)
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private DateTime Now => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    /// <summary>
    /// Everyone whose edits are in the version of this callback. "users" names only the last editor; the change history
    /// names all of them, but the Document Server leaves it out for a document it opened from a kept copy.
    /// </summary>
    public static HashSet<Guid> EditorsOf(JsonElement callback)
    {
        var ids = new HashSet<Guid>();
        void Add(JsonElement id) { if (id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var g)) ids.Add(g); }
        if (callback.TryGetProperty("users", out var users) && users.ValueKind == JsonValueKind.Array)
            foreach (var u in users.EnumerateArray()) Add(u);
        if (callback.TryGetProperty("history", out var history) && history.ValueKind == JsonValueKind.Object
            && history.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
            foreach (var c in changes.EnumerateArray())
                if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object
                    && user.TryGetProperty("id", out var id)) Add(id);
        return ids;
    }

    /// <summary>The save did not reach the NAS. <paramref name="closed"/>: the last editor left, so the Document Server now keeps a copy.</summary>
    public async Task RefusedAsync(string docKey, string server, string path, string reason, IReadOnlyCollection<Guid> editors, bool closed)
    {
        var known = await db.Users.Where(u => editors.Contains(u.Id)).Select(u => u.Id).ToListAsync();
        if (known.Count == 0) return;
        var row = await FindAsync(docKey);
        if (row is null)
        {
            row = New();
            db.KeptEdits.Add(row);
            try { await SaveAsync(); return; }
            catch (DbUpdateException)   // two callbacks of one document at the same time
            {
                db.ChangeTracker.Clear();
                row = await FindAsync(docKey);
                if (row is null) throw;
            }
        }
        await SaveAsync();

        KeptEdit New() => new() { Id = Guid.NewGuid(), DocKey = docKey, Server = server, Path = path, Reason = reason, State = "", RefusedAt = Now };

        async Task SaveAsync()
        {
            // An earlier copy of this session is gone (its edits are on the NAS): this is a new one, with its own people.
            if (row.ClosedAt is not null) { row.Authors.RemoveAll(a => !known.Contains(a.UserId)); row.ClosedAt = null; row.State = ""; }
            var before = row.State;
            var had = row.Authors.Select(a => a.UserId).ToHashSet();
            row.Reason = reason;
            row.RefusedAt = Now;
            // A copy that is already there stays downloadable while the document is open again.
            row.State = closed || before == KeptEditStates.Available ? KeptEditStates.Available : KeptEditStates.Editing;
            foreach (var id in known.Where(id => !had.Contains(id))) row.Authors.Add(new KeptEditAuthor { KeptEditId = row.Id, UserId = id });
            await db.SaveChangesAsync();
            // Once when it happens and once when the copy is ready, not at every Save.
            var tell = row.State != before ? row.Authors.Select(a => a.UserId).ToList() : known.Where(id => !had.Contains(id)).ToList();
            if (tell.Count == 0) return;
            var niks = await db.Users.Where(u => tell.Contains(u.Id)).Select(u => u.Nik).ToListAsync();
            try { await realtime.ToUsersAsync(niks, RealtimeEvents.EditsKept, ToDto(row, row.Authors.Count)); }
            catch (Exception ex) { logger.LogWarning("Telling the editors about a kept copy failed: {Error}", ChatLogText.Failure(ex)); }
        }
    }

    /// <summary>
    /// A save reached the NAS. The Document Server drops its copy only when the document is closed, so while it is open
    /// a copy that already exists stays on the list.
    /// </summary>
    public Task SavedAsync(string docKey, bool closed) =>
        db.KeptEdits.Where(k => k.DocKey == docKey && k.ClosedAt == null && (closed || k.State == KeptEditStates.Editing))
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.State, KeptEditStates.Saved).SetProperty(k => k.ClosedAt, Now));

    public Task OpenedAsync(string docKey, CancellationToken ct) =>
        db.KeptEdits.Where(k => k.DocKey == docKey && k.ClosedAt == null).ExecuteUpdateAsync(s => s.SetProperty(k => k.OpenedAt, Now), ct);

    public Task GoneAsync(Guid id, string state, CancellationToken ct) =>
        db.KeptEdits.Where(k => k.Id == id && k.ClosedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.State, state).SetProperty(k => k.ClosedAt, Now), ct);

    public static string ReasonOf(NasFailure? failure) => failure switch
    {
        NasFailure.AccountChanged => KeptEditReasons.AccountChanged,
        null => KeptEditReasons.NoAccess,
        NasFailure.NoCredential or NasFailure.BadCredentials or NasFailure.AccountDisabled or NasFailure.PasswordExpired or NasFailure.OtpRequired => KeptEditReasons.SignedOut,
        _ => KeptEditReasons.NasError,
    };

    internal static KeptEditDto ToDto(KeptEdit k, int people) => new(k.Id, FilePaths.NameOf(k.Path), k.Server.Trim().ToLowerInvariant(),
        FilePaths.ParentOf(k.Path), k.Reason, k.State, k.RefusedAt, k.RefusedAt + Retention, people > 1);

    private Task<KeptEdit?> FindAsync(string docKey) => db.KeptEdits.Include(k => k.Authors).FirstOrDefaultAsync(k => k.DocKey == docKey);
}
