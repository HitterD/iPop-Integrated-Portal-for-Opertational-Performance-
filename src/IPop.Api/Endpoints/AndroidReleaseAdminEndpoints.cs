using IPop.Api.AppReleases;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

public sealed record AndroidPilotRow(string Nik, string? Name, string? Department, string? AddedBy, DateTime AddedAt);
public sealed record AndroidPilotRequest(string? Nik);
public sealed record AndroidManifestSummary(int VersionCode, string? VersionName, long SizeBytes, bool Mandatory, int MinSupported,
    string? SignedAt, string? ExpiresAt, bool ApkPresent);
public sealed record AndroidVersionCount(string AppVersion, int Devices);
public sealed record AndroidDeviceSpread(int Total, int WindowDays, IReadOnlyList<AndroidVersionCount> Versions);
public sealed record AndroidReleaseStatus(bool ReleaseFileFound, AndroidManifestSummary? Stable, AndroidManifestSummary? Pilot,
    IReadOnlyList<AndroidPilotRow> Pilots, AndroidDeviceSpread Devices);

/// Admin only (same "AdminOnly" policy as the other /api/admin endpoints; the Notifier admin is not touched):
///   GET    /api/admin/app-releases/android          : release.json versions, pilots, installed-version spread
///   GET    /api/admin/app-releases/android/pilots   : pilot list
///   POST   /api/admin/app-releases/android/pilots   : { nik } add (the NIK must exist in Users); idempotent
///   DELETE /api/admin/app-releases/android/pilots/{nik}
public static class AndroidReleaseAdminEndpoints
{
    public const int SpreadWindowDays = 30;

    public static IEndpointRouteBuilder MapAndroidReleaseAdmin(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/app-releases/android").RequireAuthorization("AdminOnly");

        g.MapGet("", async (IConfiguration cfg, IPopDbContext db, CancellationToken ct) =>
            Results.Ok(await StatusAsync(db, AndroidReleaseState.PathOf(cfg), DateTime.UtcNow, ct)));

        g.MapGet("/pilots", async (IPopDbContext db, CancellationToken ct) => Results.Ok(await PilotsAsync(db, ct)));

        g.MapPost("/pilots", async (AndroidPilotRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var (status, row) = await AddPilotAsync(db, req.Nik, http.User.FindFirst("nik")?.Value, DateTime.UtcNow, ct);
            return status switch
            {
                400 => Results.BadRequest(new { message = "Enter a valid ID." }),
                404 => Results.NotFound(new { message = "There is no person with that ID." }),
                _ => Results.Json(row, statusCode: status),
            };
        });

        g.MapDelete("/pilots/{nik}", async (string nik, HttpContext http, IPopDbContext db, CancellationToken ct) =>
            await RemovePilotAsync(db, nik, http.User.FindFirst("nik")?.Value, DateTime.UtcNow, ct)
                ? Results.NoContent() : Results.NotFound());

        return app;
    }

    internal static async Task<IReadOnlyList<AndroidPilotRow>> PilotsAsync(IPopDbContext db, CancellationToken ct)
    {
        var pilots = await db.AppReleasePilots.AsNoTracking().Where(p => p.App == AppReleasePilot.Android)
            .OrderBy(p => p.AddedAt).ToListAsync(ct);
        var niks = pilots.Select(p => p.Nik).ToList();
        var people = await db.Users.AsNoTracking().Where(u => niks.Contains(u.Nik))
            .Select(u => new { u.Nik, u.Name, Department = u.Department != null ? u.Department.Name : null }).ToListAsync(ct);
        return pilots.Select(p =>
        {
            var u = people.FirstOrDefault(x => x.Nik == p.Nik);
            return new AndroidPilotRow(p.Nik, u?.Name, u?.Department, p.AddedBy, p.AddedAt);
        }).ToList();
    }

    /// 201 added, 200 already a pilot (same row), 400 bad NIK, 404 no such person.
    internal static async Task<(int Status, AndroidPilotRow? Row)> AddPilotAsync(IPopDbContext db, string? nikRaw, string? actor, DateTime now, CancellationToken ct)
    {
        var nik = nikRaw?.Trim();
        if (string.IsNullOrEmpty(nik) || nik.Length > 32) return (400, null);
        var person = await db.Users.AsNoTracking().Where(u => u.Nik == nik)
            .Select(u => new { u.Nik, u.Name, Department = u.Department != null ? u.Department.Name : null }).FirstOrDefaultAsync(ct);
        if (person is null) return (404, null);
        var existing = await db.AppReleasePilots.AsNoTracking().FirstOrDefaultAsync(p => p.App == AppReleasePilot.Android && p.Nik == person.Nik, ct);
        if (existing is not null) return (200, new AndroidPilotRow(person.Nik, person.Name, person.Department, existing.AddedBy, existing.AddedAt));
        var pilot = new AppReleasePilot { Id = Guid.NewGuid(), Nik = person.Nik, App = AppReleasePilot.Android, AddedBy = Trim(actor), AddedAt = now };
        db.AppReleasePilots.Add(pilot);
        Audit(db, actor, "app-release.pilot.add", person.Nik, now);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // Two admins added the same person at once: the unique (App, Nik) index let one win.
            db.ChangeTracker.Clear();
            return (200, new AndroidPilotRow(person.Nik, person.Name, person.Department, actor, now));
        }
        return (201, new AndroidPilotRow(person.Nik, person.Name, person.Department, pilot.AddedBy, now));
    }

    internal static async Task<bool> RemovePilotAsync(IPopDbContext db, string nik, string? actor, DateTime now, CancellationToken ct)
    {
        var row = await db.AppReleasePilots.FirstOrDefaultAsync(p => p.App == AppReleasePilot.Android && p.Nik == nik, ct);
        if (row is null) return false;
        db.AppReleasePilots.Remove(row);
        Audit(db, actor, "app-release.pilot.remove", nik, now);
        await db.SaveChangesAsync(ct);
        return true;
    }

    internal static async Task<AndroidReleaseStatus> StatusAsync(IPopDbContext db, string releasePath, DateTime now, CancellationToken ct)
    {
        var state = AndroidReleaseState.Read(releasePath);
        var dir = Path.GetDirectoryName(Path.GetFullPath(releasePath)) ?? "";
        return new AndroidReleaseStatus(state is not null, Summary(state?.Stable, dir),
            state?.Pilot is { } p ? Summary(p, dir) : null, await PilotsAsync(db, ct), await SpreadAsync(db, now, ct));
    }

    private static AndroidManifestSummary? Summary(SignedManifest? m, string dir) => m is null ? null
        : new(m.VersionCode, m.VersionName, m.SizeBytes, m.Mandatory, m.MinSupported, m.SignedAt, m.ExpiresAt,
            File.Exists(Path.Combine(dir, $"ipop-{m.VersionCode}.apk")));

    /// Installed-version spread of the native app. A phone's version is only stored when it reports what it did with a
    /// push (PushDelivery.DeviceDetail "app=2.1.0 ..."), so each phone counts with the version of its latest report;
    /// phones that never reported are "unknown". Phones not seen for 30 days are left out.
    internal static async Task<AndroidDeviceSpread> SpreadAsync(IPopDbContext db, DateTime now, CancellationToken ct)
    {
        var since = now.AddDays(-SpreadWindowDays);
        var details = await db.PushSubscriptions.AsNoTracking()
            .Where(s => s.Endpoint.StartsWith(NativePush.EndpointPrefix) && s.LastSeenAt >= since)
            .Select(s => db.PushDeliveries.Where(d => d.SubscriptionId == s.Id && d.DeviceDetail != null && d.DeviceDetail.StartsWith("app="))
                .OrderByDescending(d => d.DeviceReportedAt).Select(d => d.DeviceDetail).FirstOrDefault())
            .ToListAsync(ct);
        var versions = details.GroupBy(VersionOf).Select(g => new AndroidVersionCount(g.Key, g.Count()))
            .OrderByDescending(v => System.Version.TryParse(v.AppVersion, out var ver) ? ver : new System.Version(0, 0))
            .ThenBy(v => v.AppVersion, StringComparer.Ordinal).ToList();
        return new AndroidDeviceSpread(details.Count, SpreadWindowDays, versions);
    }

    internal static string VersionOf(string? detail)
    {
        if (detail is null || !detail.StartsWith("app=", StringComparison.Ordinal)) return "unknown";
        var v = detail[4..].Split(' ', 2)[0];
        return v.Length is > 0 and <= 20 ? v : "unknown";
    }

    private static string? Trim(string? s) => s is { Length: > 32 } ? s[..32] : s;

    private static void Audit(IPopDbContext db, string? actor, string action, string nik, DateTime now) =>
        db.AuditLogs.Add(new AuditLog
        {
            ActorNik = actor, Action = action, Entity = "AppReleasePilot", EntityId = nik,
            DetailJson = """{"app":"android"}""", CreatedAt = now,
        });
}
