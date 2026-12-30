using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using IPop.Application.Approval;
using IPop.Application.Documents;
using IPop.Application.Notifier;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

public record NotifierDeviceReport(string DeviceKey, string MachineName, string? WindowsUser, string? OsVersion,
    string? AppVersion, IReadOnlyList<string>? LocalIps, string? MachineGuid = null, string? Monitors = null);

public record NotifierDeviceRow(Guid Id, string MachineName, string? WindowsUser, string? OsVersion, string? AppVersion,
    string? LocalIps, string? RemoteIp, DateTime LastSeenAt, bool Online, string UserName, string? Department, string? Site,
    bool Unattended = false, bool HelperService = false, Guid? MachineId = null, string? RemoteId = null,
    bool UnattendedSwitch = false, bool HasPassword = false, DateTime? LockedUntil = null, bool Conflict = false,
    string? Alias = null, string? Group = null, bool AlwaysAsk = false, string? UnattendedPermissions = null, string? AllowedPermissions = null,
    bool Excluded = false, string? Monitors = null);

/// iPop Notifier desktop app (docs/notifier/PLAN.md):
///   POST /api/notifier/devices/register  — the app reports this PC (sign-in and every heartbeat)
///   GET  /api/notifier/devices           — ICT/IT department or Admin: every PC for remote help (mockup v2 §3)
///   GET  /api/notifier/me                — who may see the hidden ICT menu
///   GET  /api/notifier/leaders           — my leaders (approver chain + GM/Director/BOD) and my VIPs (1.5.0 priority inbox)
///   GET  /api/notifier/people?q=         — VIP picker: active people by name/email
///   POST /api/notifier/convert-preview   — Word/PowerPoint/Excel bytes → PDF for the viewer (nothing stored)
/// Settings live in /api/me/ui-prefs/notifier (UiPrefsEndpoints).
public static class NotifierEndpoints
{
    /// A device counts as online when it reported within this window (the app heartbeats every 60 s).
    public static readonly TimeSpan OnlineWindow = NotifierDevice.OnlineWindow;
    private static readonly string[] IctDepartmentCodes = ["ICT", "ICT-1 Support", "ICT-AIS"];

    public static IEndpointRouteBuilder MapNotifier(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/notifier").RequireAuthorization();

        g.MapPost("/devices/register", async (NotifierDeviceReport report, HttpContext http, IPopDbContext db, IConfiguration cfg, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            // The PC's own address (behind the proxy every PC used to show up as the proxy).
            var status = await RegisterAsync(db, userId.Value, report, IPop.Api.Notifier.ClientAddress.Of(http, cfg), DateTime.UtcNow, ct);
            return status == 204 ? Results.NoContent() : Results.BadRequest(new { message = "Invalid device report." });
        });

        g.MapPost("/devices/log", async (HttpContext http, IPopDbContext db, IConfiguration cfg, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            using var reader = new StreamReader(http.Request.Body);
            var dir = cfg["Notifier:LogPath"] ?? Path.Combine(AppContext.BaseDirectory, "notifier-logs");
            var status = await IPop.Api.Notifier.NotifierDeviceLogs.SaveAsync(db, userId.Value, http.Request.Query["machine"].ToString(), reader, dir, ct);
            return status == 204 ? Results.NoContent() : Results.NotFound(new { message = "This PC isn't registered for your account." });
        }).RequireRateLimiting(IPop.Api.Notifier.NotifierDeviceLogs.RateLimitPolicy);

        g.MapGet("/me", async (HttpContext http, IPopDbContext db, IConfiguration cfg, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            var since = DateTime.UtcNow - NotifierDevice.OnlineWindow;
            // My own PCs with the app (computer name only): iPop's notification settings explain the browser pause.
            var online = await db.NotifierDevices.AsNoTracking().Where(d => d.UserId == userId && d.LastSeenAt >= since)
                .OrderBy(d => d.MachineName).Select(d => new { d.Id, d.MachineName, d.RemoteIp, d.LocalIps, d.AppVersion }).ToListAsync(ct);
            var pcs = online.Select(d => d.MachineName).ToList();
            // Is the Notifier running on the PC this request comes from? Then iPop's own banner there stays silent
            // (the Notifier plays the sound) and Web Push to this browser is paused (BIGIS 71).
            var (label, address) = (PushEndpoints.DeviceLabel(http.Request.Headers.UserAgent.ToString()), IPop.Api.Notifier.ClientAddress.Of(http, cfg));
            var thisPcOnline = NotifierPresence.CoversBrowser(label, address, online.Select(d => new NotifierPc(d.RemoteIp, d.LocalIps)));
            // And is it new enough to show the 08:00/13:00 summary? Then an open iPop tab leaves that to it.
            var thisPcShowsSummary = NotifierPresence.CoversDigest(label, address,
                online.Where(d => NotifierPresence.ShowsDigest(d.AppVersion)).Select(d => new NotifierPc(d.RemoteIp, d.LocalIps)));
            // Which Notifier rings meetings on this very PC (its id in "meetingRingSounding")? Empty when in doubt, also when the
            // address is only our own proxy's.
            var mine = IPAddress.TryParse(address, out var ip) && !IPop.Api.Notifier.ClientAddress.IsTrustedProxy(ip, cfg)
                ? NotifierPresence.CertainPc(label, address, online.ConvertAll(d => new NotifierPc(d.RemoteIp, d.LocalIps))) : null;
            if (mine is { } m && await IPop.Api.Notifier.SharedAddress.IsAsync(db, address!, userId.Value, online[m].MachineName, DateTime.UtcNow, ct))
                mine = null;
            Guid[] thisPcRingDevices = mine is { } i && NotifierPresence.TellsRingSound(online[i].AppVersion) ? [online[i].Id] : [];
            // Where "Open in iPop" goes: the public web address (prod: https://ipop.santos.co.id), not the API host.
            var webBase = cfg["Notifier:WebBase"] ?? cfg["Oidc:WebBase"];
            var ict = await IsIctOrAdminAsync(db, userId.Value, http.User.IsInRole("Admin"), ct);
            return Results.Ok(new { ictTools = ict, onlinePcs = pcs, thisPcOnline, thisPcShowsSummary, thisPcRingDevices, webBase, isAdmin = http.User.IsInRole("Admin"),
                canRemote = ict && await RemoteEndpoints.CanHelpAsync(db, userId.Value, http.User.IsInRole("Admin"), ct) });
        });

        g.MapGet("/devices", async (string? q, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            if (!await IsIctOrAdminAsync(db, userId.Value, http.User.IsInRole("Admin"), ct)) return Results.Forbid();
            var now = DateTime.UtcNow;
            var rows = await ListAsync(db, q, now, ct);
            // Reports that disagree about one PC (same name with another MachineGuid, or one PC from two addresses):
            // flagged so ICT checks before connecting (review PR #5).
            var conflicts = await IPop.Api.Notifier.RemoteMachines.ConflictsAsync(db, now, ct);
            return Results.Ok(rows.Select(r => r.MachineId is { } m && conflicts.Contains(m) ? r with { Conflict = true } : r));
        });

        g.MapGet("/leaders", async (HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            return Results.Ok(await NotificationLeaders.LeadersAsync(db, userId.Value, DateTime.UtcNow, ct));
        });

        g.MapGet("/people", async (string? q, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            return Results.Ok(await PeopleAsync(db, userId.Value, q, ct));
        });

        g.MapPost("/convert-preview", async (string? name, HttpContext http, IWordDocumentService word, IPresentationService slides,
            ISpreadsheetService sheets, CancellationToken ct) =>
        {
            var (status, pdf, message) = await ConvertPreviewAsync(http.Request.Body, http.Request.ContentLength, name, word, slides, sheets, ct);
            if (status != 200) return Results.Json(new { message }, statusCode: status);
            var file = Path.GetFileName(name ?? "preview");
            return Results.File(IPop.Infrastructure.Documents.PdfTitle.Set(pdf!, file), "application/pdf",
                $"{Path.GetFileNameWithoutExtension(file)}.pdf");
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxPreviewBytes + 1));

        return app;
    }

    // ── 1.5.0 priority inbox (docs/notifier/PRIORITY-150.md) ────────────────────

    public const long MaxPreviewBytes = 60L * 1024 * 1024;
    private static readonly SemaphoreSlim Conversions = new(2, 2);

    /// VIP picker: up to 12 active people (not me) whose name or email contains <paramref name="q"/> (2+ characters).
    public static async Task<List<NotifierPerson>> PeopleAsync(IPopDbContext db, Guid userId, string? q, CancellationToken ct)
    {
        var term = (q ?? "").Trim().ToLowerInvariant();
        if (term.Length < 2) return [];
        if (term.Length > 100) term = term[..100];
        return await db.Users.AsNoTracking()
            .Where(u => u.IsActive && u.Id != userId && (u.Name.ToLower().Contains(term) || u.Email.ToLower().Contains(term)))
            .OrderBy(u => u.Name).Take(12)
            .Select(u => new NotifierPerson(u.Id, u.Name, u.Department != null ? u.Department.Name : null))
            .ToListAsync(ct);
    }

    /// 200 + PDF, 413 over 60 MB, 415 not Word/PowerPoint (.pptx)/Excel, 400 empty, 422 the file couldn't be converted.
    /// Two conversions at a time; the rest wait. The app already holds the bytes (downloaded with the person's own
    /// access), so there is no access check and nothing is stored.
    public static async Task<(int Status, byte[]? Pdf, string? Message)> ConvertPreviewAsync(Stream body, long? length, string? name,
        IWordDocumentService word, IPresentationService slides, ISpreadsheetService sheets, CancellationToken ct)
    {
        const string tooLarge = "This file is too large to preview (60 MB at most).";
        var ext = Path.GetExtension(name ?? "").ToLowerInvariant();
        var kind = ext switch
        {
            ".doc" or ".docx" or ".rtf" or ".odt" => "word",
            ".pptx" => "slides",
            ".xlsx" or ".xls" or ".xlsm" or ".csv" => "sheet",
            _ => null,
        };
        if (kind is null) return (415, null, "Only Word, PowerPoint (.pptx) and Excel files can be previewed.");
        if (length > MaxPreviewBytes) return (413, null, tooLarge);

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > MaxPreviewBytes) return (413, null, tooLarge);
            buffer.Write(chunk, 0, n);
        }
        if (buffer.Length == 0) return (400, null, "The file is empty.");
        buffer.Position = 0;

        await Conversions.WaitAsync(ct);
        try
        {
            var pdf = kind switch
            {
                "word" => await word.ConvertToPdfAsync(buffer, ct),
                "slides" => await slides.ConvertToPdfAsync(buffer, ct),
                _ => await sheets.ConvertToPdfAsync(buffer, ext, ct),
            };
            return (200, pdf, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (422, null, "This file couldn't be prepared for preview. Download it to open it.");
        }
        finally { Conversions.Release(); }
    }


    /// 204 saved, 400 invalid. Upserts by (user, device key); trims everything to the column sizes.
    public static async Task<int> RegisterAsync(IPopDbContext db, Guid userId, NotifierDeviceReport r, string? remoteIp, DateTime now, CancellationToken ct)
    {
        var key = (r.DeviceKey ?? "").Trim();
        var machine = (r.MachineName ?? "").Trim();
        if (key.Length is < 8 or > 64 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return 400;
        if (machine.Length is 0 or > 64) return 400;
        var ips = r.LocalIps?.Select(i => i.Trim()).Where(i => System.Net.IPAddress.TryParse(i, out _)).Take(8).ToList() ?? [];
        var row = await db.NotifierDevices.FirstOrDefaultAsync(d => d.UserId == userId && d.DeviceKey == key, ct);
        if (row is null)
        {
            row = new NotifierDevice { Id = Guid.NewGuid(), UserId = userId, DeviceKey = key, MachineName = machine, FirstSeenAt = now };
            db.NotifierDevices.Add(row);
        }
        row.MachineName = machine;
        row.WindowsUser = Cut(r.WindowsUser, 128);
        row.OsVersion = Cut(r.OsVersion, 128);
        row.AppVersion = Cut(r.AppVersion, 32);
        row.LocalIps = ips.Count == 0 ? null : Cut(string.Join(", ", ips), 256);
        row.RemoteIp = Cut(remoteIp, 64);
        row.Monitors = Cut(r.Monitors, 200) ?? row.Monitors;
        row.LastSeenAt = now;
        // One 9-digit remote ID per physical PC, shared by everyone who signs in to Windows on it (BIGIS #8).
        await IPop.Api.Notifier.RemoteMachines.LinkAsync(db, row, r.MachineGuid, now, ct);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) when (db.ChangeTracker.Entries<RemoteMachine>().Any(e => e.State == EntityState.Added))
        {
            // Two Notifiers on one PC signed in at the same moment and both created its machine (unique MachineKey /
            // ConnectId): drop ours, link to the one that won, save again.
            foreach (var e in db.ChangeTracker.Entries<RemoteMachine>().Where(e => e.State == EntityState.Added).ToList()) e.State = EntityState.Detached;
            await IPop.Api.Notifier.RemoteMachines.LinkAsync(db, row, r.MachineGuid, now, ct);
            await db.SaveChangesAsync(ct);
        }
        return 204;
    }

    /// The hidden ICT menu: Admin role, or a member of an ICT/IT department (or one of its sub-units).
    public static async Task<bool> IsIctOrAdminAsync(IPopDbContext db, Guid userId, bool isAdmin, CancellationToken ct)
    {
        if (isAdmin) return true;
        var deptId = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DepartmentId).FirstOrDefaultAsync(ct);
        for (var hops = 0; deptId is { } id && hops < 6; hops++)
        {
            var d = await db.Departments.AsNoTracking().Where(x => x.Id == id).Select(x => new { x.Code, x.Name, x.ParentId }).FirstOrDefaultAsync(ct);
            if (d is null) return false;
            if (IctDepartmentCodes.Contains(d.Code, StringComparer.OrdinalIgnoreCase) || d.Name.Equals("ICT", StringComparison.OrdinalIgnoreCase)
                || d.Name.Equals("IT", StringComparison.OrdinalIgnoreCase)) return true;
            deptId = d.ParentId;
        }
        return false;
    }

    public static async Task<List<NotifierDeviceRow>> ListAsync(IPopDbContext db, string? q, DateTime now, CancellationToken ct)
    {
        var since = now - OnlineWindow;
        var query = db.NotifierDevices.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = $"%{q.Trim()}%";
            var digits = IPop.Api.Notifier.RemoteMachines.ParseId(q);
            query = query.Where(d => (digits != null && d.Machine != null && d.Machine.ConnectId == digits) || EF.Functions.ILike(d.MachineName, term) || EF.Functions.ILike(d.User.Name, term)
                || EF.Functions.ILike(d.User.Nik, term) || (d.RemoteIp != null && EF.Functions.ILike(d.RemoteIp, term))
                || (d.LocalIps != null && EF.Functions.ILike(d.LocalIps, term)));
        }
        return await query.OrderByDescending(d => d.LastSeenAt).Take(500)
            .Select(d => new NotifierDeviceRow(d.Id, d.MachineName, d.WindowsUser, d.OsVersion, d.AppVersion, d.LocalIps, d.RemoteIp,
                d.LastSeenAt, d.LastSeenAt >= since, d.User.Name, d.User.Department != null ? d.User.Department.Name : null,
                d.User.Site != null ? d.User.Site.Name : null,
                d.Machine != null && d.Machine.Unattended && d.Machine.PasswordHash != null, d.HelperService, d.MachineId,
                d.Machine != null ? d.Machine.ConnectId : null, d.Machine != null && d.Machine.Unattended,
                d.Machine != null && d.Machine.PasswordHash != null, d.Machine != null ? d.Machine.LockedUntil : null, false,
                d.Machine != null ? d.Machine.Alias : null,
                d.Machine != null && d.Machine.Group != null ? d.Machine.Group : d.User.Department != null ? d.User.Department.Name : null,
                d.Machine != null && d.Machine.AlwaysAsk, d.Machine != null ? d.Machine.UnattendedPermissions : null,
                d.Machine != null ? d.Machine.AllowedPermissions : null, d.Machine != null && d.Machine.Excluded, d.Monitors))
            .ToListAsync(ct);
    }

    private static string? Cut(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim() is var t && t.Length > max ? t[..max] : s.Trim();

    /// The caller: the token's user id (sub) first, as the notification gateway does; only a token without it falls
    /// back to the NIK claim (review M5). No NIK claim either = nobody (never "the user whose NIK is null").
    internal static async Task<Guid?> MyId(HttpContext http, IPopDbContext db, CancellationToken ct)
    {
        if (IPop.Api.Auth.CurrentUser.IdFromToken(http.User) is { } fromToken) return fromToken;
        var nik = http.User.FindFirstValue("nik");
        if (string.IsNullOrEmpty(nik)) return null;
        return await db.Users.AsNoTracking().Where(u => u.Nik == nik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
    }
}
