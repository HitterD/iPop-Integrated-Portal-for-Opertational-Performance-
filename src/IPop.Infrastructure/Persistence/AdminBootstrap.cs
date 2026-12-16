using IPop.Application.Auth;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Persistence;

/// Creates the break-glass `ipopadmin` account on an empty install, and does nothing else.
///
/// - The password comes from config `Bootstrap:AdminPassword` (env `Bootstrap__AdminPassword`, Secret
///   `ipop-admin-bootstrap` on k3s). There is no built-in default: without it the account is not created.
/// - The bootstrap password must be at least <see cref="MinPasswordLength"/> characters; a shorter one is
///   refused with a warning and the account is not created.
/// - The account is created with MustChangePassword, so the bootstrap value only works once.
/// - An existing account is never modified: not its password, active flag, lockout or roles. Rotating,
///   unlocking or re-enabling it is an admin action in /admin, never a side effect of a deploy.
public static class AdminBootstrap
{
    public const string AdminNik = "ipopadmin";
    public const string PasswordConfigKey = "Bootstrap:AdminPassword";

    public const int MinPasswordLength = 16;

    public enum Result { AlreadyExists, Created, SkippedNoPassword, SkippedTooShort }

    public static async Task<Result> EnsureAsync(IPopDbContext db, IPasswordHasher hasher, string? password,
        ILogger logger, CancellationToken ct = default)
    {
        if (await db.Users.AnyAsync(u => u.Nik == AdminNik, ct)) return Result.AlreadyExists;

        if (string.IsNullOrWhiteSpace(password))
        {
            logger.LogWarning("Admin account '{Nik}' does not exist and {Key} is not set; it was not created.",
                AdminNik, PasswordConfigKey);
            return Result.SkippedNoPassword;
        }
        if (password.Length < MinPasswordLength)
        {
            // Never log the value or its length: only that it is too short.
            logger.LogWarning("Admin account '{Nik}' was not created: {Key} is shorter than {Min} characters.",
                AdminNik, PasswordConfigKey, MinPasswordLength);
            return Result.SkippedTooShort;
        }

        var adminRole = await db.Roles.SingleAsync(r => r.Name == "Admin", ct);
        var now = DateTime.UtcNow;
        var user = new User
        {
            Id = Guid.NewGuid(),
            Nik = AdminNik,
            Name = "IPop Administrator",
            Email = "ipopadmin@local",
            PasswordHash = hasher.Hash(password),
            MustChangePassword = true,
            IsManuallyEdited = true,   // never let an HRIS sync touch this account
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = adminRole.Id });
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Admin account '{Nik}' created from {Key}; it must change its password at first sign-in.",
            AdminNik, PasswordConfigKey);
        return Result.Created;
    }
}
