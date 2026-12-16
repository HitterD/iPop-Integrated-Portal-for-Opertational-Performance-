using IPop.Core.Entities;
using IPop.Infrastructure.Rbac;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Permission presets: ready-made roles for HR (news) and HC (approval / directory).
public class RolePresetsTests
{
    private static void SeedPermissions(TestDb t)
    {
        foreach (var c in new[] { "news.read", "news.write", "news.publish", "approval.read", "approval.manage", "directory.manage", "chat.admin" })
            t.Db.Permissions.Add(new Permission { Id = Guid.NewGuid(), Code = c, Description = c });
        t.Db.SaveChanges();
    }

    private static HashSet<string> Grants(IPop.Infrastructure.Persistence.IPopDbContext db, string role) =>
        db.RolePermissions.Where(rp => rp.Role.Name == role).Select(rp => rp.Permission.Code).ToHashSet();

    [Fact]
    public async Task Ensure_CreatesPresetsWithExactGrants()
    {
        using var t = new TestDb(); SeedPermissions(t);
        await RolePresets.EnsureAsync(t.Db, default);
        var db = t.Verify();
        Assert.Equal(new HashSet<string> { "news.read", "news.write", "news.publish" }, Grants(db, RolePresets.HrNews));
        Assert.Equal(new HashSet<string> { "approval.read", "approval.manage" }, Grants(db, RolePresets.HcApproval));
        Assert.Equal(new HashSet<string> { "approval.read", "approval.manage", "directory.manage" }, Grants(db, RolePresets.HcApprovalDirectory));
        Assert.Equal(new HashSet<string> { "approval.read", "approval.manage", "directory.manage", "news.read", "news.write", "news.publish" },
            Grants(db, RolePresets.HcFull));
        Assert.Equal("HC – Lengkap", RolePresets.HcFull);
    }

    [Fact]
    public async Task Ensure_KeepsExistingHrRoleAndMembers()
    {
        using var t = new TestDb(); SeedPermissions(t);
        var hr = new Role { Id = Guid.NewGuid(), Name = "HR" };
        t.Db.Roles.Add(hr);
        var u = t.AddUser("E1");
        t.Db.UserRoles.Add(new UserRole { UserId = u.Id, RoleId = hr.Id });
        t.Db.SaveChanges();

        await RolePresets.EnsureAsync(t.Db, default);

        var db = t.Verify();
        Assert.Single(db.Roles.Where(r => r.Name == "HR"));
        Assert.True(db.UserRoles.Any(ur => ur.UserId == u.Id && ur.RoleId == hr.Id));
        Assert.Equal("HR – News", RolePresets.Label("HR"));
    }

    [Fact]
    public async Task Ensure_IsIdempotentAndKeepsExtraGrants()
    {
        using var t = new TestDb(); SeedPermissions(t);
        await RolePresets.EnsureAsync(t.Db, default);
        var role = t.Db.Roles.Single(r => r.Name == RolePresets.HcApproval);
        t.Db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = t.Db.Permissions.Single(p => p.Code == "chat.admin").Id });
        t.Db.SaveChanges();

        await RolePresets.EnsureAsync(t.Db, default);
        await RolePresets.EnsureAsync(t.Db, default);

        var db = t.Verify();
        Assert.Equal(4, db.Roles.Count());
        Assert.Contains("chat.admin", Grants(db, RolePresets.HcApproval));
        Assert.Equal(3, Grants(db, RolePresets.HcApproval).Count);
    }

    private static void Revoke(TestDb t, string role, string code)
    {
        using var db = t.Verify();
        db.RolePermissions.Remove(db.RolePermissions.Single(rp => rp.Role.Name == role && rp.Permission.Code == code));
        db.SaveChanges();
    }

    [Fact]
    public async Task Ensure_DoesNotReAddAPresetGrantAnAdminRevoked()
    {
        using var t = new TestDb(); SeedPermissions(t);
        await RolePresets.EnsureAsync(t.Db, default);
        Revoke(t, RolePresets.HcApproval, "approval.manage");

        await RolePresets.EnsureAsync(t.Verify(), default);   // the next sync
        await RolePresets.EnsureAsync(t.Verify(), default);   // and the one after

        var grants = Grants(t.Verify(), RolePresets.HcApproval);
        Assert.DoesNotContain("approval.manage", grants);
        Assert.Contains("approval.read", grants);
    }

    [Fact]
    public async Task Ensure_FirstRunOnAnExistingInstall_RecordsWithoutReAddingRevokedGrants()
    {
        // An install seeded by the old every-sync seeder: the role exists, an admin has since revoked one grant,
        // and nothing has been recorded yet.
        using var t = new TestDb(); SeedPermissions(t);
        var role = new Role { Id = Guid.NewGuid(), Name = RolePresets.HcApproval };
        t.Db.Roles.Add(role);
        t.Db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = t.Db.Permissions.Single(p => p.Code == "approval.read").Id });
        t.Db.SaveChanges();

        await RolePresets.EnsureAsync(t.Db, default);
        await RolePresets.EnsureAsync(t.Verify(), default);

        var db = t.Verify();
        Assert.Equal(new HashSet<string> { "approval.read" }, Grants(db, RolePresets.HcApproval));
        var applied = System.Text.Json.JsonSerializer.Deserialize<string[]>(db.AppSettings.Single(s => s.Key == RolePresets.AppliedKey).ValueJson)!;
        Assert.Contains(RolePresets.Marker(RolePresets.HcApproval, "approval.manage"), applied);
        // Roles that did not exist yet are created with their full preset.
        Assert.Equal(new HashSet<string> { "news.read", "news.write", "news.publish" }, Grants(db, RolePresets.HrNews));
    }

    [Fact]
    public async Task Ensure_GrantsACodeAddedToAPresetLaterExactlyOnce()
    {
        using var t = new TestDb(); SeedPermissions(t);
        await RolePresets.EnsureAsync(t.Db, new Dictionary<string, string[]> { ["Preset X"] = ["news.read"] }, default);

        // A later release adds news.write to the preset: granted on the next sync ...
        var v2 = new Dictionary<string, string[]> { ["Preset X"] = ["news.read", "news.write"] };
        await RolePresets.EnsureAsync(t.Verify(), v2, default);
        Assert.Contains("news.write", Grants(t.Verify(), "Preset X"));

        // ... and once an admin revokes it, it stays revoked.
        Revoke(t, "Preset X", "news.write");
        await RolePresets.EnsureAsync(t.Verify(), v2, default);
        Assert.Equal(new HashSet<string> { "news.read" }, Grants(t.Verify(), "Preset X"));
    }

    [Fact]
    public async Task AllowedCodes_UnionsRolesAndOverrides()
    {
        using var t = new TestDb(); SeedPermissions(t);
        await RolePresets.EnsureAsync(t.Db, default);
        var u = t.AddUser("E1");
        t.Db.UserRoles.Add(new UserRole { UserId = u.Id, RoleId = t.Db.Roles.Single(r => r.Name == RolePresets.HcApproval).Id });
        t.Db.UserPermissionOverrides.Add(new UserPermissionOverride { UserId = u.Id,
            PermissionId = t.Db.Permissions.Single(p => p.Code == "chat.admin").Id, Effect = PermissionEffect.Allow, DepartmentCode = "" });
        t.Db.UserPermissionOverrides.Add(new UserPermissionOverride { UserId = u.Id,
            PermissionId = t.Db.Permissions.Single(p => p.Code == "approval.manage").Id, Effect = PermissionEffect.Deny, DepartmentCode = "" });
        t.Db.SaveChanges();

        var codes = await new PermissionEvaluator(t.Verify()).AllowedCodesAsync(u.Id, default);

        Assert.Contains("approval.read", codes);
        Assert.Contains("chat.admin", codes);
        Assert.DoesNotContain("approval.manage", codes);
        Assert.DoesNotContain("directory.manage", codes);
    }

    [Fact]
    public async Task PresetRole_KeepsEveryoneEmployeeBaseline()
    {
        using var t = new TestDb(); SeedPermissions(t);
        var chat = new Permission { Id = Guid.NewGuid(), Code = "chat.send", Description = "chat.send" };
        var emp = new Role { Id = Guid.NewGuid(), Name = "Employee" };
        t.Db.Permissions.Add(chat); t.Db.Roles.Add(emp);
        t.Db.RolePermissions.Add(new RolePermission { RoleId = emp.Id, PermissionId = chat.Id });
        t.Db.SaveChanges();
        await RolePresets.EnsureAsync(t.Db, default);
        var u = t.AddUser("E1");
        t.Db.UserRoles.Add(new UserRole { UserId = u.Id, RoleId = t.Db.Roles.Single(r => r.Name == RolePresets.HcApproval).Id });
        t.Db.SaveChanges();

        var eval = new PermissionEvaluator(t.Verify());
        Assert.True(await eval.IsAllowedAsync(u.Id, "chat.send", null));
        Assert.True(await eval.IsAllowedAsync(u.Id, "approval.manage", null));
        var codes = await eval.AllowedCodesAsync(u.Id, default);
        Assert.Contains("chat.send", codes);
        Assert.Contains("approval.read", codes);
        Assert.DoesNotContain("directory.manage", codes);
    }
}
