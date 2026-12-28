using IPop.Application.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Files;

// Honest per-site status (BIGIS #55 F).
public partial class FileAccessService
{
    public async Task<IReadOnlyList<SiteStatus>> GetSiteStatusesAsync(Guid userId, CancellationToken ct)
    {
        var rows = await db.SynologyCredentials.AsNoTracking().Where(x => x.UserId == userId)
            .Select(x => new { x.Server, x.IsInvalid, x.Username }).ToListAsync(ct);
        return PlantServers.Select(s =>
        {
            var r = rows.FirstOrDefault(x => x.Server == s);
            return NasSiteStatus.Compute(s, r is not null, r?.IsInvalid ?? false, r?.Username, userId, _sessions);
        }).ToList();
    }

    /// <summary>
    /// Makes sure this site has a live session (signs in with the stored credential if needed, subject to
    /// the brake and the random pause), then reports its status. Called when the user opens Files, never
    /// in the background.
    /// </summary>
    public async Task<SiteStatus> CheckSiteAsync(Guid userId, string server, CancellationToken ct)
    {
        server = NormalizeServer(server);
        try
        {
            // With a live session, one light real call proves it still works and replaces a stale outcome
            // (e.g. "blocked" from before ICT unblocked iPop). Without one, sign in with the stored credential.
            if (_sessions.TryGet(userId, server, out _))
                await BrowseAsync(server, userId, (sid, c) => gateway.GetStorageInfoAsync(server, sid, c), ct);
            else
                await GetSessionAsync(userId, server, ct);
        }
        catch (SynoException) { /* recorded as the outcome */ }
        catch (Exception ex) when ((ex is not OperationCanceledException || !ct.IsCancellationRequested) && !IsDatabaseError(ex))
        {
            // Anything else (a garbled NAS answer, JsonException, …) means the probe got no usable answer:
            // "Not answering", never a 500 (BIGIS #55 review).
            log.LogWarning("NAS status check failed: server {Server}, error {Error}, cause {Cause}, user {UserId}", server, ex.GetType().Name, NasCause.From(ex), userId);
            _sessions.RecordOutcome(userId, server, NasFailure.Unreachable, NasCause.From(ex));
        }
        var r = await db.SynologyCredentials.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId && x.Server == server, ct);
        return NasSiteStatus.Compute(server, r is not null, r?.IsInvalid ?? false, r?.Username, userId, _sessions);
    }

    /// <summary>A database failure (e.g. the credential lookup) is iPop's own error, not a NAS that isn't
    /// answering: it must surface as such, never as a site status.</summary>
    private static bool IsDatabaseError(Exception ex) =>
        ex is System.Data.Common.DbException or DbUpdateException or Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException
        || ex.InnerException is System.Data.Common.DbException;
}
