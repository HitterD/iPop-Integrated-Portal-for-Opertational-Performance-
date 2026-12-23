using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

// Owner decision 2026-12-23: a new request is never left without somebody to hear about it.
public sealed partial class ProjectFormService
{
    /// Who is told: the responsible person, else the project owner, else the managers ("project admin"), else the members,
    /// else the application Admins (they may open any project). Only active accounts; viewers cannot act on a request.
    private async Task<(List<Guid> Users, bool AsAdmin)> RequestRecipientsAsync(Guid projectId, Guid responsibleId, Guid ownerId, CancellationToken ct)
    {
        var active = await db.ProjectMembers.Where(m => m.ProjectId == projectId && m.User.IsActive)
            .Select(m => new { m.UserId, m.Role }).ToListAsync(ct);
        if (active.Any(m => m.UserId == responsibleId && m.Role != "viewer")) return ([responsibleId], false);
        if (active.Any(m => m.UserId == ownerId)) return ([ownerId], false);
        foreach (var roles in new[] { new[] { "owner", "manager" }, ["member"] })
        {
            var tier = active.Where(m => roles.Contains(m.Role)).Select(m => m.UserId).ToList();
            if (tier.Count > 0) return (tier, false);
        }
        var admins = await db.UserRoles.Where(r => r.Role.Name == "Admin" && db.Users.Any(u => u.Id == r.UserId && u.IsActive))
            .Select(r => r.UserId).ToListAsync(ct);
        return (admins, true);
    }
}
