using IPop.Application.Projects;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

/// The people a Person question may name: the active project members who can do tasks (not viewers). Only the user id and the
/// name leave the server, plus the department so equal names can be told apart (the email when the department is equal too).
/// No NIK and no position, so a requester who is not an admin never sees them.
internal static class ProjectFormPeople
{
    public static async Task<List<FormPersonDto>> LoadAsync(IPopDbContext db, Guid projectId, CancellationToken ct)
    {
        var rows = await db.ProjectMembers.AsNoTracking()
            .Where(m => m.ProjectId == projectId && m.Role != "viewer" && m.User.IsActive)
            .Select(m => new { Id = m.UserId, m.User.Name, m.User.Email, Dept = m.User.Department != null ? m.User.Department.Name : null })
            .ToListAsync(ct);
        return rows.OrderBy(r => r.Name).ThenBy(r => r.Email)
            .Select(r => new FormPersonDto(r.Id, r.Name,
                rows.Count(o => o.Name == r.Name && o.Dept == r.Dept) > 1 ? r.Email : r.Dept))
            .ToList();
    }
}
