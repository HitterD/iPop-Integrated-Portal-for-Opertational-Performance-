using System.Text.Json;
using IPop.Application.Rbac;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Rbac;

/// Seeds the permission presets. Runs on every startup (and every prod migrate Job): creates missing roles and
/// grants each preset permission ONCE. A grant an admin later revokes stays revoked: what has been granted is
/// remembered in AppSettings <see cref="AppliedKey"/> ("Role|code" list), and a remembered grant is never re-added.
/// A code added to a preset in a later release is not in that list yet, so it is granted once on the next sync.
/// Never removes a grant an admin added.
public static class RolePresets
{
    public const string HrNews = RoleNames.HrNews;
    public const string HcApproval = RoleNames.HcApproval;
    public const string HcApprovalDirectory = RoleNames.HcApprovalDirectory;
    public const string HcFull = RoleNames.HcFull;

    private static readonly string[] News = ["news.read", "news.write", "news.publish"];
    private static readonly string[] Approval = [PermissionCodes.ApprovalRead, PermissionCodes.ApprovalManage];

    public static readonly IReadOnlyDictionary<string, string[]> Grants = new Dictionary<string, string[]>
    {
        [HrNews] = News,
        [HcApproval] = Approval,
        [HcApprovalDirectory] = [.. Approval, PermissionCodes.DirectoryManage],
        [HcFull] = [.. Approval, PermissionCodes.DirectoryManage, .. News],
    };

    public static string Label(string role) => RoleNames.Label(role);

    /// AppSettings key holding the preset grants already applied once.
    public const string AppliedKey = "rbac.presets.applied";

    public static Task EnsureAsync(IPopDbContext db, CancellationToken ct) => EnsureAsync(db, Grants, ct);

    internal static async Task EnsureAsync(IPopDbContext db, IReadOnlyDictionary<string, string[]> grants, CancellationToken ct)
    {
        var perms = await db.Permissions.ToDictionaryAsync(p => p.Code, p => p.Id, ct);
        var row = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == AppliedKey, ct);
        var applied = row is null ? [] : JsonSerializer.Deserialize<HashSet<string>>(row.ValueJson) ?? [];
        // First run after this change on an existing install: the old seeder re-added every preset grant on every
        // sync, so a preset grant missing now was revoked by an admin since. Record those as applied, don't re-add.
        var baseline = row is null;

        foreach (var (name, codes) in grants)
        {
            var role = await db.Roles.FirstOrDefaultAsync(r => r.Name == name, ct);
            var created = role is null;
            if (role is null)
            {
                role = new Role { Id = Guid.NewGuid(), Name = name };
                db.Roles.Add(role);
                await db.SaveChangesAsync(ct);
            }
            var has = await db.RolePermissions.Where(rp => rp.RoleId == role.Id && rp.DepartmentCode == "")
                .Select(rp => rp.PermissionId).ToListAsync(ct);
            foreach (var code in codes)
            {
                // A code with no Permission row yet is not marked, so it is granted once it exists.
                if (!perms.TryGetValue(code, out var pid) || !applied.Add(Marker(name, code))) continue;
                if (!has.Contains(pid) && (created || !baseline))
                    db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = pid });
            }
        }

        var json = JsonSerializer.Serialize(applied.Order(StringComparer.Ordinal));
        if (row is null)
            db.AppSettings.Add(new AppSetting { Key = AppliedKey, ValueJson = json, UpdatedAt = DateTime.UtcNow, UpdatedByNik = "system" });
        else if (row.ValueJson != json)
        {
            row.ValueJson = json;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    internal static string Marker(string role, string code) => $"{role}|{code}";
}
