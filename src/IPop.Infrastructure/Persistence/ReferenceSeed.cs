using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Persistence;

/// Reference data every environment needs (prod included): the Admin/Employee roles, the
/// permission codes, the permission presets and the pentest V-01 role repair. Add-only: it never
/// touches a user, a password or a user's roles, so the migrate Job can run it on every sync.
public static class ReferenceSeed
{
    public static async Task EnsureAsync(IPopDbContext db, CancellationToken ct = default)
    {
        // Admin + Employee always exist. New synced users land role-less → portal Employee
        // baseline is implicit (no claim needed for non-admin routes).
        var admin = await db.Roles.FirstOrDefaultAsync(r => r.Name == "Admin", ct);
        if (admin is null)
        {
            admin = new Role { Id = Guid.NewGuid(), Name = "Admin" };
            db.Roles.Add(admin);
            db.Roles.Add(new Role { Id = Guid.NewGuid(), Name = "Employee" });
            await db.SaveChangesAsync(ct);
        }

        // Pentest V-01 repair: no role may sit under Admin (Employee → Admin made every user an
        // admin). The evaluator already ignores such a link; clear it so the data says the same.
        var underAdmin = await db.Roles.Where(r => r.ParentRoleId == admin.Id).ToListAsync(ct);
        foreach (var r in underAdmin) r.ParentRoleId = null;
        // One-off: every employee creates and runs projects (deleting stays owner-only in
        // ProjectService), which until now only arrived through that link. Granted once, so an
        // admin can still take it away in /admin later.
        if (underAdmin.FirstOrDefault(r => r.Name == "Employee") is { } employeeRole)
        {
            var grant = await db.Permissions.Where(p => p.Code == "projects.write" || p.Code == "projects.admin")
                .Select(p => p.Id).ToListAsync(ct);
            var has = await db.RolePermissions.Where(rp => rp.RoleId == employeeRole.Id).Select(rp => rp.PermissionId).ToListAsync(ct);
            foreach (var pid in grant.Except(has))
                db.RolePermissions.Add(new RolePermission { RoleId = employeeRole.Id, PermissionId = pid });
        }
        if (underAdmin.Count > 0) await db.SaveChangesAsync(ct);

        var permissionCodes = new (string Code, string Description)[]
        {
            ("directory.read", "View the employee directory"),
            ("files.read", "Browse and access files on the NAS"),
            ("chat.read", "View chat conversations and message history"),
            ("chat.send", "Send messages, reactions, and attachments in chat"),
            ("chat.admin", "Manage group settings, pin messages, send emergency broadcasts"),
            ("calls.use", "Start, accept, and manage calls"),
            ("mail.read", "View and read internal mail"),
            ("mail.send", "Compose and send internal mail"),
            ("news.read", "Browse and read corporate news, announcements, and memos"),
            ("news.write", "Create and edit news/announcement/memo posts"),
            ("news.approve", "Approve or reject news submissions and publish/unpublish"),
            ("news.publish", "Publish, unpublish, and pin corporate news/announcements/memos"),
            ("projects.read", "Browse and view projects and tasks"),
            ("projects.write", "Create and update projects and tasks"),
            ("projects.admin", "Administer and delete projects"),
            ("notes.read", "Open notes pages shared with you and your own"),
            ("notes.write", "Create, edit, and share notes pages"),
            ("notes.admin", "Remove whiteboard templates anyone shared with the team"),
            ("tickets.read", "See your own ICT tickets from iDesk"),
            ("tickets.create", "File ICT tickets into iDesk"),
            ("hub.use", "Start and join confidential topics with other departments in The Hub"),
            ("admin.users", "Manage user accounts"),
            ("admin.organization", "Manage departments and sites"),
            ("admin.audit", "View audit records"),
            ("admin.sessions", "Manage active sessions"),
            ("admin.rbac", "Manage roles and permissions"),
            ("approval.read", "See everyone's approver chain"),
            ("approval.manage", "Edit, import and export approver chains"),
            ("directory.manage", "Edit the Directory tree and who sits where"),
        };
        var permissions = await db.Permissions.ToListAsync(ct);
        foreach (var (code, description) in permissionCodes.Where(x => permissions.All(p => p.Code != x.Code)))
        {
            var permission = new Permission { Id = Guid.NewGuid(), Code = code, Description = description };
            db.Permissions.Add(permission);
            if (code is "directory.read" or "files.read" or "chat.read" or "chat.send" or "calls.use" or "mail.read" or "mail.send" or "news.read" or "news.write" or "projects.read" or "projects.write" or "projects.admin" or "notes.read" or "notes.write" or "tickets.read" or "tickets.create" or "hub.use")
                db.RolePermissions.Add(new RolePermission { RoleId = (await db.Roles.SingleAsync(r => r.Name == "Employee", ct)).Id, PermissionId = permission.Id });
            db.RolePermissions.Add(new RolePermission { RoleId = admin.Id, PermissionId = permission.Id });
        }
        await db.SaveChangesAsync(ct);

        // Permission presets: HR (News) and the HC roles for approvers / Directory. Idempotent, add-only.
        await IPop.Infrastructure.Rbac.RolePresets.EnsureAsync(db, ct);
    }
}
