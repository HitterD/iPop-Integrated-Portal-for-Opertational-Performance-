using IPop.Application.Realtime;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

/// Who hears projectChanged: the people who can have the project on screen, not everyone who is signed in.
public static class ProjectAudience
{
    /// These roles see every project on the Overview (PortfolioService); "Admin" also opens each one.
    internal static readonly string[] SeeAllRoles = ["Admin", "HR", "Super Admin", "SuperAdmin"];

    /// <param name="also">Someone who just lost the project (removed member): their page must still hear it.</param>
    public static async Task PushChangedAsync(IPopDbContext db, IRealtime realtime, Guid projectId,
        Guid? also = null, CancellationToken ct = default)
    {
        var ids = db.ProjectMembers.Where(m => m.ProjectId == projectId).Select(m => m.UserId)
            .Union(db.UserRoles.Where(r => SeeAllRoles.Contains(r.Role.Name)).Select(r => r.UserId));
        var niks = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id) || u.Id == also)
            .Select(u => u.Nik).ToListAsync(ct);
        await realtime.ToUsersAsync(niks, RealtimeEvents.ProjectChanged, projectId, ct);
    }
}
