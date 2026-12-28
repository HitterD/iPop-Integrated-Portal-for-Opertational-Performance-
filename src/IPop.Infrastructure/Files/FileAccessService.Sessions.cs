using System.Collections.Concurrent;
using IPop.Application.Files;
using IPop.Core.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Files;

// The only places where a personal NAS session starts or ends for good. A slow NAS can accept a sign-in long after it was
// sent; the user may have moved to another NAS account or disconnected by then. Row and session therefore change together
// under ChangeLockFor, which is never held while waiting for the NAS.
public partial class FileAccessService
{
    /// <summary>
    /// Takes in an accepted stored sign-in. The session is used only when there is none yet and the row still holds the
    /// password it was made with; otherwise it is closed. Null: the user has stored another sign-in that has no session yet.
    /// </summary>
    private async Task<NasSession?> PublishStoredAsync(SynologyCredential used, string sid, CancellationToken ct)
    {
        var published = false;
        try
        {
            using var _ = await LockChangesAsync(used.UserId, used.Server, ct);
            if (_sessions.TryGetSession(used.UserId, used.Server, out var newer)) return newer;
            var now = await db.SynologyCredentials.AsNoTracking().Where(x => x.UserId == used.UserId && x.Server == used.Server)
                .Select(x => x.ProtectedPassword).FirstOrDefaultAsync(ct)
                ?? throw new SynoException("No Synology credential stored", failure: NasFailure.NoCredential);
            if (now != used.ProtectedPassword) return null;
            var session = new NasSession(sid, used.Username);
            _sessions.Set(used.UserId, used.Server, session);
            published = true;
            return session;
        }
        finally { if (!published) Auth.Close(used.Server, sid, used.UserId); }
    }

    /// <summary>
    /// Stores an accepted typed sign-in, unless the user did something later on this site that is already done
    /// (<paramref name="ticket"/>): then that counts, and this one's session is closed.
    /// </summary>
    private async Task<NasFailure> StoreAsync(Guid userId, string server, string username, string password, string sid, long ticket, CancellationToken ct)
    {
        var published = false;
        try
        {
            using var _ = await LockChangesAsync(userId, server, ct);
            var row = await db.SynologyCredentials.FirstOrDefaultAsync(x => x.UserId == userId && x.Server == server, ct);
            if (_sessions.IsSuperseded(userId, server, ticket))
                return row is null ? NasFailure.NoCredential : NasFailure.None;
            if (row is null)
            {
                row = new SynologyCredential { UserId = userId, Server = server, Username = username.Trim(), ProtectedPassword = _protector.Protect(password), IsInvalid = false, UpdatedAt = DateTime.UtcNow };
                db.SynologyCredentials.Add(row);
            }
            else
            {
                row.Username = username.Trim();
                row.ProtectedPassword = _protector.Protect(password);
                row.IsInvalid = false;
                row.InvalidatedAt = null;
                row.UpdatedAt = DateTime.UtcNow;
                // Written even when they look unchanged: a refusal of the old password may mark the row after it was read here.
                db.Entry(row).Property(x => x.IsInvalid).IsModified = true;
                db.Entry(row).Property(x => x.InvalidatedAt).IsModified = true;
            }
            // Not the caller's token: a caller who leaves now must not end up with the new row and the old account's session.
            await db.SaveChangesAsync(CancellationToken.None);
            // After the row, so a live session always belongs to a password that is already stored.
            _sessions.Set(userId, server, new NasSession(sid, row.Username));
            published = true;
            _sessions.RecordChange(userId, server, ticket);
            _sessions.ClearStoredFailure(userId, server);
            _sessions.RecordOutcome(userId, server, NasFailure.None);
            return NasFailure.None;
        }
        finally { if (!published) Auth.Close(server, sid, userId); }
    }

    public async Task ClearCredentialAsync(Guid userId, string server, CancellationToken ct)
    {
        server = NormalizeServer(server);
        var ticket = _sessions.NextChange();
        using var _ = await LockChangesAsync(userId, server, ct);
        var row = await db.SynologyCredentials.FirstOrDefaultAsync(x => x.UserId == userId && x.Server == server, ct);
        if (row is not null) db.SynologyCredentials.Remove(row);
        _sessions.Remove(userId, server);
        _sessions.ClearStoredFailure(userId, server);
        await db.SaveChangesAsync(ct);
        _sessions.RecordChange(userId, server, ticket);
    }

    // ── One operation, one NAS account ──
    // The service lives as long as one request or one queued transfer. "/home" is another folder for another account, so
    // when the user moves to another account meanwhile, the rest of that operation must not run: not the retry after an
    // expired session, and not the next step either (the next file of a delete, the next batch of a bin).
    private readonly ConcurrentDictionary<(Guid, string), string> _accounts = new();

    public void ExpectAccount(Guid userId, string server, string account) => _accounts[(userId, NormalizeServer(server))] = account;

    /// <summary>A session for one step of an operation; throws when it belongs to another account than the steps before.</summary>
    private async Task<string> GetOperationSidAsync(Guid userId, string server, CancellationToken ct)
    {
        var session = await GetSessionAsync(userId, server, ct);
        // DSM account names ignore case.
        if (!_accounts.GetOrAdd((userId, server), session.Account).Equals(session.Account, StringComparison.OrdinalIgnoreCase))
            throw new SynoException(NasFailure.AccountChanged.Message(), failure: NasFailure.AccountChanged);
        return session.Sid;
    }

    private async Task<Releaser> LockChangesAsync(Guid userId, string server, CancellationToken ct)
    {
        var gate = _sessions.ChangeLockFor(userId, server);
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
