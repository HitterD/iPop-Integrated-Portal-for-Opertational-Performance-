using IPop.Api.Calls;
using IPop.Application.Calls;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Web Push (Windows toasts): VAPID public key, this browser's subscription, the device list,
/// the chat-preview privacy switch, and the call toast's "Tolak" action.
public static class PushEndpoints
{
    public const string TabRateLimitPolicy = "push-tab";

    /// Tab reports have their own quota: at the end of the day a whole office may close iPop behind one address, and that must
    /// never use up what a call's "Decline" or the Android receipts need. Per client address, not the proxy's.
    public static void AddTabRateLimit(Microsoft.AspNetCore.RateLimiting.RateLimiterOptions o, int perMinute = 300) =>
        o.AddPolicy(TabRateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            IPop.Api.Notifier.ClientAddress.Of(http, http.RequestServices.GetRequiredService<IConfiguration>()) ?? "unknown",
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));

    public static IEndpointRouteBuilder MapPush(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/push");

        // Public: the browser needs the key before it can subscribe. enabled=false → push is off server-side.
        g.MapGet("/config", (PushOptions o) =>
            Results.Ok(new PushConfigDto(o.IsConfigured, o.IsConfigured ? o.VapidPublicKey : null)));

        // Register (or refresh) this browser. The endpoint is unique: a browser shared by two
        // accounts belongs to whoever signed in last, so toasts never reach the previous user.
        g.MapPost("/subscriptions", async (PushSubscribeRequest req, HttpContext http, IPopDbContext db, PushOptions o, IConfiguration cfg, CancellationToken ct) =>
        {
            if (!o.IsConfigured) return Results.Json(new { code = "push_disabled" }, statusCode: 503);
            if (!IsValidEndpoint(req.Endpoint) || string.IsNullOrWhiteSpace(req.P256dh) || string.IsNullOrWhiteSpace(req.Auth)
                || req.P256dh.Length > 200 || req.Auth.Length > 100)
                return Results.BadRequest(new { code = "invalid_subscription" });
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();

            var now = DateTime.UtcNow;
            var sub = await db.PushSubscriptions.FirstOrDefaultAsync(s => s.Endpoint == req.Endpoint, ct);
            if (!await MayRegisterAsync(db, sub, userId.Value, now, ct)) return TooManyDevices();
            if (sub is null)
            {
                sub = new PushSubscription { Id = Guid.NewGuid(), Endpoint = req.Endpoint, P256dh = req.P256dh, Auth = req.Auth, CreatedAt = now };
                db.PushSubscriptions.Add(sub);
            }
            sub.UserId = userId.Value;
            sub.P256dh = req.P256dh;
            sub.Auth = req.Auth;
            sub.Label = DeviceLabel(http.Request.Headers.UserAgent.ToString());
            sub.ApiBase = NormalizeApiBase(req.ApiBase);
            // The PC's own address (not the proxy's): tells "browser on the PC with the Notifier" from the user's other PCs.
            sub.ClientIp = IPop.Api.Notifier.ClientAddress.Of(http, cfg) is { Length: <= 64 } ip ? ip : null;
            sub.LastSeenAt = now;
            sub.SessionFamilyId = FamilyOf(http);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { id = sub.Id });
        }).RequireAuthorization();

        // ── Native Android app (FCM) ──
        // Public: the app initialises Firebase with these client values at runtime (no google-services.json in the APK).
        g.MapGet("/native/config", (FcmOptions f) => Results.Ok(f.IsConfigured
            ? new NativePushConfigDto(true, f.ProjectId, f.ApplicationId, f.ApiKey, f.SenderId)
            : new NativePushConfigDto(false, null, null, null, null)));

        // Register (or refresh) this phone's FCM token. Like browsers, a token belongs to whoever signed in last.
        g.MapPost("/native/devices", async (NativeDeviceRequest req, HttpContext http, IPopDbContext db, FcmOptions f, CancellationToken ct) =>
        {
            if (!f.IsConfigured) return Results.Json(new { code = "push_disabled" }, statusCode: 503);
            if (string.IsNullOrWhiteSpace(req.Token) || req.Token.Length > 900 || req.Token.Any(char.IsWhiteSpace))
                return Results.BadRequest(new { code = "invalid_token" });
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            var endpoint = NativePush.EndpointOf(req.Token);
            var now = DateTime.UtcNow;
            var sub = await db.PushSubscriptions.FirstOrDefaultAsync(s => s.Endpoint == endpoint, ct);
            if (!await MayRegisterAsync(db, sub, userId.Value, now, ct)) return TooManyDevices();
            if (sub is null)
            {
                sub = new PushSubscription { Id = Guid.NewGuid(), Endpoint = endpoint, P256dh = "-", Auth = "-", CreatedAt = now };
                db.PushSubscriptions.Add(sub);
            }
            sub.UserId = userId.Value;
            var model = (req.DeviceName ?? "").Trim();
            sub.Label = model.Length is > 0 and <= 60 ? $"{NativePush.Label} · {model}" : NativePush.Label;
            sub.ApiBase = null;
            sub.LastSeenAt = now;
            sub.SessionFamilyId = FamilyOf(http);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { id = sub.Id });
        }).RequireAuthorization();

        // The native app reports what the phone did with a push (shown, blocked-channel, ...). No auth: the app may be
        // woken with no session. The deliveryId is the capability: only ids issued to a native device in the last
        // 24 h are accepted, each once. Values are length-capped and never shown to anyone but that device's owner.
        g.MapPost("/native/receipt", async (NativeReceiptRequest req, IPopDbContext db, CancellationToken ct) =>
            await RecordReceiptAsync(db, req, DateTime.UtcNow, ct) switch
            {
                ReceiptResult.Bad => Results.BadRequest(),
                ReceiptResult.Unknown => Results.NotFound(),
                _ => Results.NoContent(),
            }).AllowAnonymous().RequireRateLimiting("push-action");

        g.MapPost("/native/devices/remove", async (NativeDeviceRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(req.Token)) return Results.NoContent();
            var endpoint = NativePush.EndpointOf(req.Token);
            await db.PushSubscriptions.Where(s => s.UserId == userId && s.Endpoint == endpoint).ExecuteDeleteAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization();

        // Native app update check: the release script writes AndroidApp:LatestPath (default C:/ipop-ops/android/latest.json)
        // next to ipop.apk: {"versionCode":2,"versionName":"2.0.0","sizeBytes":0,"url":"/download/ipop.apk","notes":[],"minSupported":2}.
        app.MapGet("/api/app/android/latest", (IConfiguration cfg) =>
        {
            var path = cfg["AndroidApp:LatestPath"] ?? "C:/ipop-ops/android/latest.json";
            if (!File.Exists(path)) return Results.NotFound();
            try
            {
                var latest = System.Text.Json.JsonSerializer.Deserialize<AndroidLatestDto>(File.ReadAllText(path),
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
                return latest is { VersionCode: > 0 } ? Results.Ok(latest) : Results.NotFound();
            }
            catch (System.Text.Json.JsonException) { return Results.NotFound(); }
        }).AllowAnonymous();

        // A tab signed in without "Keep me signed in" closes or is still open: from the page as it unloads (sendBeacon can't send
        // a token, and a tab that slept has an expired one) or from the service worker. The random session or delivery id is the
        // capability; it can only pause or resume that one device's push, and always answers the same.
        g.MapPost("/tab", async (HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            if (http.Request.ContentLength is not (> 0 and <= 200)) return Results.BadRequest();
            TabReport? r;
            try { r = await System.Text.Json.JsonSerializer.DeserializeAsync<TabReport>(http.Request.Body, System.Text.Json.JsonSerializerOptions.Web, ct); }
            catch (System.Text.Json.JsonException) { return Results.BadRequest(); }
            if (r?.Session is { } family) await PushSessions.ReportTabAsync(db, family, r.Open, DateTime.UtcNow, ct);
            else if (Guid.TryParse(r?.DeliveryId, out var delivery)) await PushSessions.ReportDeliveryAsync(db, delivery, r!.Open, r.Gone, DateTime.UtcNow, ct);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting(TabRateLimitPolicy);

        // Sign-out / turning toasts off in this browser.
        g.MapPost("/subscriptions/remove", async (PushUnsubscribeRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            await db.PushSubscriptions.Where(s => s.UserId == userId && s.Endpoint == req.Endpoint).ExecuteDeleteAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization();

        g.MapGet("/devices", async (HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            var rows = await db.PushSubscriptions.AsNoTracking().Where(s => s.UserId == userId)
                .OrderByDescending(s => s.LastSeenAt)
                .Select(s => new PushDeviceDto(s.Id, s.Label, s.Endpoint, s.CreatedAt, s.LastSeenAt))
                .ToListAsync(ct);
            return Results.Ok(rows);
        }).RequireAuthorization();

        g.MapDelete("/devices/{id:guid}", async (Guid id, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            var n = await db.PushSubscriptions.Where(s => s.Id == id && s.UserId == userId).ExecuteDeleteAsync(ct);
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }).RequireAuthorization();

        // Test toast to every browser of the caller — the "Send test" button in Settings.
        g.MapPost("/test", async (HttpContext http, IPopDbContext db, PushQueue push, PushOptions o, FcmOptions f, CancellationToken ct) =>
        {
            if (!o.IsConfigured && !f.IsConfigured) return Results.Json(new { code = "push_disabled" }, statusCode: 503);
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            // Durable before 202: the returned jobId shows up in /diagnostics as it is delivered.
            var jobId = await push.EnqueueAsync(db, "test", null, ct, [userId.Value]);
            return Results.Accepted(value: new PushTestResultDto(jobId));
        }).RequireAuthorization();

        // This user's own browsers and recent toast attempts — sanitized: no endpoint, keys, titles or bodies.
        // "accepted" means the push service took the message; it does not prove Windows displayed it.
        g.MapGet("/diagnostics", async (Guid? current, HttpContext http, IPopDbContext db, PushOptions o, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            return Results.Ok(await PushDiagnostics.ForUserAsync(db, userId.Value, current, o.IsConfigured, DateTime.UtcNow, ct));
        }).RequireAuthorization();

        // Admin: fleet-wide aggregate only — counts, no users, devices, names or content.
        app.MapGet("/api/admin/push/diagnostics", async (IPopDbContext db, PushOptions o, CancellationToken ct) =>
            Results.Ok(await PushDiagnostics.AggregateAsync(db, o.IsConfigured, DateTime.UtcNow, ct)))
            .RequireAuthorization("AdminOnly");

        g.MapGet("/preferences", async (HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            var show = await db.NotificationPreferences.AsNoTracking().Where(p => p.UserId == userId)
                .Select(p => (bool?)p.PushShowPreview).FirstOrDefaultAsync(ct);
            return Results.Ok(new PushPreferencesDto(show ?? true));
        }).RequireAuthorization();

        g.MapPut("/preferences", async (PushPreferencesDto req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await MyId(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            var p = await IPop.Infrastructure.Notifications.NotificationPreferenceRows.GetOrAddAsync(db, userId.Value, ct);
            p.PushShowPreview = req.ShowPreview;
            if (p.HideContent is not null) p.HideContent = !req.ShowPreview;   // the newer setting says the same for every module
            p.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new PushPreferencesDto(p.PushShowPreview));
        }).RequireAuthorization();

        // "Tolak" on the call toast. The service worker has no JWT, so the push carried a
        // short-lived token bound to (call, user); it only ever declines that one ring.
        g.MapPost("/call-action", async (PushCallActionRequest req, IDataProtectionProvider dp, ICallService calls,
            IPopDbContext db, IHubContext<CallHub> hub, PushQueue push, CancellationToken ct) =>
        {
            if (req.Action != "decline") return Results.BadRequest();
            if (PushDispatcher.ReadCallActionToken(dp, req.Token) is not { } t) return Results.Unauthorized();
            var result = await calls.SignalAsync(t.UserId, new CallSignalRequest(t.CallId, "decline"), ct);
            if (result.Room is null) return Results.NoContent(); // already answered/ended — nothing to do
            await CallEndpoints.BroadcastGroupAsync(hub, db, result.Room, ct, push);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("push-action");

        // "Decline" on a meeting ring toast. The signed token from the push stands in for the sign-in, like call-action; it can only
        // decline that one ring. 404 until Calls & Meetings registers IMeetingRingAnswers.
        g.MapPost("/meeting-ring-action", async (PushCallActionRequest req, IDataProtectionProvider dp, HttpContext http, CancellationToken ct) =>
        {
            if (req.Action != "decline") return Results.BadRequest();
            if (PushDispatcher.ReadMeetingRingToken(dp, req.Token) is not { } t) return Results.Unauthorized();
            if (http.RequestServices.GetService<IPop.Application.Notifications.IMeetingRingAnswers>() is not { } rings) return Results.NotFound();
            await rings.DeclineAsync(t.RingId, t.UserId, ct);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("push-action");

        return app;
    }

    /// Push services are https endpoints on the public internet (FCM, Mozilla, WNS, Apple).
    internal static bool IsValidEndpoint(string? endpoint) =>
        !string.IsNullOrWhiteSpace(endpoint) && endpoint.Length <= 1000 && !NativePush.IsNative(endpoint)
        && PushHosts.IsAllowed(endpoint);

    internal const int MaxDevices = 20;
    private static readonly TimeSpan IdleDevice = TimeSpan.FromDays(30);

    /// Room for one more device: at the limit the one unseen longest makes way, but only after 30 days without a visit, so a
    /// browser or phone in use never loses its notifications. False = the person removes one in Settings first.
    internal static async Task<bool> MakeRoomAsync(IPopDbContext db, Guid userId, DateTime now, CancellationToken ct)
    {
        if (await db.PushSubscriptions.CountAsync(s => s.UserId == userId, ct) < MaxDevices) return true;
        var oldest = await db.PushSubscriptions.Where(s => s.UserId == userId).OrderBy(s => s.LastSeenAt).FirstAsync(ct);
        if (now - oldest.LastSeenAt < IdleDevice) return false;
        db.PushSubscriptions.Remove(oldest);
        return true;
    }

    /// Refused (no room) for a browser or phone that still belongs to someone else: that row goes, so the earlier person's
    /// notifications never reach whoever uses the device now.
    private static async Task<bool> MayRegisterAsync(IPopDbContext db, PushSubscription? existing, Guid userId, DateTime now, CancellationToken ct)
    {
        if (existing?.UserId == userId || await MakeRoomAsync(db, userId, now, ct)) return true;
        if (existing is not null) await db.PushSubscriptions.Where(s => s.Id == existing.Id).ExecuteDeleteAsync(ct);
        return false;
    }

    private static IResult TooManyDevices() =>
        Results.Conflict(new { code = "too_many_devices", message = $"Notifications are on for {MaxDevices} devices. Remove one first." });

    internal enum ReceiptResult { Recorded, AlreadyReported, Bad, Unknown }

    /// The phone's own report for one native delivery. Only ids issued to a native device in the last 24 h,
    /// first report wins (a replay cannot overwrite it).
    internal static async Task<ReceiptResult> RecordReceiptAsync(IPopDbContext db, NativeReceiptRequest req, DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.DeliveryId) || !Guid.TryParse(req.DeliveryId, out var id)) return ReceiptResult.Bad;
        var outcome = Clean(req.Outcome, 40);
        if (outcome is null) return ReceiptResult.Bad;
        var since = now.AddHours(-24);
        var row = await db.PushDeliveries.FirstOrDefaultAsync(d => d.Id == id && d.Provider == "fcm-app" && d.CreatedAt >= since, ct);
        if (row is null) return ReceiptResult.Unknown;
        if (row.DeviceReportedAt is not null) return ReceiptResult.AlreadyReported;
        var detail = string.Join(" ", new[]
        {
            Clean(req.AppVersion, 20) is { } v ? $"app={v}" : null,
            Clean(req.Model, 40) is { } m ? $"model={m}" : null,
            req.Sdk is > 0 and < 100 ? $"sdk={req.Sdk}" : null,
            Clean(req.Detail, 400),
        }.Where(x => x is not null));
        row.DeviceOutcome = outcome;
        row.DeviceDetail = detail.Length > 500 ? detail[..500] : detail;
        row.DeviceReportedAt = now;
        await db.SaveChangesAsync(ct);
        return ReceiptResult.Recorded;
    }

    /// Printable ASCII only, trimmed and capped: device reports go into diagnostics, never into HTML or logs raw.
    private static string? Clean(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = new string(s.Trim().Where(ch => ch is >= ' ' and <= '~').ToArray());
        if (t.Length == 0) return null;
        return t.Length > max ? t[..max] : t;
    }

    private static string? NormalizeApiBase(string? apiBase) =>
        Uri.TryCreate(apiBase, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)
            ? u.GetLeftPart(UriPartial.Authority)
            : null;

    /// "Chrome · Windows" from the User-Agent — for the device list only.
    internal static string DeviceLabel(string ua)
    {
        var browser = ua.Contains("Edg/") ? "Edge"
            : ua.Contains("OPR/") ? "Opera"
            : ua.Contains("Firefox/") ? "Firefox"
            : ua.Contains("Chrome/") ? "Chrome"
            : ua.Contains("Safari/") ? "Safari"
            : "Browser";
        var os = ua.Contains("Windows") ? "Windows"
            : ua.Contains("Android") ? "Android"
            : ua.Contains("iPhone") || ua.Contains("iPad") ? "iOS"
            : ua.Contains("Mac OS X") ? "macOS"
            : ua.Contains("Linux") ? "Linux"
            : "";
        return os.Length == 0 ? browser : $"{browser} · {os}";
    }

    private static Guid? FamilyOf(HttpContext http) =>
        Guid.TryParse(http.User.FindFirst(IPop.Infrastructure.Auth.AccessTokenGuard.SessionClaim)?.Value, out var f) ? f : null;

    private static Task<Guid?> MyId(HttpContext http, IPopDbContext db, CancellationToken ct)
    {
        var nik = http.User.FindFirst("nik")?.Value;
        return db.Users.AsNoTracking().Where(u => u.Nik == nik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
    }

    public sealed record PushConfigDto(bool Enabled, string? PublicKey);
    public sealed record PushSubscribeRequest(string Endpoint, string P256dh, string Auth, string? ApiBase);
    public sealed record TabReport(Guid? Session, string? DeliveryId, bool Open, bool Gone = false);
    public sealed record PushUnsubscribeRequest(string Endpoint);
    public sealed record PushDeviceDto(Guid Id, string Label, string Endpoint, DateTime CreatedAt, DateTime LastSeenAt);
    public sealed record PushPreferencesDto(bool ShowPreview);
    public sealed record PushCallActionRequest(string Token, string Action);
    public sealed record PushTestResultDto(Guid JobId);
    public sealed record NativePushConfigDto(bool Enabled, string? ProjectId, string? ApplicationId, string? ApiKey, string? SenderId);
    public sealed record AndroidLatestDto(int VersionCode, string VersionName, long SizeBytes, string Url, string[]? Notes, int MinSupported);
    public sealed record NativeReceiptRequest(string? DeliveryId, string? Kind, string? Outcome, string? Detail, string? AppVersion, string? Model, int? Sdk);
    public sealed record NativeDeviceRequest(string Token, string? Platform, string? AppVersion, string? DeviceName);
}
