using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Persistence;

/// Development-only demo data: one default-password user for exercising /api/auth/login on an
/// empty database before an HRIS sync exists. Roles and permissions live in ReferenceSeed, the
/// admin account in AdminBootstrap; this never touches an existing user.
public static class DevSeed
{
    public static async Task EnsureSeededAsync(IPopDbContext db, bool isDevelopment, CancellationToken ct = default)
    {
        // Hard guard on top of the caller's check: demo data must never reach a real database.
        if (!isDevelopment) throw new InvalidOperationException("DevSeed runs only in Development.");

        // Only on a database with no users at all (as before: a bootstrapped ipopadmin counts).
        if (await db.Users.AnyAsync(ct)) return;

        var dept = new Department { Id = Guid.NewGuid(), Code = "IT-INFRA", Name = "Infrastructure" };
        db.Departments.Add(dept);
        db.Users.Add(new User
        {
            Id = Guid.NewGuid(),
            Nik = "20140312",
            Name = "Bagas Arif",
            Email = "bagas.arif@company.com",
            Position = "Infrastructure Engineer",
            DepartmentId = dept.Id,
            PasswordHash = null,               // spec §3.3 — null + MustChangePassword = default-password flow
            MustChangePassword = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct);
    }
}
