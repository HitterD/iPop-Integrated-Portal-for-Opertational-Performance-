using IPop.Application.Auth;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Auth;

/// Implements spec §3: local auth, null-hash default-password mechanism,
/// 5-attempt lockout, refresh rotation, global invalidation on password change.
public class AuthWorkflow(IPopDbContext db, IPasswordHasher hasher, ITokenService tokens, HashGate? hashGate = null,
    ClientLoginAttempts? clientAttempts = null, ILogger<AuthWorkflow>? log = null) : IAuthWorkflow
{
    private readonly HashGate gate = hashGate ?? HashGate.Shared;
    private readonly ClientLoginAttempts appAttempts = clientAttempts ?? ClientLoginAttempts.Shared;
    internal static readonly AuthError Busy = new("busy", "Many people are signing in right now. Please try again in a moment.");

    private const string DefaultPassword = "1234";
    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(15);
    /// Wrong passwords further apart than this start a new count (the lock still needs 5 in a row).
    internal static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    // Sliding: every refresh issues a fresh 90 days, so a PC used weekly never signs out.
    private static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(90);
    /// A token rotated this recently may be presented again while its session is alive (see RefreshAsync).
    internal static readonly TimeSpan RotationGrace = TimeSpan.FromSeconds(30);

    public Task<(LoginResponse?, AuthError?, int)> LoginAsync(LoginRequest req, string? ip, CancellationToken ct)
        => LoginCoreAsync(req, null, ip, ct);

    /// NIK + iPop password typed into a registered app (/connect/token). Its wrong passwords count per (app, account)
    /// in ClientLoginAttempts and never lock the account itself; an account lock still refuses the app.
    public Task<(LoginResponse?, AuthError?, int)> PasswordGrantAsync(LoginRequest req, string clientId, string? ip, CancellationToken ct)
        => LoginCoreAsync(req with { DeviceFingerprint = "oidc:" + clientId }, clientId, ip, ct);

    private async Task<(LoginResponse?, AuthError?, int)> LoginCoreAsync(LoginRequest req, string? app, string? ip, CancellationToken ct)
    {
        // An app that sent too many wrong passwords for this employee ID is refused first, before anything about the
        // account (exists, locked, deactivated) or the password is looked at: the right password gets no token either.
        if (app is not null && appAttempts.IsBlocked(app, req.Nik))
            return (null, AppLockedError, 423);

        var user = await db.Users.FirstOrDefaultAsync(u => u.Nik == req.Nik, ct);

        if (user is not null && user.LockedUntil > DateTime.UtcNow)
            return (null, LockedError(user.LockedUntil.Value), 423);
        if (user is null)
            return app is null ? (null, new AuthError("invalid_credentials", "Incorrect ID or password."), 401) : AppFailure(app, req.Nik);

        // Null hash → only the default password is accepted (spec §3.3).
        bool ok;
        if (user.PasswordHash is null) ok = req.Password == DefaultPassword;
        else
        {
            var hash = user.PasswordHash;
            var (ran, verified) = await gate.RunAsync(() => hasher.Verify(req.Password, hash), ct);
            if (!ran) return (null, Busy, 503);   // not a failed attempt: no lockout count
            ok = verified;
        }

        // A deactivated account is only named as such to someone who knows its password; anyone else gets the
        // generic answer, and no attempt is counted. "Incorrect password" for the right password made people
        // (and admins) reset passwords that were never the problem.
        if (!user.IsActive)
            return ok ? (null, new AuthError("deactivated", "This account is not active. Contact ICT to reactivate it."), 403)
                 : app is null ? (null, new AuthError("invalid_credentials", "Incorrect ID or password."), 401)
                 : AppFailure(app, req.Nik);

        if (!ok && app is not null)
        {
            await Audit(user.Nik, "auth.login_failed", "User", user.Nik, ip, ct, ClientDetail(req.DeviceFingerprint, null));
            return AppFailure(app, req.Nik);
        }
        if (app is not null) appAttempts.RecordSuccess(app, req.Nik);

        if (!ok)
        {
            // Atomic in SQL: parallel wrong guesses each count (a read-modify-write lost increments, so
            // guessing in parallel never reached the lockout). The row the lockout writes is then re-read.
            // Sliding window: a failure only adds to the previous ones if they are recent, so a typo today and
            // four from last month are one failure, not a lockout.
            var userId = user.Id;
            var now = DateTime.UtcNow;
            var windowStart = now - FailureWindow;
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
                .SetProperty(u => u.FailedLoginCount, u => u.LastFailedLoginAt != null && u.LastFailedLoginAt > windowStart ? u.FailedLoginCount + 1 : 1)
                .SetProperty(u => u.LastFailedLoginAt, now), ct);
            var failures = await db.Users.Where(u => u.Id == userId).Select(u => u.FailedLoginCount).SingleAsync(ct);
            await Audit(user.Nik, "auth.login_failed", "User", user.Nik, ip, ct, ClientDetail(req.DeviceFingerprint, failures));
            if (failures >= MaxFailedAttempts)
            {
                var lockUntil = now.Add(LockDuration);
                await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.LockedUntil, lockUntil)
                    .SetProperty(u => u.FailedLoginCount, 0), ct);
                await Audit(user.Nik, "auth.locked", "User", user.Nik, ip, ct, ClientDetail(req.DeviceFingerprint, failures));
                return (null, new AuthError("locked",
                    $"This account is temporarily locked after {MaxFailedAttempts} wrong passwords. Try again in {(int)LockDuration.TotalMinutes} minutes."), 423);
            }
            var left = MaxFailedAttempts - failures;
            return (null, new AuthError("invalid_credentials",
                $"Incorrect ID or password. {left} attempt{(left == 1 ? "" : "s")} left."), 401);
        }

        // Straight to the row: the loaded counter may be stale after parallel failures, and EF would skip a
        // "0 -> 0" change it thinks is a no-op.
        var okId = user.Id;
        await db.Users.Where(u => u.Id == okId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.FailedLoginCount, 0)
            .SetProperty(u => u.LastFailedLoginAt, (DateTime?)null)
            .SetProperty(u => u.LockedUntil, (DateTime?)null), ct);
        user.FailedLoginCount = 0;
        user.LockedUntil = null;

        return (await OpenSessionAsync(user, req.DeviceFingerprint, ip, "auth.login", ct, untilTabCloses: req.KeepSignedIn == false), null, 200);
    }

    public async Task<LoginResponse?> IssueSessionAsync(Guid userId, string? deviceFingerprint, string? ip, string auditAction, CancellationToken ct)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || !user.IsActive || user.LockedUntil > DateTime.UtcNow) return null;
        return await OpenSessionAsync(user, deviceFingerprint, ip, auditAction, ct);
    }

    private async Task<LoginResponse> OpenSessionAsync(User user, string? deviceFingerprint, string? ip, string auditAction, CancellationToken ct, bool untilTabCloses = false)
    {
        var roles = await db.UserRoles.Where(ur => ur.UserId == user.Id)
            .Select(ur => ur.Role.Name).ToListAsync(ct);
        var family = Guid.NewGuid();
        var access = tokens.CreateAccessToken(user.Id, user.Nik, roles, out var exp, family);
        var refresh = tokens.CreateRefreshToken();
        db.AuthSessions.Add(new AuthSession
        {
            UserId = user.Id,
            FamilyId = family,
            RefreshTokenHash = tokens.HashRefreshToken(refresh),
            DeviceFingerprint = deviceFingerprint,
            UntilTabCloses = untilTabCloses,
            IpAddress = ip,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.Add(RefreshLifetime),
        });
        await db.SaveChangesAsync(ct);
        await Audit(user.Nik, auditAction, "User", user.Nik, ip, ct);

        return new LoginResponse(access, refresh, exp, user.MustChangePassword);
    }

    public async Task<(AuthError?, int)> ChangePasswordAsync(string nik, ChangePasswordRequest req, string? ip, CancellationToken ct)
    {
        var fields = ValidatePolicy(req.NewPassword, req.ConfirmPassword);
        if (fields.Count > 0)
            return (new AuthError("policy", "Password does not meet the requirements.", fields), 400);

        var user = await db.Users.FirstOrDefaultAsync(u => u.Nik == nik, ct);
        if (user is null || !user.IsActive)
            return (new AuthError("invalid", "Account not found or deactivated."), 401);

        // Voluntary change: a stolen, still-open session must not be enough to take the account over.
        if (!user.MustChangePassword)
        {
            var current = req.CurrentPassword ?? "";
            // Argon2 throws on an empty password, so a blank field is rejected before hashing.
            var ok = false;
            if (current.Length > 0)
            {
                if (user.PasswordHash is null) ok = current == DefaultPassword;
                else
                {
                    var hash = user.PasswordHash;
                    var (ran, verified) = await gate.RunAsync(() => hasher.Verify(current, hash), ct);
                    if (!ran) return (Busy, 503);
                    ok = verified;
                }
            }
            if (!ok)
                return (new AuthError("policy", "Current password is incorrect.",
                    new() { ["currentPassword"] = ["Current password is incorrect."] }), 400);
        }

        var newPassword = req.NewPassword;
        var (hashed, newHash) = await gate.RunAsync(() => hasher.Hash(newPassword), ct);
        if (!hashed) return (Busy, 503);
        user.PasswordHash = newHash;
        user.MustChangePassword = false;

        // Global session invalidation (spec §3.6).
        var now = DateTime.UtcNow;
        await db.AuthSessions
            .Where(s => s.UserId == user.Id && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);

        await db.SaveChangesAsync(ct);
        await Audit(user.Nik, "auth.password_changed", "User", user.Nik, ip, ct);
        return (null, 200);
    }

    public async Task<(RefreshResponse?, AuthError?, int)> RefreshAsync(RefreshRequest req, string? ip, CancellationToken ct)
    {
        var hash = tokens.HashRefreshToken(req.RefreshToken);
        var session = await db.AuthSessions.Include(s => s.User)
            .FirstOrDefaultAsync(s => s.RefreshTokenHash == hash, ct);

        // Spec §3.2: invalid/revoked → 401; valid token but deactivated user → revoke + 401.
        var now = DateTime.UtcNow;
        if (session is null || session.ExpiresAt < now
            || (session.RevokedAt is { } revokedAt && !await RotatedMomentsAgoAsync(session, revokedAt, now, ct)))
            return (null, new AuthError("invalid_session", "Session expired. Please sign in again."), 401);
        if (!session.User.IsActive)
        {
            session.RevokedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return (null, new AuthError("deactivated", "Account deactivated."), 401);
        }

        // Rotate: revoke current, issue new. Reuse of an old token gets 401, except within RotationGrace while
        // the session lives on (RotatedMomentsAgoAsync): then the caller gets its own successor in the family.
        session.RevokedAt ??= now;
        var roles = await db.UserRoles.Where(ur => ur.UserId == session.UserId)
            .Select(ur => ur.Role.Name).ToListAsync(ct);
        // Pre-family rows start a family on their first rotation.
        var family = session.FamilyId ?? Guid.NewGuid();
        var access = tokens.CreateAccessToken(session.User.Id, session.User.Nik, roles, out var exp, family);
        var refresh = tokens.CreateRefreshToken();
        db.AuthSessions.Add(new AuthSession
        {
            UserId = session.UserId,
            FamilyId = family,
            RefreshTokenHash = tokens.HashRefreshToken(refresh),
            DeviceFingerprint = session.DeviceFingerprint,
            UntilTabCloses = req.KeepSignedIn is { } keep ? !keep : session.UntilTabCloses,
            IpAddress = ip ?? session.IpAddress,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.Add(RefreshLifetime),
        });
        await db.SaveChangesAsync(ct);

        return (new RefreshResponse(access, refresh, exp, session.User.MustChangePassword), null, 200);
    }

    /// The token was spent by a rotation seconds ago and its successor is still live: the answer to that refresh
    /// was lost (proxy 502 or a restart after the commit, Wi-Fi dropping) or a second tab holds the same token.
    /// Logout, password change, reset, lock and "sign out this device" revoke the successor too, so they still
    /// end the session; a replay after the window is refused as before.
    private async Task<bool> RotatedMomentsAgoAsync(AuthSession spent, DateTime revokedAt, DateTime now, CancellationToken ct)
    {
        if (spent.FamilyId is not { } family || now - revokedAt > RotationGrace) return false;
        var from = revokedAt.AddSeconds(-2);
        return await db.AuthSessions.AnyAsync(s => s.FamilyId == family && s.UserId == spent.UserId
            && s.RevokedAt == null && s.ExpiresAt > now && s.CreatedAt >= from, ct);
    }

    public async Task LogoutAsync(LogoutRequest req, CancellationToken ct)
    {
        var hash = tokens.HashRefreshToken(req.RefreshToken);
        var session = await db.AuthSessions.FirstOrDefaultAsync(s => s.RefreshTokenHash == hash, ct);
        if (session is not null)
        {
            // NAS credentials deliberately survive logout: wiping them made every sign-in start
            // with four Files re-logins. They go away on Disconnect or when the NAS rejects them.
            await db.AuthSessions
                .Where(s => s.RefreshTokenHash == hash && s.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTime.UtcNow), ct);
        }
    }

    internal static Dictionary<string, string[]> ValidatePolicy(string pw, string confirm)
    {
        var fields = new Dictionary<string, string[]>();
        var errors = new List<string>();
        if (pw.Length < 8) errors.Add("At least 8 characters.");
        if (!pw.Any(char.IsUpper) || !pw.Any(char.IsDigit)) errors.Add("One uppercase letter and one number.");
        if (pw == DefaultPassword) errors.Add("Must differ from the default password.");
        if (errors.Count > 0) fields["newPassword"] = [.. errors];
        if (pw != confirm) fields["confirmPassword"] = ["Both fields must match."];
        return fields;
    }

    /// Its own code: "locked" means the account itself is locked, this only blocks one app for one employee ID.
    internal static readonly AuthError AppLockedError = new("app_locked",
        $"Too many wrong passwords from this app. Try again in {ClientLoginAttempts.WindowMinutes} minutes, or use Sign in with iPop.");

    /// A wrong password (or unknown / deactivated ID) from an app: counted per (app, employee ID as sent), never on the
    /// account. The attempt that reaches the limit already answers with the block.
    private (LoginResponse?, AuthError?, int) AppFailure(string app, string nik)
    {
        appAttempts.RecordFailure(app, nik);
        if (!appAttempts.IsBlocked(app, nik))
            return (null, new AuthError("invalid_credentials", "Incorrect ID or password."), 401);
        // Once per block (the failure that reaches the limit; later attempts are refused before counting), so ops can
        // see guessing through an app. Never the full employee ID: a masked prefix and its length.
        log?.LogWarning(
                "Password grant blocked for app {App}: {Failures} wrong passwords for employee ID {NikMasked} (length {NikLength}) in {Minutes} minutes",
                app, ClientLoginAttempts.MaxFailures, MaskNik(nik), nik.Length, ClientLoginAttempts.WindowMinutes);
        return (null, AppLockedError, 423);
    }

    /// Two leading characters (letters/digits only, so nothing can forge a log line) and stars; the length is logged apart.
    internal static string MaskNik(string nik) => nik.Length <= 3 ? new string('*', nik.Length)
        : string.Concat(nik[..2].Select(c => char.IsAsciiLetterOrDigit(c) ? c : '?')) + new string('*', Math.Min(nik.Length - 2, 8));

    /// Admin lock (far future) vs the wrong-password lock: only the latter has a "try again in".
    private static AuthError LockedError(DateTime lockedUntil)
    {
        var left = lockedUntil - DateTime.UtcNow;
        if (left > TimeSpan.FromDays(1))
            return new AuthError("locked", "This account is locked. Contact ICT to unlock it.");
        var mins = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
        return new AuthError("locked",
            $"This account is temporarily locked after too many wrong passwords. Try again in {mins} minute{(mins == 1 ? "" : "s")}.");
    }

    /// Which client sent the attempt (browser fingerprint, "notifier:PC", "oidc:app"), never the password.
    private static string ClientDetail(string? fingerprint, int? failures) => System.Text.Json.JsonSerializer.Serialize(new
    {
        client = fingerprint is { Length: > 120 } f ? f[..120] : fingerprint,
        failures,
    });

    private async Task Audit(string? actor, string action, string entity, string? entityId, string? ip, CancellationToken ct, string? detail = null)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorNik = actor, Action = action, Entity = entity, EntityId = entityId,
            IpAddress = ip, CreatedAt = DateTime.UtcNow, DetailJson = detail,
        });
        await db.SaveChangesAsync(ct);
    }
}
