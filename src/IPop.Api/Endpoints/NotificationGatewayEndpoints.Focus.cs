using IPop.Api.Notifications;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// /api/notifications/v1: Important only, Hide content, tag filter and the senders whose URGENT does not count (contract N3).
/// Kept apart from PUT /preferences, which older apps send as a whole. Job titles are in the admin part only.
public static partial class NotificationGatewayEndpoints
{
    public const string FocusChangedEvent = "focusChanged";
    public const int MaxSenderRules = 200;

    /// Values in effect, without the reason: "on by default" would tell something about the person's position.
    public record FocusDto(bool ImportantOnly, bool HideContent, bool HideContentAvailable, IReadOnlyList<string> TagFilter);
    /// Left out = unchanged.
    public record FocusRequest(bool? ImportantOnly = null, bool? HideContent = null, IReadOnlyList<string>? TagFilter = null);
    public record SenderRuleDto(Guid UserId, string Name, string? Department);
    public record FocusPassDto(bool Pass);
    public record ImportantOnlyAdminDto(bool Enabled, IReadOnlyDictionary<string, int> Groups, IReadOnlyList<ImportantOnlyPerson> Items);
    public record ImportantOnlyRequest(bool? Auto);

    private static void MapFocus(IEndpointRouteBuilder v1)
    {
        v1.MapGet("/preferences/focus", async (HttpContext http, IPopDbContext db, CancellationToken ct) =>
            await GetUserIdAsync(http, db, ct) is { } userId ? Results.Ok(await GetFocusCore(db, userId, OptionsOf(http), ct)) : Results.Unauthorized()).RequireAuthorization();

        v1.MapPut("/preferences/focus", async (FocusRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (await GetUserIdAsync(http, db, ct) is not { } userId) return Results.Unauthorized();
            if (await SaveFocusCore(db, userId, req, OptionsOf(http), ct) is { } error) return Results.BadRequest(new { message = error });
            await FocusChangedAsync(http, userId);
            return Results.Ok(await GetFocusCore(db, userId, OptionsOf(http), ct));
        }).RequireAuthorization();

        // For the web's own chat card (it comes from Chat, not from a notification): may this person's direct message
        // pop up? Yes or no only, never why.
        v1.MapGet("/preferences/focus/pass", async (Guid senderId, HttpContext http, IPopDbContext db, CancellationToken ct) =>
            await GetUserIdAsync(http, db, ct) is { } userId ? Results.Ok(new FocusPassDto(await PassesImportantOnlyCore(db, userId, senderId, OptionsOf(http), ct))) : Results.Unauthorized()).RequireAuthorization();

        v1.MapGet("/sender-rules", async (HttpContext http, IPopDbContext db, CancellationToken ct) =>
            await GetUserIdAsync(http, db, ct) is { } userId ? Results.Ok(await SenderRulesCore(db, userId, ct)) : Results.Unauthorized()).RequireAuthorization();

        v1.MapPut("/sender-rules/{senderId:guid}", async (Guid senderId, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (await GetUserIdAsync(http, db, ct) is not { } userId) return Results.Unauthorized();
            if (await AddSenderRuleCore(db, userId, senderId, ct) is { } error) return Results.BadRequest(new { message = error });
            await FocusChangedAsync(http, userId);
            return Results.NoContent();
        }).RequireAuthorization();

        v1.MapDelete("/sender-rules/{senderId:guid}", async (Guid senderId, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (await GetUserIdAsync(http, db, ct) is not { } userId) return Results.Unauthorized();
            if (await db.NotificationSenderRules.Where(r => r.UserId == userId && r.SenderId == senderId).ExecuteDeleteAsync(ct) > 0) await FocusChangedAsync(http, userId);
            return Results.NoContent();
        }).RequireAuthorization();

        // Who gets Important only by default. "enabled" = Notifications:ImportantOnlyAuto; off, the list is only a preview.
        v1.MapGet("/admin/important-only", async (HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var people = await ImportantOnly.RosterAsync(db, ct);
            return Results.Ok(new ImportantOnlyAdminDto(OptionsOf(http).ImportantOnlyAuto, people.Where(p => p.Group is not null).GroupBy(p => p.Group!).ToDictionary(g => g.Key, g => g.Count()), people));
        }).RequireAuthorization("AdminOnly");

        v1.MapPut("/admin/important-only/{userId:guid}", async (Guid userId, ImportantOnlyRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (await GetUserIdAsync(http, db, ct) is not { } admin) return Results.Unauthorized();
            if (req.Auto is not { } auto) return Results.BadRequest(new { message = "Send auto: true or false." });
            if (!await SetOverrideCore(db, userId, auto, admin, ct)) return Results.NotFound();
            await FocusChangedAsync(http, userId);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        v1.MapDelete("/admin/important-only/{userId:guid}", async (Guid userId, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (await db.ImportantOnlyOverrides.Where(o => o.UserId == userId).ExecuteDeleteAsync(ct) > 0) await FocusChangedAsync(http, userId);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");
    }

    private static NotificationOptions OptionsOf(HttpContext http) => http.RequestServices.GetService<NotificationOptions>() ?? NotificationOptions.Default;

    /// The person's other browsers and PCs read the settings again. A hint: the next start reads them anyway.
    private static async Task FocusChangedAsync(HttpContext http, Guid userId)
    {
        if (http.RequestServices.GetService<IHubContext<NotificationHub>>() is not { } hub) return;
        try { await hub.Clients.User(userId.ToString()).SendAsync(FocusChangedEvent); } catch { /* best effort */ }
    }

    internal static async Task<FocusDto> GetFocusCore(IPopDbContext db, Guid userId, NotificationOptions options, CancellationToken ct)
    {
        var p = await db.NotificationPreferences.AsNoTracking().Where(x => x.UserId == userId).Select(x => new { x.HideContent, x.PushShowPreview, x.TagFilter }).FirstOrDefaultAsync(ct);
        return new FocusDto((await ImportantOnly.ActiveAsync(db, [userId], options, ct)).Contains(userId),
            options.HideContentAllModules && p is not null && (p.HideContent ?? !p.PushShowPreview), options.HideContentAllModules,
            NotificationViews.ParseTags(p?.TagFilter).Select(NotificationTags.NameOf).ToList());
    }

    /// The same rule as for a chat push under Important only: a direct message passes from a leader or VIP.
    internal static async Task<bool> PassesImportantOnlyCore(IPopDbContext db, Guid userId, Guid senderId, NotificationOptions options, CancellationToken ct) =>
        !(await ImportantOnly.ActiveAsync(db, [userId], options, ct)).Contains(userId)
        || await NotificationLeaders.IsLeaderOrVipAsync(db, userId, senderId, DateTime.UtcNow, ct);

    internal static async Task<string?> SaveFocusCore(IPopDbContext db, Guid userId, FocusRequest req, NotificationOptions options, CancellationToken ct)
    {
        if (req.HideContent is not null && !options.HideContentAllModules) return "Hide content is not available yet.";
        var tags = req.TagFilter is null ? null : NotificationViews.ParseTags(string.Join(',', req.TagFilter));
        if (tags is not null && tags.Count != req.TagFilter!.Distinct(StringComparer.OrdinalIgnoreCase).Count()) return "Unknown tag.";
        var p = await NotificationPreferenceRows.GetOrAddAsync(db, userId, ct);
        if (req.ImportantOnly is { } important) p.ImportantOnly = important;
        // The older push setting says the same thing for chat; keep both in step.
        if (req.HideContent is { } hide) (p.HideContent, p.PushShowPreview) = (hide, !hide);
        if (tags is not null) p.TagFilter = tags.Count == 0 ? null : string.Join(',', tags.Select(NotificationTags.NameOf));
        p.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return null;
    }

    internal static Task<List<SenderRuleDto>> SenderRulesCore(IPopDbContext db, Guid userId, CancellationToken ct) =>
        db.NotificationSenderRules.AsNoTracking().Where(r => r.UserId == userId && r.Rule == NotificationSenderRule.NotUrgent)
            .Join(db.Users, r => r.SenderId, u => u.Id, (r, u) => new { u.Id, u.Name, Department = u.Department != null ? u.Department.Name : null })
            .OrderBy(x => x.Name).Select(x => new SenderRuleDto(x.Id, x.Name, x.Department)).ToListAsync(ct);

    internal static async Task<string?> AddSenderRuleCore(IPopDbContext db, Guid userId, Guid senderId, CancellationToken ct)
    {
        if (senderId == userId || !await db.Users.AnyAsync(u => u.Id == senderId, ct)) return "Choose another person.";
        var mine = await db.NotificationSenderRules.Where(r => r.UserId == userId).Select(r => r.SenderId).ToListAsync(ct);
        if (mine.Contains(senderId)) return null;
        if (mine.Count >= MaxSenderRules) return $"You can add up to {MaxSenderRules} people.";
        db.NotificationSenderRules.Add(new NotificationSenderRule { UserId = userId, SenderId = senderId, CreatedAt = DateTime.UtcNow });
        await SaveOnceAsync(db, ct);
        return null;
    }

    internal static async Task<bool> SetOverrideCore(IPopDbContext db, Guid userId, bool auto, Guid adminId, CancellationToken ct)
    {
        if (!await db.Users.AnyAsync(u => u.Id == userId, ct)) return false;
        var o = await db.ImportantOnlyOverrides.FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (o is null) db.ImportantOnlyOverrides.Add(o = new ImportantOnlyOverride { UserId = userId });
        (o.Auto, o.SetById, o.SetAt) = (auto, adminId, DateTime.UtcNow);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// Two clicks at the same moment add the same row: the second one has nothing left to do.
    private static async Task SaveOnceAsync(IPopDbContext db, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" }) { db.ChangeTracker.Clear(); }
    }
}
