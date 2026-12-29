using System.Text;
using IPop.Api.Chat;
using IPop.Api.Endpoints;
using IPop.Api.Presence;
using IPop.Api.Realtime;
using IPop.Application.Auth;
using IPop.Application.Chat;
using IPop.Application.Files;
using IPop.Application.Hris;
using IPop.Application.Mail;
using IPop.Application.Realtime;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Hris;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Rbac;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Sja;
using IPop.Infrastructure.Documents;
using IPop.Application.Rbac;
using IPop.Application.Notifications;
using IPop.Application.Sja;
using IPop.Application.Settings;
using IPop.Infrastructure.Settings;
using IPop.Application.Email;
using IPop.Infrastructure.Email;
using IPop.Application.Attachments;
using IPop.Infrastructure.Attachments;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);
// No "Server: Kestrel" fingerprint (pentest).
builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);

// Local-only secrets (NAS service account). Git-ignored, optional, and loaded last so it wins over
// the committed appsettings files. In production these come from environment variables instead.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

builder.Services.AddOpenApi();

// Container/cluster switches (all default to today's behaviour on the Windows host):
// Workers:Outbound=false stops everything that reaches people or other systems (mail, push, iDesk, HRIS),
// for a test cluster running on a copy of the prod database. Workers:OpsHealth=false hands disk/backup
// alerts to the cluster's own monitoring.
var outboundWorkers = builder.Configuration.GetValue("Workers:Outbound", true);
var opsHealthWorker = builder.Configuration.GetValue("Workers:OpsHealth", true);
builder.Services.AddSingleton<IPop.Infrastructure.Rbac.PermissionCache>();
builder.Services.AddSingleton<IPop.Infrastructure.Rbac.RbacChangeInterceptor>();
// Pool size / wait can be raised per environment without editing the secret that holds the connection string
// (cluster: Database__MaxPoolSize=150, Database__PoolTimeoutSeconds=15 — PostgreSQL there allows 200). The k3s load
// test exhausted the default pool (100, 5 s wait) and every request failed at once instead of queueing briefly.
var ipopDb = new Npgsql.NpgsqlConnectionStringBuilder(builder.Configuration.GetConnectionString("IPopDb"));
if (builder.Configuration.GetValue<int?>("Database:MaxPoolSize") is { } maxPool) ipopDb.MaxPoolSize = maxPool;
if (builder.Configuration.GetValue<int?>("Database:PoolTimeoutSeconds") is { } poolWait) ipopDb.Timeout = poolWait;
// Optional automatic statement preparation. Leave disabled unless a bounded load comparison confirms benefit
// and database memory headroom; a single EXPLAIN planning time does not establish aggregate CPU attribution.
if (builder.Configuration.GetValue<int?>("Database:MaxAutoPrepare") is { } autoPrepare) ipopDb.MaxAutoPrepare = autoPrepare;
builder.Services.AddDbContext<IPopDbContext>((sp, o) =>
    o.UseNpgsql(ipopDb.ConnectionString)
     .AddInterceptors(sp.GetRequiredService<IPop.Infrastructure.Rbac.RbacChangeInterceptor>())
     .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)));
// Keys live in the database. Their isolation name defaults to the content root path, which differs between
// the old Windows host and the container (/data); DataProtection:ApplicationName pins the old one so
// existing protected data (OIDC signing keys, media tickets) still opens after a move.
var dataProtection = builder.Services.AddDataProtection().PersistKeysToDbContext<IPopDbContext>();
if (builder.Configuration["DataProtection:ApplicationName"] is { Length: > 0 } dpName) dataProtection.SetApplicationName(dpName);
// The key ring sits in the same database as what it protects (users' NAS passwords, SMTP password, OIDC signing
// keys), so a database dump - the nightly backup included - could decrypt all of it. With a certificate configured
// (a PFX kept OUTSIDE the database: k8s secret / host file) newly created keys are encrypted with it; keys created
// before stay readable (they protect existing data) until they expire or are rotated. Off when not configured.
if (builder.Configuration["DataProtection:KeyCertificatePath"] is { Length: > 0 } certPath && File.Exists(certPath))
{
    var keyCert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(certPath,
        builder.Configuration["DataProtection:KeyCertificatePassword"],
        System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.EphemeralKeySet);
    dataProtection.ProtectKeysWithCertificate(keyCert).UnprotectKeysWithAnyCertificate(keyCert);
}

IPop.Api.AuthServices.AddIPopAuth(builder.Services, builder.Configuration);   // hasher, tokens, AuthWorkflow, throttles
builder.Services.AddScoped<IPop.Application.Auth.IPasswordReset, IPop.Infrastructure.Auth.PasswordResetService>();
// Forgot/reset password are anonymous: 5 requests per IP per 15 minutes.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Placing calls: ten per minute per signed-in user (NIK), so nobody can ring-spam a colleague.
    o.AddPolicy(IPop.Api.Endpoints.CallEndpoints.CallRateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
    // Mail tags (create/rename/delete): 60 writes per signed-in user per minute.
    o.AddPolicy(IPop.Api.Endpoints.MailTagEndpoints.RateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
    IPop.Api.Endpoints.MeetingInviteEndpoints.AddRateLimit(o);
    // Browser error reports (js/client-error.js): anonymous, 30 per client address per minute.
    IPop.Api.Endpoints.ClientErrorEndpoints.AddRateLimit(o);
    // An open /notifications list asking which of its rows still exist: 120 per signed-in user per minute.
    IPop.Api.Endpoints.NotificationGatewayEndpoints.AddExistingRateLimit(o);
    // Outside systems that publish notifications: 600 calls per address per minute, before their secret is checked.
    IPop.Api.Endpoints.NotificationGatewayEndpoints.AddClientRateLimit(o);
    o.AddPolicy("auth-reset", http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(15) }));
    // Call toast "Tolak" is anonymous (signed token); cap it per IP.
    o.AddPolicy("push-action", http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));
    IPop.Api.Endpoints.PushEndpoints.AddTabRateLimit(o);
    // Link previews make the server fetch the web: 60 lookups per user per minute.
    o.AddPolicy(IPop.Api.Endpoints.LinkPreviewEndpoints.RateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
    // Signed preview images are anonymous (<img>); cap per client address.
    o.AddPolicy(IPop.Api.Endpoints.LinkPreviewEndpoints.ImageRateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 240, Window = TimeSpan.FromMinutes(1) }));
    // The Hub gate + access requests from shared links (BIGIS 68 review): 30 per signed-in user per minute.
    o.AddPolicy(IPop.Api.Endpoints.HubPeopleEndpoints.AccessRateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));
    // Chat attachment uploads: 30 requests per signed-in user per minute.
    o.AddPolicy(IPop.Api.Endpoints.ChatEndpoints.UploadRateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));
    // Remote help connects (BIGIS #8): 20 per helper per minute on top of the per-PC password lockout.
    o.AddPolicy(IPop.Api.Endpoints.RemoteEndpoints.ConnectRateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
    // Notifier log uploads (remote help start + end): 2 per signed-in user per minute (review H3).
    o.AddPolicy(IPop.Api.Notifier.NotifierDeviceLogs.RateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("nik")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 2, Window = TimeSpan.FromMinutes(1) }));
    // NAS credential checks: 5 DSM sign-ins per user per 10 minutes (BIGIS #55, DSM Auto Block counts per IP).
    o.AddPolicy(IPop.Api.Endpoints.FileCredentialLimits.Policy, IPop.Api.Endpoints.FileCredentialLimits.Partition);
    // iDesk webhook is anonymous (HMAC-signed); iDesk itself sends at most 120/min.
    o.AddPolicy(IPop.Api.Endpoints.TicketEndpoints.WebhookRateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) }));
    // iDesk's presence lookup: one iDesk event can reach many people at once, so more room than the webhook (iDesk fails open on 429).
    o.AddPolicy(IPop.Api.Endpoints.IdeskPresenceEndpoint.RateLimitPolicy, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 600, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddScoped<IPermissionEvaluator>(sp => new PermissionEvaluator(sp.GetRequiredService<IPopDbContext>(), sp.GetRequiredService<IPop.Infrastructure.Rbac.PermissionCache>()));
// Up to 2 s random pause before a stored-credential NAS sign-in when others to that NAS are under way: after a restart, re-logins spread out
// instead of hitting each NAS together (BIGIS #55 D). Sessions stay in memory only, never Redis.
builder.Services.AddSingleton(sp => new SynologySessionCache(maxLoginJitter: TimeSpan.FromSeconds(2),
    brake: NasBrakeOptions.From(sp.GetRequiredService<IConfiguration>())));   // Files:NasBrake (default 6 per 5 min)
builder.Services.AddScoped<IFileAccessService, FileAccessService>();
builder.Services.AddScoped<FilePlacement>(); // conflict-safe move/copy/restore/upload (audit item 62, B-4/B-5/B-9)
builder.Services.AddSingleton<IPop.Infrastructure.Files.AttachmentFileCache>();
builder.Services.AddSingleton<ChatFileCache>();
builder.Services.AddSingleton<IPop.Infrastructure.Files.PreviewCache>();
builder.Services.AddScoped<ISettings, DbSettings>();

var smtp = SmtpOptions.Bind(builder.Configuration);
builder.Services.AddSingleton(smtp);
// Admin › Email (DB) overrides the file; the sender re-reads it per send, so no restart.
builder.Services.AddScoped<SmtpSettingsStore>();
builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();
builder.Services.AddSingleton<EmailFailureAlerts>();
builder.Services.AddScoped<IEmailQueue, DbEmailQueue>();
// Email:Outbox (validated at startup): batch, concurrency, mails/minute. Conservative defaults; see EmailOutboxOptions.
var emailOutbox = EmailOutboxOptions.Bind(builder.Configuration);
builder.Services.AddSingleton(emailOutbox);
builder.Services.AddSingleton(new EmailSendPacer(emailOutbox.MaxPerMinute));
builder.Services.AddScoped<EmailOutboxProcessor>();
if (outboundWorkers) builder.Services.AddHostedService<EmailOutboxWorker>();
// Requests over 1 s land in logs/slow-requests.log (see SlowRequestLog).
// Single-replica / per-process upload budget; reservations and legacy uploads share this singleton.
builder.Services.AddSingleton<IPop.Api.Diagnostics.UploadAdmissionService>(sp =>
    new(sp.GetRequiredService<IConfiguration>(), TimeProvider.System));
builder.Services.AddSingleton<IPop.Api.Diagnostics.SlowRequestLog>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<IPop.Api.Diagnostics.SlowRequestLog>());
// Reuses Synology:ServiceAccount + Synology:{Area}Folder when no "Attachments" section exists;
// attachment-files/ under ContentRoot is the local fallback (like chat-files/ and mail-files/).
builder.Services.AddSingleton(AttachmentOptions.Bind(builder.Configuration,
    Path.Combine(builder.Environment.ContentRootPath, "attachment-files")));
builder.Services.AddSingleton<AttachmentSession>();
builder.Services.AddScoped<IAttachmentStore, SynologyAttachmentStore>();
builder.Services.AddScoped<OfficeOptions>(_ => new OfficeOptions
{
    SofficePath = builder.Configuration["Office:SofficePath"] ?? "soffice",
    TempDirectory = builder.Configuration["Office:TempDirectory"] ?? Path.GetTempPath(),
});
// No client-wide timeout: the gateway gives API calls 100 s and file transfers (500 MB mail
// attachments) 30 min itself, per request.
// NAS TLS: a pinned public key per host (Synology:CertificatePins), else a normal chain check - never "accept any".
var nasPins = new IPop.Infrastructure.Files.NasCertificatePins(builder.Configuration);
builder.Services.AddSingleton(nasPins);
builder.Services.AddHttpClient<ISynologyGateway, HttpSynologyGateway>(c => c.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => HttpSynologyGateway.CreateHandler(nasPins));

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        // SignalR browser clients can't set headers on the websocket handshake, so they send the JWT as
        // ?access_token=. Lift it onto the request here — only for the paths QueryTokenRule allows (/hubs).
        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                var token = ctx.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) && IPop.Api.QueryTokenRule.Allows(ctx.HttpContext.Request.Path))
                    ctx.Token = token;
                return Task.CompletedTask;
            },
            OnTokenValidated = async ctx =>
            {
                var sub = ctx.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                          ?? ctx.Principal?.FindFirst("sub")?.Value;
                if (!Guid.TryParse(sub, out var userId)) { ctx.Fail("no subject"); return; }
                Guid? family = Guid.TryParse(ctx.Principal!.FindFirst(AccessTokenGuard.SessionClaim)?.Value, out var f) ? f : null;
                var db = ctx.HttpContext.RequestServices.GetRequiredService<IPopDbContext>();
                AccessCheck check;
                try { check = await AccessTokenGuard.CheckAsync(db, userId, family, DateTime.UtcNow, ctx.HttpContext.RequestAborted); }
                catch (OperationCanceledException) when (ctx.HttpContext.RequestAborted.IsCancellationRequested)
                {
                    // The browser left mid-request (page closed): nobody is signed in and nobody reads the answer. Rethrowing would
                    // only make the handler log an error.
                    ctx.Fail("request aborted");
                    return;
                }
                switch (check)
                {
                    case AccessCheck.Rejected:
                        ctx.Fail("session revoked, account locked or deactivated");
                        break;
                    case AccessCheck.MustChangePassword:
                        ((System.Security.Claims.ClaimsIdentity)ctx.Principal.Identity!)
                            .AddClaim(new System.Security.Claims.Claim(AccessTokenGuard.PasswordChangeClaim, "1"));
                        break;
                }
            }
        };
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"] ?? "ipop",
            ValidAudience = builder.Configuration["Jwt:Audience"] ?? "ipop",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(
                builder.Configuration["Jwt:Key"] ?? throw new InvalidOperationException("Jwt:Key is required"))),
            ClockSkew = TimeSpan.Zero,
        };
    });
builder.Services.AddAuthorization(o =>
    o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
IPop.Api.CoreServices.AddIPopCoreServices(builder.Services);   // IMemoryCache etc.: needed with or without Oidc:Enabled
IPop.Api.Sso.SsoSetup.AddIPopSso(builder.Services, builder.Configuration);

// Dev-only CORS: Blazor WASM dev server runs on 5103, API on 5083 (spec §6 wiring).
// ponytail: deployment consolidates to single origin — drop this policy then.
var webOrigins = builder.Configuration.GetSection("Cors:WebOrigins").Get<string[]>()
    ?? new[] { "http://localhost:5103", "https://localhost:5103" };
builder.Services.AddCors(o => o.AddPolicy("web-dev", p => p
    .WithOrigins(webOrigins)
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials().WithExposedHeaders("Retry-After", "X-Hub-Note")));

var redisConnection = builder.Configuration.GetConnectionString("Redis")
    ?? throw new InvalidOperationException("ConnectionStrings:Redis is required");
builder.Services.AddSingleton<IPop.Api.Realtime.SessionConnections>();
builder.Services.AddHostedService<IPop.Api.Realtime.SessionConnectionsWorker>();   // lock / revoked session = connections closed
builder.Services.AddSignalR(o => Microsoft.AspNetCore.SignalR.HubOptionsExtensions.AddFilter<IPop.Api.Realtime.SessionConnections>(o))
    .AddHubOptions<IPop.Api.Notes.NotesHub>(o => o.MaximumReceiveMessageSize = 768 * 1024)
    .AddStackExchangeRedis(
        redisConnection,
        options => { options.Configuration.ChannelPrefix = RedisChannel.Literal("ipop-chat"); });
builder.Services.AddSingleton<IRealtime, HubRealtime>();
builder.Services.AddScoped<IBadgeProvider, IPop.Infrastructure.Badges.ChatBadgeProvider>();
builder.Services.AddScoped<IBadgeProvider, IPop.Infrastructure.Badges.MailBadgeProvider>();
builder.Services.AddScoped<IBadgeProvider, IPop.Infrastructure.Badges.NotificationBadgeProvider>();
builder.Services.AddScoped<IBadgeProvider, IPop.Infrastructure.Badges.NewsBadgeProvider>();
builder.Services.AddScoped<IBadgeProvider, IPop.Infrastructure.Badges.CallsBadgeProvider>();
builder.Services.AddScoped<IBadgeProvider, IPop.Infrastructure.Badges.TicketsBadgeProvider>();
builder.Services.AddScoped<IBadgeProvider, IPop.Infrastructure.Hub.HubBadgeProvider>();
builder.Services.AddSingleton<PresenceBroadcaster>();
builder.Services.AddSingleton<PresenceConnections>();
builder.Services.AddSingleton<PresenceDevices>();
builder.Services.AddSingleton<PresenceSweepSignal>();
builder.Services.AddSingleton<IDirectoryChangeNotifier, DirectoryChangeNotifier>();
builder.Services.AddSingleton<IAuditChangeNotifier, AuditChangeNotifier>();
builder.Services.AddHostedService<PresenceSweepWorker>();

// Background service safety: an unhandled exception in background workers must not crash the whole host
builder.Services.Configure<HostOptions>(options =>
{
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
    // k8s sends SIGTERM and waits terminationGracePeriodSeconds (45 s); leave room after the host's own stop.
    options.ShutdownTimeout = TimeSpan.FromSeconds(25);
});
// ...but a worker that dies must not go unnoticed: logged + /healthz/workers fails -> liveness restarts the pod.
builder.Services.AddSingleton<IPop.Api.Diagnostics.WorkerWatchdog>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<IPop.Api.Diagnostics.WorkerWatchdog>());

// Chat module
builder.Services.AddScoped<IChatService, ChatService>();
builder.Services.AddScoped<IPop.Application.Approval.IApprovalService, IPop.Infrastructure.Approval.ApprovalService>();
builder.Services.AddScoped<IPop.Infrastructure.Approval.ApprovalService>();
builder.Services.AddScoped<IPop.Infrastructure.Approval.TreePlanner>();
builder.Services.AddScoped<IPop.Infrastructure.Approval.ApprovalImport>();
builder.Services.AddScoped<IChatNotifier, ChatNotifier>();
builder.Services.AddScoped<IStickerService, IPop.Infrastructure.Chat.StickerService>();
builder.Services.AddScoped<INotificationGateway, NotificationGateway>();
builder.Services.AddHostedService<ChatAttachmentGcWorker>();
builder.Services.AddHostedService<IPop.Api.Notifier.RemoteSweepWorker>();
builder.Services.AddHostedService<IPop.Infrastructure.Mail.MailAttachmentGcWorker>();
builder.Services.AddHostedService<IPop.Infrastructure.Notes.NotesTrashWorker>();
if (outboundWorkers) builder.Services.AddHostedService<IPop.Infrastructure.Notes.NotesReminderWorker>();
if (outboundWorkers) builder.Services.AddHostedService<IPop.Infrastructure.Notes.NotesRecurrenceWorker>();
builder.Services.AddHostedService<IPop.Api.Notes.NotesEvictionBus>();
builder.Services.AddHostedService<IPop.Api.Chat.ChatRemovalBus>();
builder.Services.AddHostedService<ChatMentionNotifyWorker>();
builder.Services.AddHostedService<IPop.Infrastructure.Projects.TaskReminderWorker>();
builder.Services.AddHostedService<IPop.Infrastructure.Projects.ProjectAutomationWorker>();
builder.Services.AddHostedService<IPop.Infrastructure.Projects.DeletedTaskPurgeWorker>();
builder.Services.AddHostedService<IPop.Infrastructure.Projects.TimerAutoStopWorker>();
builder.Services.AddHostedService<IPop.Infrastructure.Meetings.MeetingReminderWorker>();
builder.Services.AddScoped<IPop.Application.MeetingRooms.IMeetingRoomService, IPop.Infrastructure.MeetingRooms.MeetingRoomService>();
builder.Services.AddScoped<IPop.Application.MeetingRooms.IRoomBookingWriter, IPop.Api.MeetingRooms.RoomMeetingCreator>();
builder.Services.AddScoped<IPop.Infrastructure.MeetingRooms.MeetingInvites>();
builder.Services.AddScoped<IPop.Infrastructure.MeetingRooms.MeetingRings>();
builder.Services.AddScoped<IPop.Application.Notifications.IMeetingRings>(sp => sp.GetRequiredService<IPop.Infrastructure.MeetingRooms.MeetingRings>());
builder.Services.AddScoped<IPop.Api.MeetingRooms.MeetingRingSignal>();
builder.Services.AddScoped<IPop.Application.Notifications.IMeetingRingAnswers>(sp => sp.GetRequiredService<IPop.Api.MeetingRooms.MeetingRingSignal>());
builder.Services.AddScoped<IPop.Application.MeetingRooms.IMeetingLinkService, IPop.Infrastructure.MeetingRooms.MeetingLinkService>();
// Wrong passcode counts (5 / 5 min per user, shared by links, Meeting ID form and room passcode sheet), in memory: one
// API instance, resets on restart.
builder.Services.AddSingleton<IPop.Infrastructure.MeetingRooms.RoomPasswordLimiter>();
var meetingMedia = new IPop.Infrastructure.MeetingRooms.MeetingRoomMedia(builder.Configuration);
// Explicit deployment identity, independent of ASP.NET environment (production also uses Development).
IPop.Infrastructure.MeetingRooms.MeetingRoomMedia.ValidateDeployment(builder.Configuration);
builder.Services.AddSingleton(meetingMedia);
// When each hall room was last empty (overrun rule) + last metadata written; in memory, starts "empty at app start".
builder.Services.AddSingleton<IPop.Infrastructure.MeetingRooms.RoomOccupancyTracker>();
// Who is inside, shared for 2 s between viewers of the room list; nothing else reads it.
builder.Services.AddSingleton<IPop.Infrastructure.MeetingRooms.RoomPeopleCache>();
builder.Services.AddSingleton<IPop.Infrastructure.MeetingRooms.RecorderLoad>();
// Meeting rooms 6–10 stay closed until the load test passes: anything but "true" keeps the five rooms.
IPop.Application.Hall.HallBooking.TenRoomsOpen =
    bool.TryParse(builder.Configuration[IPop.Application.Hall.HallBooking.TenRoomsKey], out var tenRooms) && tenRooms;
builder.Services.AddScoped<IPop.Application.MeetingRooms.IMeetingRecordingService, IPop.Infrastructure.MeetingRooms.MeetingRecordingService>();
builder.Services.AddSingleton<IPop.Infrastructure.MeetingRooms.MeetingChatRateLimiter>();
builder.Services.AddScoped<IPop.Application.MeetingRooms.IMeetingChatService, IPop.Infrastructure.MeetingRooms.MeetingChatService>();
builder.Services.AddScoped<IPop.Infrastructure.MeetingRooms.RecordingFileCache>();
// Recording file tickets: HMAC key HKDF-derived from Jwt:Key with its own purpose label (never the JWT key itself).
builder.Services.AddSingleton(new IPop.Infrastructure.MeetingRooms.RecordingTicketSigner(
    builder.Configuration["Jwt:Key"] ?? throw new InvalidOperationException("Jwt:Key is required")));
builder.Services.AddHostedService<IPop.Infrastructure.MeetingRooms.MeetingRecordingWorker>();
// Every 30 s: removes people no longer allowed in a hall room (booking ended / next booking / removed attendee) and keeps the room's booking metadata fresh.
builder.Services.AddHostedService<IPop.Infrastructure.MeetingRooms.MeetingRoomBookingWorker>();
// Every 10 min: meeting chat older than 30 days after the meeting, and picture files of deleted messages.
builder.Services.AddHostedService<IPop.Infrastructure.MeetingRooms.MeetingChatCleanup>();
// Someone taken off a running meeting goes out at once, and again whenever their old LiveKit token brings them back.
builder.Services.AddHostedService<IPop.Infrastructure.MeetingRooms.MeetingRemovalGuard>();

// Mail module
builder.Services.AddScoped<IMailService, MailService>();
builder.Services.Configure<IPop.Application.Chat.ChatPrivacyOptions>(builder.Configuration.GetSection("Chat"));   // Chat:HideNik (default on), see ChatNikFilter
builder.Services.Configure<IPop.Application.Mail.MailPrivacyOptions>(builder.Configuration.GetSection("Mail"));   // Mail:HideNik, see MailNikFilter
builder.Services.AddScoped<IPop.Infrastructure.Mail.MailTagManager>();
// Images pasted into mail bodies live in the attachment store (area "mail"); readable by the mail's participants.
builder.Services.AddScoped<IAttachmentAccessPolicy, IPop.Infrastructure.Mail.MailAttachmentPolicy>();

// Calls module (1:1 P2P WebRTC signaling; LiveKit tokens are for meetings only)
builder.Services.AddSingleton<IPop.Application.Calls.ILiveKitTokenService, IPop.Infrastructure.Calls.LiveKitTokenService>();
builder.Services.AddScoped<IPop.Application.Calls.ICallService, IPop.Infrastructure.Calls.CallService>();
builder.Services.AddSingleton<IPop.Api.Calls.CallConnections>();
// iPop Notifier: release channels (pilot → all) and the "new version" signal to running apps.
builder.Services.AddSingleton<IPop.Api.Notifier.NotifierReleases>();
builder.Services.AddHostedService<IPop.Api.Notifier.NotifierReleaseWatcher>();
builder.Services.AddHostedService<IPop.Api.Calls.CallRingTimeoutWorker>();
builder.Services.AddHostedService<IPop.Api.Calls.CallReaperWorker>();

// Projects module
builder.Services.AddScoped<IPop.Application.Projects.IProjectService, IPop.Infrastructure.Projects.ProjectService>();
builder.Services.AddScoped<IPop.Application.Projects.IProjectChecklistItems, IPop.Infrastructure.Projects.ProjectService>();
builder.Services.AddScoped<IPop.Application.Projects.IProjectFieldService, IPop.Infrastructure.Projects.ProjectFieldService>();
builder.Services.AddScoped<IPop.Application.Projects.IProjectStatusService, IPop.Infrastructure.Projects.ProjectStatusService>();
builder.Services.AddScoped<IPop.Application.Projects.IProjectStatusSetService, IPop.Infrastructure.Projects.ProjectStatusSetService>();
builder.Services.AddScoped<IPop.Application.Projects.IPortfolioService, IPop.Infrastructure.Projects.PortfolioService>();
builder.Services.AddScoped<IPop.Application.Projects.ITaskFileService, IPop.Infrastructure.Projects.TaskFileService>();
builder.Services.AddScoped<IPop.Application.Projects.IMyWorkService, IPop.Infrastructure.Projects.MyWorkService>();
builder.Services.AddScoped<IPop.Application.Projects.IProjectFormService, IPop.Infrastructure.Projects.ProjectFormService>();
builder.Services.AddScoped<IPop.Application.Projects.IProjectCloseService, IPop.Infrastructure.Projects.ProjectCloseService>();
builder.Services.AddScoped<IPop.Application.Projects.IProjectAutomationService, IPop.Infrastructure.Projects.ProjectAutomationService>();
builder.Services.AddScoped<IPop.Application.Projects.IProjectOverviewService, IPop.Infrastructure.Projects.ProjectOverviewService>();
builder.Services.AddScoped<IPop.Application.Projects.IGanttService, IPop.Infrastructure.Projects.GanttService>();
builder.Services.AddScoped<IPop.Application.Projects.IMilestoneService, IPop.Infrastructure.Projects.MilestoneService>();
builder.Services.AddScoped<IPop.Application.Projects.IProjectTemplateService, IPop.Infrastructure.Projects.ProjectTemplateService>();
builder.Services.AddScoped<IAttachmentAccessPolicy, IPop.Infrastructure.Projects.ProjectsAttachmentPolicy>();
builder.Services.AddScoped<IPop.Application.Projects.IProjectTimeService, IPop.Infrastructure.Projects.ProjectTimeService>();

builder.Services.AddScoped<INotificationGatewayService, NotificationGatewayService>();
builder.Services.AddScoped<INotificationNeeds, NotificationNeeds>();
builder.Services.AddSingleton(new NotificationOptions(
    builder.Configuration.GetValue("Notifications:ImportantOnlyAuto", false), builder.Configuration.GetValue("Notifications:HideContentAllModules", false)));
// Real-time notification push (SignalR) — broadcaster impl + hub registered with hubs below.
builder.Services.AddSingleton<IPop.Application.Notifications.INotificationRealtimeBroadcaster, IPop.Api.Notifications.NotificationBroadcaster>();
// Web Push → Windows toasts. No VAPID keys (Push:VapidPublicKey/PrivateKey) = push off, fail-closed.
var push = IPop.Infrastructure.Notifications.Push.PushOptions.Bind(builder.Configuration);
builder.Services.AddSingleton(push);
if (push.IsConfigured)
    builder.Services.AddSingleton<IPop.Infrastructure.Notifications.Push.IWebPushTransport, IPop.Infrastructure.Notifications.Push.WebPushTransport>();
else
    builder.Services.AddSingleton<IPop.Infrastructure.Notifications.Push.IWebPushTransport, IPop.Infrastructure.Notifications.Push.DisabledWebPushTransport>();
// Native Android app → FCM HTTP v1 (Fcm section: ProjectId, ServiceAccountPath, ApplicationId, ApiKey, SenderId). Missing = off.
var fcm = IPop.Infrastructure.Notifications.Push.FcmOptions.Bind(builder.Configuration);
builder.Services.AddSingleton(fcm);
if (fcm.IsConfigured)
    builder.Services.AddSingleton<IPop.Infrastructure.Notifications.Push.INativePushTransport, IPop.Infrastructure.Notifications.Push.FcmTransport>();
else
    builder.Services.AddSingleton<IPop.Infrastructure.Notifications.Push.INativePushTransport, IPop.Infrastructure.Notifications.Push.DisabledNativePushTransport>();
builder.Services.AddSingleton<IPop.Infrastructure.Notifications.Push.PushQueue>();
builder.Services.AddSingleton<IPop.Infrastructure.Notifications.Push.PushGate>();
builder.Services.AddSingleton<IPop.Infrastructure.Notifications.Push.IDesktopToastSink, IPop.Api.Notifications.DesktopToastSink>();
builder.Services.AddScoped<IPop.Infrastructure.Notifications.Push.PushDispatcher>();
if (outboundWorkers) builder.Services.AddHostedService<IPop.Infrastructure.Notifications.Push.PushWorker>();
if (outboundWorkers) builder.Services.AddHostedService<NotificationDigestWorker>();

// News & Memos module (single table with type enum: news/announcement/memo)
builder.Services.AddScoped<IPop.Application.News.INewsService, IPop.Infrastructure.News.NewsService>();
builder.Services.AddScoped<IPop.Application.News.INewsComposerService, IPop.Infrastructure.News.NewsComposerService>();
builder.Services.AddHostedService<IPop.Infrastructure.News.NewsComposerScheduleWorker>();
builder.Services.AddSingleton(new IPop.Infrastructure.News.NewsComposerMediaOptions
{
    LocalRoot = Path.Combine(builder.Environment.ContentRootPath, "news-composer-media")
});
builder.Services.AddScoped<IPop.Application.News.INewsComposerMediaService, IPop.Infrastructure.News.NewsComposerMediaService>();
// 24h GC of unreferenced composer media; all safety lives in the service, this is only the schedule.
builder.Services.AddHostedService<IPop.Infrastructure.News.NewsComposerMediaCleanupWorker>();
builder.Services.AddScoped<IPop.Application.News.INewsPublicationHooks>(sp =>
    (IPop.Infrastructure.News.NewsService)sp.GetRequiredService<IPop.Application.News.INewsService>());
// news-videos/ under ContentRoot holds the streaming copies; the NAS keeps the archive.
builder.Services.AddSingleton(new IPop.Infrastructure.News.NewsVideoOptions { LocalRoot = Path.Combine(builder.Environment.ContentRootPath, "news-videos") });
builder.Services.AddScoped<IPop.Application.News.INewsVideoService, IPop.Infrastructure.News.NewsVideoService>();
builder.Services.AddScoped<IAttachmentAccessPolicy, IPop.Infrastructure.News.NewsAttachmentPolicy>();
builder.Services.AddScoped<IAttachmentAccessPolicy, IPop.Api.Endpoints.RemoteMediaPolicy>();

// Notes module (Notion-like pages, Yjs co-editing over /hubs/notes)
builder.Services.AddScoped<IPop.Application.Notes.INoteService, IPop.Infrastructure.Notes.NoteService>();
builder.Services.AddScoped<IAttachmentAccessPolicy, IPop.Infrastructure.Notes.NotesAttachmentPolicy>();
builder.Services.AddScoped<IPop.Infrastructure.Notes.NoteFilePreviewService>();

// ICT tickets via iDesk (IDesk:ClientSecret >= 32 chars, else fail closed: create 503, webhook 503).
builder.Services.AddSingleton(IPop.Infrastructure.Tickets.IdeskOptions.Bind(builder.Configuration));
builder.Services.AddSingleton<IPop.Infrastructure.Tickets.TicketModuleCache>();
builder.Services.AddHttpClient<IPop.Application.Tickets.IIdeskClient, IPop.Infrastructure.Tickets.HttpIdeskClient>();
// Asked up to 10 times a second by MeetingRemovalGuard: no log lines per request (failures are logged by the callers).
builder.Logging.AddFilter("System.Net.Http.HttpClient.ILiveKitRoomAdmin", LogLevel.Warning);
builder.Services.AddHttpClient<IPop.Infrastructure.Calls.ILiveKitRoomAdmin, IPop.Infrastructure.Calls.LiveKitRoomAdmin>(c => c.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddHttpClient<IPop.Infrastructure.Calls.ILiveKitEgress, IPop.Infrastructure.Calls.LiveKitEgress>(c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddScoped<IPop.Infrastructure.Tickets.IdeskCalendarSync>();
builder.Services.AddScoped<IPop.Application.Tickets.ITicketService>(sp => new IPop.Infrastructure.Tickets.TicketService(
    sp.GetRequiredService<IPop.Infrastructure.Persistence.IPopDbContext>(), sp.GetRequiredService<IPop.Application.Tickets.IIdeskClient>(),
    sp.GetRequiredService<IPop.Infrastructure.Tickets.TicketModuleCache>(), sp.GetRequiredService<IPop.Application.Notifications.INotificationGatewayService>(),
    sp.GetRequiredService<IPop.Application.Realtime.IRealtime>(), sp.GetRequiredService<ILogger<IPop.Infrastructure.Tickets.TicketService>>(),
    sp.GetRequiredService<IPop.Infrastructure.Tickets.IdeskCalendarSync>(),
    sp.GetService<IPop.Infrastructure.Notifications.Push.IDesktopToastSink>(), sp.GetRequiredService<IPop.Application.Notifications.INotificationNeeds>()));
if (outboundWorkers) builder.Services.AddHostedService<IPop.Infrastructure.Tickets.TicketOutboxWorker>();
if (outboundWorkers) builder.Services.AddHostedService<IPop.Infrastructure.Tickets.TicketReconcileWorker>();
if (outboundWorkers) builder.Services.AddHostedService<IPop.Infrastructure.Tickets.IdeskCalendarWorker>();
builder.Services.AddExternalCalendar(builder.Configuration, outboundWorkers); // MDaemon/Google + ICS feed (#110)

// The Hub — private cross-department topics (docs/superpowers/specs/2026-11-21-the-hub-design.md, BIGIS 68).
builder.Services.AddScoped<IPop.Infrastructure.Hub.HubCore>();
builder.Services.AddScoped<IPop.Infrastructure.Hub.HubTopicBuilder>();
builder.Services.AddScoped<IPop.Application.Hub.IHubService, IPop.Infrastructure.Hub.HubService>();
builder.Services.AddScoped<IPop.Application.Hub.IHubResolutionService, IPop.Infrastructure.Hub.HubResolutionService>();
builder.Services.AddScoped<IPop.Application.Hub.IHubPeopleService, IPop.Infrastructure.Hub.HubPeopleService>();
builder.Services.AddScoped<IAttachmentAccessPolicy, IPop.Infrastructure.Hub.HubAttachmentPolicy>();
if (outboundWorkers) builder.Services.AddHostedService<IPop.Infrastructure.Hub.HubReminderWorker>();

builder.Services.AddScoped<IHrisSyncService, HrisSyncService>();
// Adapter by config (spec §4): Production → HttpHrisGateway (Polly), otherwise JSON file.
if (builder.Configuration["Hris:Mode"] == "Production")
    builder.Services.AddHttpClient<IHrisGateway, HttpHrisGateway>();
else
    builder.Services.AddSingleton<IHrisGateway, JsonHrisGateway>();
if (outboundWorkers) builder.Services.AddHostedService<HrisSyncWorker>();
builder.Services.AddHostedService<MailScheduledDeliveryWorker>();
builder.Services.AddSingleton<MailNotifySignal>();
builder.Services.AddHostedService<MailNotifyWorker>();
builder.Services.AddHostedService<IPop.Infrastructure.Notifications.NotificationRetentionWorker>();
// Hourly: nightly DB backup still succeeding, data drives not filling up → alert admins.
if (opsHealthWorker) builder.Services.AddHostedService<IPop.Infrastructure.Ops.OpsHealthWorker>();
// Every 5 min: files kept on the server while the NAS was down move to the NAS.
builder.Services.AddHostedService(sp => new IPop.Infrastructure.Files.LocalToNasWorker(
    sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<ILogger<IPop.Infrastructure.Files.LocalToNasWorker>>(), builder.Environment.ContentRootPath));
builder.Services.AddHostedService<IPop.Infrastructure.Notifications.NotificationLinkBackfill>();
builder.Services.AddHostedService<NotificationFocusBackfill>();
builder.Services.AddHostedService<IPop.Infrastructure.Files.FileOperationWorker>();
builder.Services.AddHostedService<IPop.Infrastructure.Files.FileOperationRetentionWorker>();
builder.Services.AddHostedService<KeptEditCleanupWorker>();
// Files audit rows are queued by the endpoints and saved in batches, off the folder-open path (audit item 62, F-3).
builder.Services.AddSingleton<IPop.Infrastructure.Files.FileAuditQueue>();
builder.Services.AddSingleton<IPop.Api.Endpoints.BulkZipStore>();
builder.Services.AddHostedService<IPop.Api.Endpoints.BulkZipSweeper>();
builder.Services.AddHostedService<IPop.Infrastructure.Files.FileAuditWriter>();

// Pairing perangkat SJA Notifier lewat NIK (Sja:AppSecret wajib di user-secrets/env).
builder.Services.AddHttpClient<ISjaGateway, HttpSjaGateway>();

// DevExpress Office File API (Word, Excel, PDF, PowerPoint, Skia Cross-Platform)
builder.Services.AddDevExpressDocumentServices();

builder.Services.AddScoped<IPop.Application.Search.ISearchService, IPop.Infrastructure.Search.SearchService>();
// Global search (Ctrl+K): one provider per module, each with its own access rules; searched one request at a time.
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.NavigationSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.DirectorySearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.ProjectSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.TaskSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.NotesSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.ChatSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.MailSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.NewsSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.CalendarSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.TicketSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.FilesSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.CallsSearchProvider>();
builder.Services.AddScoped<IPop.Application.Search.ISearchModuleProvider, IPop.Infrastructure.Search.Providers.NotificationsSearchProvider>();
builder.Services.AddSingleton<IPop.Infrastructure.Dashboard.DashboardSharedCache>();
builder.Services.AddScoped<IPop.Application.Dashboard.IDashboardService, IPop.Infrastructure.Dashboard.DashboardService>();

// Link previews: server-side OpenGraph fetch behind an SSRF guard, signed image proxy.
builder.Services.AddSingleton(IPop.Infrastructure.Links.LinkPreviewOptions.Bind(builder.Configuration));
builder.Services.AddSingleton<IPop.Infrastructure.Links.LinkPreviewCache>();
builder.Services.AddSingleton<IPop.Infrastructure.Links.IDnsResolver, IPop.Infrastructure.Links.SystemDnsResolver>();
builder.Services.AddSingleton(sp => new IPop.Infrastructure.Links.SafeHttpFetcher(sp.GetRequiredService<IPop.Infrastructure.Links.IDnsResolver>()));
// HMAC key is HKDF-derived from Jwt:Key with its own purpose label (never the JWT key itself).
builder.Services.AddSingleton(new IPop.Infrastructure.Links.LinkPreviewImageSigner(builder.Configuration["Jwt:Key"]!));
builder.Services.AddScoped<IPop.Infrastructure.Links.InternalLinkResolver>();
builder.Services.AddScoped<IPop.Infrastructure.Links.LinkPreviewService>();

IPop.Api.Diagnostics.ListCompression.AddListCompression(builder.Services);

var app = builder.Build();

// Unhandled errors answer a bare 500 — never a stack trace, even when an API runs in Development
// (pentest: sanitize framework errors). Sits inside the developer
// exception page, so it catches first.
// Optional client allowlist (pentest H-06): with Security:AllowedClientNetworks set, only those
// networks (the https reverse proxy, this host, Docker) reach the API; LAN browsers go through
// the proxy. Unset = open, as in development.
var allowedNetworks = app.Configuration.GetSection("Security:AllowedClientNetworks").Get<string[]>()?
    .Select(System.Net.IPNetwork.Parse).ToArray() ?? [];
if (allowedNetworks.Length > 0)
{
    app.Use(async (ctx, next) =>
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();
        if (ip is null || !allowedNetworks.Any(n => n.Contains(ip)))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next();
    });
}

IPop.Api.Diagnostics.SlowRequestLog.UseSlowRequestLog(app);

app.UseExceptionHandler(e => e.Run(async ctx =>
{
    // Malformed bodies/parameters keep their 4xx, just without the binder's details.
    var bad = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error as BadHttpRequestException;
    ctx.Response.StatusCode = bad?.StatusCode ?? StatusCodes.Status500InternalServerError;
    await ctx.Response.WriteAsJsonAsync(new { code = bad is null ? "server_error" : "bad_request" });
}));
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});

// "--migrate-only": the cluster's migration Job (one run per release, before the API pods roll).
var migrateOnly = args.Contains("--migrate-only");
if (app.Environment.IsDevelopment() && !migrateOnly) app.MapOpenApi();
if (app.Environment.IsDevelopment() || migrateOnly)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
    await db.Database.MigrateAsync();
    // Reference data + create-only admin bootstrap everywhere; demo data (DevSeed) only in Development.
    // Never resets an existing user: the migrate Job runs on every Argo CD sync of prod.
    await StartupSeed.RunAsync(db, scope.ServiceProvider.GetRequiredService<IPop.Application.Auth.IPasswordHasher>(),
        app.Configuration[AdminBootstrap.PasswordConfigKey], app.Environment.IsDevelopment(), app.Logger);
}
if (migrateOnly)
{
    app.Logger.LogInformation("Database migrated and seeded; exiting (--migrate-only).");
    return;
}
// The startup steps below need the database. During a node failover the API can start before PostgreSQL is
// reachable again; the first query then threw and the process exited (crash loop, measured on staging). Wait
// for the database (up to ~2 min) instead.
for (var attempt = 1; ; attempt++)
{
    using var scope = app.Services.CreateScope();
    try { if (await scope.ServiceProvider.GetRequiredService<IPopDbContext>().Database.CanConnectAsync()) break; }
    catch (Exception ex) when (attempt < 24) { app.Logger.LogWarning("Database not reachable yet ({Error}); retry {Attempt}/24.", ex.GetBaseException().Message, attempt); }
    if (attempt >= 24) break;   // let the next step throw a real error
    await Task.Delay(TimeSpan.FromSeconds(5));
}
{
    using var scope = app.Services.CreateScope();
    await IPop.Infrastructure.MeetingRooms.HallRoomRows.EnsureAsync(
        scope.ServiceProvider.GetRequiredService<IPopDbContext>(), CancellationToken.None, app.Logger);
    await IPop.Infrastructure.MeetingRooms.RoomPasswordBackfill.RunAsync(
        scope.ServiceProvider.GetRequiredService<IPopDbContext>(), DateTime.UtcNow, CancellationToken.None, app.Logger);
}
{
    // One-time move of group photos from chat-files/avatars into the database (no-op afterwards).
    using var scope = app.Services.CreateScope();
    try { await IPop.Api.Endpoints.ChatEndpoints.ImportLocalGroupAvatarsAsync(scope.ServiceProvider.GetRequiredService<IPopDbContext>(), app.Environment.ContentRootPath, CancellationToken.None); }
    catch (Exception ex) { app.Logger.LogWarning(ex, "Group photo import skipped"); }
}

// Behind NPM/Zoraxy/Traefik every request arrives from the proxy, so per-IP rate limits ("forgot password": 5 per
// 15 min), audit logs and session IPs saw one address for the whole company. Take the client address from the
// forwarded headers, but only when the request comes straight from a trusted proxy (Notifier:TrustedProxies).
app.Use((http, next) =>
{
    if (IPop.Api.Notifier.ClientAddress.Of(http, http.RequestServices.GetRequiredService<IConfiguration>()) is { } client
        && System.Net.IPAddress.TryParse(client, out var ip))
        http.Connection.RemoteIpAddress = ip;
    return next(http);
});
app.UseCors("web-dev");
IPop.Api.Diagnostics.ListCompression.UseListCompression(app);   // only endpoints marked CompressList()
// Dev serves http and https side by side (http for LAN browsing, https for calls' microphone);
// redirecting would push http pages onto the self-signed port and break their CORS preflights.
// Behind the cluster ingress TLS ends at the reverse proxy, so Https:Redirect=false there.
if (!app.Environment.IsDevelopment() && app.Configuration.GetValue("Https:Redirect", true)) app.UseHttpsRedirection();
app.UseAuthentication();
// A default/reset password must be replaced before anything else is reachable (the client's
// /set-password redirect alone was bypassable with the token it had already been given).
app.Use(async (http, next) =>
{
    if (http.User.HasClaim(AccessTokenGuard.PasswordChangeClaim, "1")
        && !AccessTokenGuard.AllowedDuringPasswordChange(http.Request.Path)
        && http.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is null
        && (http.Request.Path.StartsWithSegments("/api") || http.Request.Path.StartsWithSegments("/hubs")))
    {
        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        await http.Response.WriteAsJsonAsync(new { code = "password_change_required", message = "Set a new password first." });
        return;
    }
    await next();
});
app.UseAuthorization();
app.UseRateLimiter();
// Admission happens before multipart parsing: excess uploads never occupy temp disk/NAS streams.
app.UseMiddleware<IPop.Api.Diagnostics.UploadAdmissionMiddleware>();

app.MapAuth();
app.MapClientErrors();
app.MapDeviceLink();
app.MapHris();
app.MapAdmin();
app.MapAudit();
app.MapRbac();
app.MapDirectory();
app.MapApproval();
app.MapFiles();
app.MapFileAdmin();
app.MapOnlyOffice();
app.MapKeptEdits();
app.MapChat();
app.MapChatGroupSettings();
// Group photos: random 128-bit file names, served without auth so <img> tags work.
app.MapGet("/api/chat-avatars/{name}", async (string name, IWebHostEnvironment env, IPopDbContext db, CancellationToken ct) =>
{
    if (IPop.Api.Endpoints.ChatEndpoints.GroupAvatarName(name) is not { } key) return Results.NotFound();
    var bytes = await db.ChatGroupAvatars.AsNoTracking().Where(a => a.Name == key).Select(a => a.Content).FirstOrDefaultAsync(ct);
    if (bytes is not null) return Results.File(bytes, "image/jpeg");
    // Older photos not imported yet: still on local disk.
    var path = IPop.Api.Endpoints.ChatEndpoints.GroupAvatarPath(env.ContentRootPath, name);
    return path is not null && File.Exists(path) ? Results.File(path, "image/jpeg", enableRangeProcessing: false) : Results.NotFound();
}).AllowAnonymous();
app.MapStickers();
app.MapCalls();
app.MapUploadAdmission();
app.MapMail();
app.MapMailGroups();
app.MapMailInlineImages();
app.MapMailTags();
app.MapMailSettings();
app.MapProjects();
app.MapProjectFields();
app.MapProjectChecklist();
app.MapProjectTime();
app.MapProjectPortfolio();
app.MapMeetings();
app.MapInvitePicker();
app.MapMeetingRooms();
app.MapCalendar();
app.MapCalendarSharing();
app.MapCalendarDelegates();
app.MapCalendarGroupShares();
app.MapCalendarHolidays();
app.MapExternalCalendar();
app.MapNews();
app.MapNewsComposer();
app.MapNewsComposerMedia();
app.MapNewsVideos();
app.MapNotes();
app.MapTickets();
app.MapIdeskNotifierPresence(); // iDesk asks whether a person's Notifier is online (BIGIS 71)
app.MapHub();
app.MapHubResolution();
app.MapHubPeople();
app.MapNotificationGateway();
app.MapPush();
app.MapAndroidRelease();
app.MapPresence();
app.MapDocumentDemo();
app.MapSettings();
app.MapEmailSettings();
app.MapAttachments();
app.MapMediaStream();
app.MapDashboardAndSearch();
app.MapLinkPreview();
app.MapHub<ChatHub>("/hubs/chat").RequireAuthorization();
app.MapHub<IPop.Api.Calls.CallHub>("/hubs/calls").RequireAuthorization();
// Notes edits travel as base64 Yjs updates of up to 512 KB (NoteService.MaxUpdateBytes): the 32 KB SignalR default
// silently dropped every update over ~24 KB (a pasted table), the client retried forever and the edit was lost.
app.MapHub<IPop.Api.Notes.NotesHub>("/hubs/notes", o => o.ApplicationMaxBufferSize = 768 * 1024).RequireAuthorization();
app.MapHub<IPop.Api.Notifications.NotificationHub>("/hubs/notification").RequireAuthorization();
app.MapMe();
app.MapUiPrefs();
app.MapNotifier();
app.MapNotifierApprovals();
app.MapRemote();
app.MapRemoteMachines();
app.MapRemoteAdmin();
IPop.Api.Notifier.NotifierLinkEndpoints.MapNotifierLink(app);
if (IPop.Api.Sso.SsoSetup.Enabled(app.Configuration))
{
    IPop.Api.Sso.SsoEndpoints.MapSso(app, app.Configuration["Oidc:WebBase"] ?? "");
    try { await IPop.Api.Sso.SsoSetup.SeedClientsAsync(app.Services, app.Configuration, CancellationToken.None); }
    catch (Exception ex) { app.Logger.LogWarning(ex, "Sign in with iPop: client registration skipped (database not migrated yet?)"); }
}
app.MapProfile();
// Liveness/readiness for the cluster: process up and database reachable.
app.MapGet("/healthz", async (IPopDbContext db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct) ? Results.Ok(new { status = "ok" }) : Results.StatusCode(StatusCodes.Status503ServiceUnavailable))
    .AllowAnonymous();
// Liveness: the process is up and every background worker still runs. No database call — a database outage must
// not make Kubernetes restart a healthy API (that is what readiness on /healthz is for).
app.MapGet("/healthz/live", (IPop.Api.Diagnostics.WorkerWatchdog watchdog) =>
    watchdog.Dead.Count == 0 ? Results.Ok(new { status = "ok" }) : Results.Json(new { status = "worker_stopped", workers = watchdog.Dead }, statusCode: 503))
    .AllowAnonymous();
app.MapHub<AppHub>("/hubs/app").RequireAuthorization();

// News video posters were not archived to the NAS before 2026-10; copy any missing ones once the
// API is up (best effort, in the background, so startup isn't held up by the NAS).
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
{
    try
    {
        await using var scope = app.Services.CreateAsyncScope();
        if (scope.ServiceProvider.GetRequiredService<IPop.Application.News.INewsVideoService>() is IPop.Infrastructure.News.NewsVideoService svc)
            await svc.ArchiveMissingPostersAsync(CancellationToken.None);
    }
    catch (Exception ex) { app.Logger.LogWarning(ex, "Archiving news video posters at startup failed."); }
}));

app.Run();
