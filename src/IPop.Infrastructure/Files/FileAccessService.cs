using IPop.Application.Files;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Files;

public partial class FileAccessService(
    IPopDbContext db,
    ISynologyGateway gateway,
    IDataProtectionProvider protector,
    IConfiguration cfg,
    ILogger<FileAccessService> log,
    SynologySessionCache? sessions = null) : IFileAccessService
{
    private const string Purpose = "synology-credential";
    private readonly IDataProtector _protector = protector.CreateProtector(Purpose);
    // Singleton in the app; tests that construct the service directly get a private one.
    private readonly SynologySessionCache _sessions = sessions ?? new SynologySessionCache();
    private SynologyAuth Auth => new(gateway, _sessions, log);

    public async Task<(bool Ok, string? Error)> SetCredentialAsync(Guid userId, string server, string username, string password, CancellationToken ct)
    {
        var r = await CheckCredentialAsync(userId, server, username, password, ct);
        return (r.Ok, r.Error);
    }

    public async Task<CredentialCheck> CheckCredentialAsync(Guid userId, string server, string username, string password, CancellationToken ct)
    {
        server = NormalizeServer(server);
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return new CredentialCheck(false, "Username and password are required.", "missing_fields");

        var ticket = _sessions.NextChange();
        string sid;
        try { sid = await Auth.LoginAsync(server, username.Trim(), password, userId, SynologyAuth.Kind.Interactive, ct); }
        catch (SynoException ex) when (ex.Failure != NasFailure.None)
        {
            // The text is ours, never an exception name (B5).
            return new CredentialCheck(false, ex.Failure.Message(), ex.Failure.Code());
        }

        var stored = await StoreAsync(userId, server, username, password, sid, ticket, ct);
        return stored == NasFailure.None ? CredentialCheck.Success : new CredentialCheck(false, stored.Message(), stored.Code());
    }

    public static readonly string[] PlantServers = ["spj", "krw", "jtb", "smg"];

    public Task<IReadOnlyList<SiteConnectResult>> ConnectAllAsync(Guid userId, string username, string password, CancellationToken ct)
        => ConnectSitesAsync(userId, null, username, password, ct);

    public async Task<IReadOnlyList<SiteConnectResult>> ConnectSitesAsync(Guid userId, IReadOnlyCollection<string>? servers, string username, string password, CancellationToken ct)
    {
        var targets = servers is { Count: > 0 }
            ? PlantServers.Where(s => servers.Contains(s, StringComparer.OrdinalIgnoreCase)).ToArray()
            : PlantServers;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return targets.Select(s => new SiteConnectResult(s, "rejected", "Username and password are required.", "missing_fields")).ToList();

        // One attempt per NAS, in parallel (one slow plant link must not hold up the others);
        // the DbContext writes afterwards stay sequential. A NAS that just failed to connect is not tried again:
        // the answer would be the same, and the sites that work would wait for it.
        var user = username.Trim();
        var ticket = _sessions.NextChange();
        var attempts = await Task.WhenAll(targets.Select(async server =>
        {
            if (_sessions.HasNoConnection(server, DateTime.UtcNow, out _)) return (server, sid: (string?)null, failure: NasFailure.Unreachable);
            try { return (server, sid: (string?)await Auth.LoginAsync(server, user, password, userId, SynologyAuth.Kind.Interactive, ct), failure: NasFailure.None); }
            catch (SynoException ex) when (ex.Failure != NasFailure.None) { return (server, sid: (string?)null, failure: ex.Failure); }
        }));

        for (var i = 0; i < attempts.Length; i++)
            if (attempts[i].sid is { } sid)
                attempts[i].failure = await StoreAsync(userId, attempts[i].server, user, password, sid, ticket, ct);

        return attempts.Select(a => a.failure == NasFailure.None
            ? new SiteConnectResult(a.server, "connected", null)
            : new SiteConnectResult(a.server, ConnectStatus(a.failure), a.failure.Message(), a.failure.Code())).ToList();
    }

    /// The coarse status the current UI understands; <see cref="SiteConnectResult.Code"/> carries the cause.
    private static string ConnectStatus(NasFailure f) => f switch
    {
        NasFailure.Unreachable => "unreachable",
        NasFailure.IpBlocked or NasFailure.Held => "blocked",
        _ => "rejected",
    };

    public async Task<(bool Found, CredentialDto? Credential)> GetCredentialAsync(Guid userId, string server, CancellationToken ct)
    {
        server = NormalizeServer(server);
        var row = await db.SynologyCredentials.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId && x.Server == server, ct);
        if (row is null) return (false, null);
        return (true, new CredentialDto(row.Server, true, row.IsInvalid, row.Username));
    }

    public async Task<IReadOnlyList<CredentialDto>> ListCredentialsAsync(Guid userId, CancellationToken ct)
    {
        var rows = await db.SynologyCredentials.AsNoTracking().Where(x => x.UserId == userId).ToListAsync(ct);
        return rows.Select(r => new CredentialDto(r.Server, true, r.IsInvalid, r.Username)).ToList();
    }

    public void DropSession(Guid userId, string server) => _sessions.Remove(userId, NormalizeServer(server));
    public void DropAllSessions(Guid userId) => _sessions.RemoveAll(userId);

    public Task<IReadOnlyList<string>> ListSharesAsync(Guid userId, string server, CancellationToken ct)
        => BrowseAsync(server, userId, (sid, c) => gateway.ListSharesAsync(server, sid, c), ct);

    public Task<IReadOnlyList<SynoItem>> ListFolderAsync(Guid userId, string server, string path, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.ListFolderAsync(server, sid, path, c), ct);

    public Task<Stream> DownloadAsync(Guid userId, string server, string path, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.DownloadAsync(server, sid, path, c), ct);

    public Task<SynoThumb?> ThumbAsync(Guid userId, string server, string path, CancellationToken ct)
        => BrowseAsync(server, userId, (sid, c) => gateway.GetThumbAsync(server, sid, path, c), ct);

    public Task RenameAsync(Guid userId, string server, string path, string name, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.RenameAsync(server, sid, path, name, c), ct);

    public Task CreateFolderAsync(Guid userId, string server, string folderPath, string name, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.CreateFolderAsync(server, sid, folderPath, name, c), ct);

    public Task DeleteAsync(Guid userId, string server, string path, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.DeleteAsync(server, sid, path, c), ct);

    public Task CopyMoveAsync(Guid userId, string server, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.CopyMoveAsync(server, sid, paths, destDir, removeSrc, overwrite, c), ct);

    public Task CopyMoveAndWaitAsync(Guid userId, string server, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct)
    {
        var list = paths.ToList();
        return WithSid(server, userId, (sid, c) => gateway.CopyMoveAndWaitAsync(server, sid, list, destDir, removeSrc, overwrite, c), ct);
    }

    public Task EnsureFolderAsync(Guid userId, string server, string folderPath, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.EnsureFolderAsync(server, sid, folderPath, c), ct);

    public Task DeleteManyAsync(Guid userId, string server, IReadOnlyList<string> paths, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.DeleteManyAsync(server, sid, paths, c), ct);

    public Task<SynoShareLink> CreateSharingLinkAsync(Guid userId, string server, string path, string? password, int? expiresInDays, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.CreateSharingLinkAsync(server, sid, path, password, expiresInDays, c), ct);

    public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(Guid userId, string server, string? path, CancellationToken ct)
        => WithSid(server, userId, async (sid, c) =>
        {
            var links = await gateway.ListSharingLinksAsync(server, sid, c);
            if (!string.IsNullOrWhiteSpace(path))
                return links.Where(l => l.Path == path).ToList();
            return links;
        }, ct);

    public Task DeleteSharingLinkAsync(Guid userId, string server, string id, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.DeleteSharingLinkAsync(server, sid, id, c), ct);

    public Task<SynoStorageInfo> GetStorageInfoAsync(Guid userId, string server, CancellationToken ct)
        => BrowseAsync(server, userId, (sid, c) => gateway.GetStorageInfoAsync(server, sid, c), ct);

    public Task<SynoFileInfo> GetFileInfoAsync(Guid userId, string server, string path, CancellationToken ct)
        => WithSid(server, userId, (sid, c) => gateway.GetFileInfoAsync(server, sid, path, c), ct);

    public Task<bool> CanWriteAsync(Guid userId, string server, string path, SynoFileInfo? known, CancellationToken ct)
        => WithSid(server, userId, async (sid, c) =>
        {
            var slash = path.LastIndexOf('/');
            var dir = slash > 0 ? path[..slash] : "/";
            var answer = await gateway.CanWriteAsync(server, sid, dir, path[(slash + 1)..], c);
            if (answer is bool b) return b;
            known ??= await gateway.GetFileInfoAsync(server, sid, path, c);
            return known.AclWrite == true;
        }, ct);

    public Task<string> SearchStartAsync(Guid userId, string server, IReadOnlyList<string> folderPaths, string pattern, CancellationToken ct)
        => BrowseAsync(server, userId, (sid, c) => gateway.SearchStartAsync(server, sid, folderPaths, pattern, c), ct);

    public Task<SynoSearchPage> SearchListAsync(Guid userId, string server, string taskId, int offset, int limit, CancellationToken ct)
        => BrowseAsync(server, userId, (sid, c) => gateway.SearchListAsync(server, sid, taskId, offset, limit, c), ct);

    public async Task SearchStopAsync(Guid userId, string server, string taskId, CancellationToken ct)
    {
        // Best effort: DSM drops finished or orphaned search tasks on its own.
        try { await WithSid(server, userId, (sid, c) => gateway.SearchStopAsync(server, sid, taskId, c), ct); }
        catch (SynoException) { }
    }

    public Task UploadAsync(Guid userId, string server, string dir, string filename, Stream content, CancellationToken ct)
        => UploadAsync(userId, server, dir, filename, content, overwrite: true, ct);

    public async Task UploadAsync(Guid userId, string server, string dir, string filename, Stream content, bool overwrite, CancellationToken ct)
    {
        server = NormalizeServer(server);
        // A session-expired retry must resend the same bytes. The first attempt reads the stream to
        // the end, so a non-seekable source (OnlyOffice's HTTP download) is spooled to disk first —
        // retrying on the drained stream would overwrite the file with nothing.
        Stream? spool = null;
        if (!content.CanSeek)
        {
            spool = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None,
                81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            await content.CopyToAsync(spool, ct);
            spool.Position = 0;
            content = spool;
        }
        try
        {
            var start = content.Position;
            var sid = await GetOperationSidAsync(userId, server, ct);
            try { await Guard(userId, server, async () => { await gateway.UploadAsync(server, sid, dir, filename, content, overwrite, ct); return true; }, ct); }
            catch (SynoException ex) when (ex.IsSessionExpired)
            {
                _sessions.Remove(userId, server);
                var fresh = await GetOperationSidAsync(userId, server, ct);
                content.Position = start;
                await Guard(userId, server, async () => { await gateway.UploadAsync(server, fresh, dir, filename, content, overwrite, ct); return true; }, ct);
            }
        }
        finally
        {
            if (spool is not null) await spool.DisposeAsync();
        }
    }

    /// <summary>
    /// A call a page is waiting for. While the NAS is marked "no connection" it fails at once, also with a live
    /// session. Transfers, zips and moves use <see cref="WithSid{T}"/> and keep trying on their live session:
    /// one failed connect must not fail every remaining file of a running job.
    /// </summary>
    private async Task<T> BrowseAsync<T>(string server, Guid userId, Func<string, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        if (_sessions.HasNoConnection(NormalizeServer(server), DateTime.UtcNow, out var cause))
            throw SynologyAuth.Unreachable(server, cause);
        // After a change of account the page simply shows the new account's files.
        return await WithSessionAsync(server, userId, async (u, s, c) => (await GetSessionAsync(u, s, c)).Sid, action, ct);
    }

    /// <summary>A step of an operation: never with another NAS account than the steps before (<see cref="GetOperationSidAsync"/>).</summary>
    private Task<T> WithSid<T>(string server, Guid userId, Func<string, CancellationToken, Task<T>> action, CancellationToken ct)
        => WithSessionAsync(server, userId, GetOperationSidAsync, action, ct);

    private async Task<T> WithSessionAsync<T>(string server, Guid userId, Func<Guid, string, CancellationToken, Task<string>> getSid,
        Func<string, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        server = NormalizeServer(server);
        var sid = await getSid(userId, server, ct);
        try { return await Guard(userId, server, () => action(sid, ct), ct); }
        catch (SynoException ex) when (ex.IsSessionExpired)
        {
            _sessions.Remove(userId, server);
            var fresh = await getSid(userId, server, ct);
            return await Guard(userId, server, () => action(fresh, ct), ct);
        }
    }

    /// <summary>
    /// A call on a live session: a timeout or transport error becomes a structured "unreachable" (502, not
    /// 500; B6), and the outcome feeds the honest per-site status.
    /// </summary>
    private async Task<T> Guard<T>(Guid userId, string server, Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            var result = await SynologyAuth.GuardAsync(server, call, ct);
            _sessions.MarkConnected(server);
            _sessions.RecordOutcome(userId, server, NasFailure.None);
            return result;
        }
        catch (SynoException ex) when (ex.Failure == NasFailure.Unreachable)
        {
            if (ex.NoConnection) _sessions.MarkUnreachable(server, DateTime.UtcNow, ex.Cause, noConnection: true);
            _sessions.RecordOutcome(userId, server, NasFailure.Unreachable, ex.Cause);
            throw;
        }
    }

    private Task WithSid(string server, Guid userId, Func<string, CancellationToken, Task> action, CancellationToken ct)
        => WithSid<bool>(server, userId, async (sid, c) => { await action(sid, c); return true; }, ct);

    private async Task<NasSession> GetSessionAsync(Guid userId, string server, CancellationToken ct)
    {
        server = NormalizeServer(server);
        if (_sessions.TryGetSession(userId, server, out var cached)) return cached;
        if (_sessions.TryGetUnreachable(server, DateTime.UtcNow, out var markCause, out _))
            throw SynologyAuth.Unreachable(server, markCause);

        var gate = _sessions.LockFor(userId, server);
        await gate.WaitAsync(ct);
        try
        {
            if (_sessions.TryGetSession(userId, server, out var raced)) return raced;
            // Whoever held the lock may just have found the NAS down: don't wait for the same connect again.
            if (_sessions.TryGetUnreachable(server, DateTime.UtcNow, out markCause, out _))
                throw SynologyAuth.Unreachable(server, markCause);
            // One refused stored login is not replayed on every request (BIGIS #55 review).
            if (_sessions.TryGetStoredFailure(userId, server, out var known))
                throw new SynoException(known.Message(), failure: known);
            return await LoginAsync(userId, server, ct);
        }
        finally { gate.Release(); }
    }

    private async Task<NasSession> LoginAsync(Guid userId, string server, CancellationToken ct)
    {
        var row = await db.SynologyCredentials.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId && x.Server == server, ct)
            ?? throw new SynoException("No Synology credential stored", failure: NasFailure.NoCredential);
        if (row.IsInvalid)
            throw new SynoException("Stored credential is invalid — re-enter it", failure: NasFailure.BadCredentials);

        string password;
        try { password = _protector.Unprotect(row.ProtectedPassword); }
        catch { throw new SynoException("Could not decrypt stored credential", failure: NasFailure.NoCredential); }

        string sid;
        try { sid = await Auth.LoginAsync(server, row.Username, password, userId, SynologyAuth.Kind.Stored, ct); }
        // There was no session when this sign-in was sent: the user has signed in with a new password meanwhile,
        // and the answer is about the old one.
        catch (SynoException) when (_sessions.TryGetSession(userId, server, out var newer))
        {
            return newer;
        }
        catch (SynoException ex) when (!ex.Failure.InvalidatesCredential())
        {
            _sessions.RecordStoredFailure(userId, server, ex.Failure);
            throw;
        }
        catch (SynoException ex) when (ex.Failure.InvalidatesCredential())
        {
            // Only a refused password (or disabled account) invalidates the stored row. An IP block, OTP
            // prompt, expired password or outage leaves it alone (B1). Only the row that still holds the refused
            // password: the user may have stored a new one while the NAS was thinking.
            var now = DateTime.UtcNow;
            await db.SynologyCredentials.Where(x => x.UserId == userId && x.Server == server && x.ProtectedPassword == row.ProtectedPassword)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsInvalid, true).SetProperty(x => x.InvalidatedAt, now), ct);
            throw new SynoException("Stored credential rejected — re-enter it", ex.Code, failure: ex.Failure);
        }
        // Null: the user stored another sign-in meanwhile, so sign in with that one.
        return await PublishStoredAsync(row, sid, ct) ?? await LoginAsync(userId, server, ct);
    }

    private static string NormalizeServer(string s) => s.Trim().ToLowerInvariant() switch
    {
        "spj" or "krw" or "jtb" or "smg" or "ict" => s.Trim().ToLowerInvariant(),
        _ => throw new SynoException($"Unknown server '{s}' — expected spj/krw/jtb/smg/ict")
    };
}
