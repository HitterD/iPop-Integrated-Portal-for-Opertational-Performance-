using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Files;

/// <summary>
/// One-off repair approved by the owner for BIGIS #55: SPJ's DSM Auto Block (IP blocked) used to be read as
/// "wrong password", so valid SPJ credentials were marked invalid. Clears IsInvalid and InvalidatedAt for
/// site spj only. Idempotent. Never runs on startup or in a migration: an admin triggers it by hand (or runs
/// docs/deploy/k3s/files-nas-spj-reset.sql) after ICT has put the iPop node IPs on the SPJ Allow List.
/// </summary>
public static class SynologyCredentialRepair
{
    public const string Server = "spj";

    /// <summary>Returns how many rows were reset (0 on a second run).</summary>
    public static Task<int> ResetSpjAsync(IPopDbContext db, CancellationToken ct) =>
        db.SynologyCredentials
            .Where(x => x.Server == Server && x.IsInvalid)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsInvalid, false).SetProperty(x => x.InvalidatedAt, (DateTime?)null), ct);
}
