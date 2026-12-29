using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IPop.Application.Calls;
using IPop.Application.Notifications;
using IPop.Application.Notifier;
using IPop.Core.Entities;
using IPop.Core.Presence;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications.Push;

/// What the service worker (wwwroot/sw.js) receives. Kind drives its behaviour:
/// "notif" | "chat" (grouped per room tag) | "call" (sticky, Answer/Decline) | "meeting-ring" (sticky, Join/Decline) | "close" (dismiss Tag) | "test".
/// DeliveryId/JobId identify the outbox rows (diagnostics); Acct is the account binding the
/// service worker compares with the signed-in account before showing anything.
public sealed record PushPayload(
    string Kind, string Title, string Body, string? Url, string Tag,
    bool RequireInteraction = false,
    Guid? CallId = null,
    string? ActionToken = null,
    string? ApiBase = null,
    string? DeliveryId = null,
    string? JobId = null,
    string? Acct = null,
    string? Sender = null,
    Guid? SenderId = null,
    Guid? MessageId = null,
    /// PushSessions.Report / Require: the service worker looks for an open iPop tab first.
    string? TabCheck = null,
    /// NotificationEffects.SoundOf: "none" = the toast shows without sound or vibration. Null = as always.
    string? Sound = null);

/// Web Push from the durable outbox. A <see cref="PushJob"/> is expanded once into one
/// <see cref="PushDelivery"/> per browser; each delivery is sent and retried on its own, and the
/// toast is rebuilt from current data on every attempt so a retry never shows something the
/// user may no longer see (left room, muted, preview off, call already answered). Runs in
/// <see cref="PushWorker"/>, never on a request.
public sealed partial class PushDispatcher(IPopDbContext db, IWebPushTransport transport, IDataProtectionProvider dataProtection,
    ILogger<PushDispatcher> log, IDesktopToastSink? desktop = null, INativePushTransport? native = null,
    IPop.Application.Realtime.IRealtime? realtime = null, NotificationOptions? options = null, PushOptions? settings = null, PushGate? services = null,
    IMeetingRings? meetingRings = null)
{
    private readonly PushOptions push = settings ?? new PushOptions();
    private readonly PushGate gate = services ?? new PushGate();
    private readonly NotificationOptions opts = options ?? NotificationOptions.Default;
    private bool NativeOn => native is { IsConfigured: true };
    private bool AnyOn => transport.IsConfigured || NativeOn;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// Toast actions from the service worker carry this instead of a JWT (it cannot read one).
    public const string CallActionPurpose = "push.call-action";
    public static readonly TimeSpan CallActionLifetime = TimeSpan.FromMinutes(2);

    /// A claimed job/delivery is retaken by any worker once this passes (crash mid-send).
    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private const int Batch = 50;

    public static class Status
    {
        public const string Queued = "queued", Retrying = "retrying", Sending = "sending", Accepted = "accepted",
            Gone = "gone", AuthError = "auth-error", Rejected = "rejected", Expired = "expired",
            Suppressed = "suppressed", Failed = "failed";
        public static bool IsPending(string s) => s is Queued or Retrying or Sending;
    }

    // ── Worker entry points ───────────────────────────────────────────────────

    /// One pass over everything: expand due jobs, then send due deliveries. Returns how much work was done.
    public async Task<int> ProcessAsync(DateTime now, CancellationToken ct)
    {
        var n = await ExpandDueJobsAsync(now, ct);
        n += await SendDueAsync(now, ct);
        return n;
    }

    /// Creates the per-browser rows. Calls diff against earlier rings so each ring/close is queued once.
    internal async Task ExpandAsync(PushJob job, DateTime now, CancellationToken ct)
    {
        // iPop Notifier (desktop app): chat messages have no gateway notification, so their toast goes to the app here,
        // with the same mute/quiet-hours audience as the browser toast. Independent of Web Push being configured.
        var desktopPcs = await DesktopUsersAsync(job, now, ct);
        if (job.Kind == "chat") await ChatHistoryAsync(job, ct);
        if (job.Kind == "call") await MissedCallHistoryAsync(job, ct);
        if (job.Kind == "close") { await ExpandCloseAsync(job, now, ct); return; }
        if (!AnyOn)
        {
            job.LastError = "push-disabled";
            log.LogWarning("Web push is not configured (VAPID); {Kind} job {JobId} produced no Windows toast.", job.Kind, job.Id);
            return;
        }
        if (job.Kind == "call") { await ExpandCallAsync(job, now, ct); return; }
        if (job.Kind == MeetingRingKind) { await ExpandMeetingRingAsync(job, now, ct); return; }

        var audience = await AudienceAsync(job, null, now, ct);
        if (audience is null || audience.Users.Count == 0 || audience.ExpiresAt <= now) return;
        var subs = await db.PushSubscriptions.AsNoTracking().Where(s => audience.Users.Contains(s.UserId))
            .Select(s => new { s.Id, s.UserId, s.Endpoint, s.Label, s.ClientIp, s.SessionFamilyId, s.LastSeenAt }).ToListAsync(ct);
        var live = await PushSessions.LiveAsync(db, subs.ConvertAll(s => new PushSessions.Device(s.Id, s.UserId, s.Endpoint, s.SessionFamilyId, s.LastSeenAt)), now, ct);
        subs.RemoveAll(s => !live.ContainsKey(s.Id));   // before nativeUsers: a signed-out app must not silence the phone's browser
        var nativeUsers = subs.Where(s => NativePush.IsNative(s.Endpoint)).Select(s => s.UserId).ToHashSet();
        var ringing = await WaitForRingAsync(job, audience.Users, now, ct);
        foreach (var s in subs)
        {
            if (!Deliverable(s.Endpoint)) continue;
            // The app shows this on the user's Windows PC already; a browser toast on that same PC would be the same thing twice.
            if (desktopPcs.TryGetValue(s.UserId, out var pcs) && (job.Kind == DigestKind ? NotifierPresence.CoversDigest(s.Label, s.ClientIp, pcs)
                    : NotifierPresence.CoversBrowser(s.Label, s.ClientIp, pcs))) continue;
            // The native Android app owns this user's phone notifications; the phone browser would duplicate them
            // and open the browser on tap.
            if (nativeUsers.Contains(s.UserId) && IsAndroidBrowser(s.Endpoint, s.Label)) continue;
            var row = NewDelivery(job, s.Id, s.UserId, s.Endpoint, audience.Kind, null, audience.ExpiresAt, now);
            if (!NativePush.IsNative(s.Endpoint) && ringing.TryGetValue(s.UserId, out var until)) row.NextAttemptAt = until;
            db.PushDeliveries.Add(row);
        }
    }

    /// Users with the desktop app online, with their PCs. For chat jobs they also get the toast through
    /// <see cref="IDesktopToastSink"/>; for gateway notifications the app already receives them over the notification hub.
    /// Web Push skips only the browsers on those same PCs (<see cref="NotifierPresence"/>); a Notifier that stopped
    /// heartbeating (<see cref="NotifierDevice.OnlineWindow"/>) or was never installed leaves the normal push untouched.
    /// The summary counts only PCs whose app shows it (<see cref="NotifierPresence.ShowsDigestFrom"/>).
    private async Task<Dictionary<Guid, List<NotifierPc>>> DesktopUsersAsync(PushJob job, DateTime now, CancellationToken ct)
    {
        if (job.Kind is not ("chat" or "notif" or DigestKind)) return [];
        var audience = await AudienceAsync(job, null, now, ct);
        if (audience is null || audience.Users.Count == 0 || audience.ExpiresAt <= now) return [];
        var since = now - NotifierDevice.OnlineWindow;
        var users = audience.Users;
        var online = (await db.NotifierDevices.AsNoTracking().Where(d => users.Contains(d.UserId) && d.LastSeenAt >= since)
            .Select(d => new { d.UserId, d.RemoteIp, d.LocalIps, d.AppVersion }).ToListAsync(ct))
            .Where(d => job.Kind != DigestKind || NotifierPresence.ShowsDigest(d.AppVersion))
            .GroupBy(d => d.UserId).ToDictionary(g => g.Key, g => g.Select(d => new NotifierPc(d.RemoteIp, d.LocalIps)).ToList());
        if (job.Kind == "chat" && desktop is not null)
            foreach (var uid in online.Keys)
                if (audience.PayloadFor(uid) is { } payload)
                {
                    try { await desktop.SendAsync(uid, HidePasscodes(payload), ct); }
                    catch (Exception ex) { log.LogWarning("Desktop toast for job {JobId} failed ({Error}).", job.Id, ex.GetType().Name); }
                }
        return online;
    }

    internal static bool IsWindowsBrowser(string? label) => NotifierPresence.IsWindowsBrowser(label);
    /// A browser (Web Push) on an Android phone. The native app's own row is never one, whatever its label says.
    internal static bool IsAndroidBrowser(string endpoint, string? label) =>
        !NativePush.IsNative(endpoint) && label is not null && label.EndsWith("· Android", StringComparison.Ordinal);

    /// A device can get this push only if its transport is on (Web Push for browsers, FCM for the native app).
    private bool Deliverable(string endpoint) => NativePush.IsNative(endpoint) ? NativeOn : transport.IsConfigured;

    private static PushDelivery NewDelivery(PushJob job, Guid subId, Guid userId, string endpoint, string kind, string? key,
        DateTime expires, DateTime now) => new()
    {
        Id = Guid.NewGuid(), JobId = job.Id, SubscriptionId = subId, UserId = userId, Kind = kind, Key = key,
        Provider = ProviderOf(endpoint), Status = Status.Queued, NextAttemptAt = now, ExpiresAt = expires,
        CreatedAt = now, UpdatedAt = now,
    };

    /// Drops outbox history past the retention window (deliveries cascade with their job).
    public Task<int> PurgeAsync(DateTime now, CancellationToken ct)
    {
        var cutoff = now - Retention;
        return db.PushJobs.Where(j => j.CreatedAt < cutoff
                && !j.Deliveries.Any(d => d.Status == Status.Queued || d.Status == Status.Retrying || d.Status == Status.Sending))
            .ExecuteDeleteAsync(ct);
    }

    // ── Audience: who may see the toast now, and what it says ─────────────────

    internal sealed record Audience(string Kind, IReadOnlyList<Guid> Users, Func<Guid, PushPayload?> PayloadFor, bool Urgent, DateTime ExpiresAt);

    private static readonly IReadOnlyList<Guid> NoUsers = [];

    /// Rebuilds the toast for a job from current data. Users outside the returned set get null.
    internal Task<Audience?> AudienceAsync(PushJob job, IReadOnlyCollection<Guid>? only, DateTime now, CancellationToken ct) => job.Kind switch
    {
        "chat" => ChatAudienceAsync(job, only, now, ct),
        "notif" => NotifAudienceAsync(job, only, now, ct),
        "close" => Task.FromResult<Audience?>(CloseAudience(job, only)),
        "test" => Task.FromResult<Audience?>(TestAudience(job, only)),
        DigestKind => DigestAudienceAsync(job, only, now, ct),
        MeetingRingKind => MeetingRingAudienceAsync(job, now, ct),
        _ => Task.FromResult<Audience?>(null),
    };

    /// Takes a toast away (NotificationCleanup.StageClose): RefId = what it was about, Title = its tag, EventType "message" = only
    /// while the toast still shows that message.
    private static Audience CloseAudience(PushJob job, IReadOnlyCollection<Guid>? only)
    {
        var users = Restrict(ParseIds(job.UserIds), only);
        return new Audience("close", users,
            uid => users.Contains(uid) ? new PushPayload("close", "", "", null, job.Title ?? "", MessageId: job.EventType == "message" ? job.RefId : null) : null,
            false, job.CreatedAt + TimeSpan.FromHours(12));
    }

    /// Only browsers and phones that were sent such a toast: a push that shows nothing is not free on the web.
    private async Task ExpandCloseAsync(PushJob job, DateTime now, CancellationToken ct)
    {
        var users = ParseIds(job.UserIds);
        var tag = job.Title ?? "";
        var room = tag.StartsWith("chat:") && Guid.TryParse(tag.AsSpan(5), out var r) ? r : (Guid?)null;
        await CloseOnDesktopAsync(job, users, room, now, ct);
        if (!AnyOn) return;

        var since = now - NotificationCleanup.ToastLife;
        var shown = db.PushDeliveries.AsNoTracking().Where(d => users.Contains(d.UserId) && d.CreatedAt >= since
            && (d.Status == Status.Accepted || d.Status == Status.Sending));   // on its way counts: the close waits for it
        var mention = $"chat-mention-{job.RefId:N}";
        shown = room is null ? shown.Where(d => d.Job.RefId == job.RefId && d.Kind != "close")
            : job.EventType == "message" ? shown.Where(d => d.Job.RefId == job.RefId && d.Kind != "close"
                || d.Job.Kind == "notif" && db.NotificationRequests.Any(q => q.Id == d.Job.RefId && q.IdempotencyKey.StartsWith(mention)))
            : shown.Where(d => d.Kind == "chat");
        var ids = await shown.Select(d => d.SubscriptionId).Distinct().ToListAsync(ct);
        foreach (var s in await db.PushSubscriptions.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.UserId, s.Endpoint }).ToListAsync(ct))
            if (Deliverable(s.Endpoint) && users.Contains(s.UserId))
                db.PushDeliveries.Add(NewDelivery(job, s.Id, s.UserId, s.Endpoint, "close", null, job.CreatedAt + TimeSpan.FromHours(12), now));
    }

    /// The bell everywhere, and the Notifier's popup and toast of that chat. The Notifier can only close a whole chat, so an old
    /// message does not take a newer one's toast along. Never fails the push part.
    private async Task CloseOnDesktopAsync(PushJob job, List<Guid> users, Guid? room, DateTime now, CancellationToken ct)
    {
        try
        {
            if (realtime is not null)
                await realtime.ToUsersAsync(await db.Users.AsNoTracking().Where(u => users.Contains(u.Id)).Select(u => u.Nik).ToListAsync(ct),
                    IPop.Application.Realtime.RealtimeEvents.NotificationsChanged, ct: ct);
            if (desktop is null || room is not { } roomId) return;
            if (job.EventType == "message")
            {
                var at = await db.ChatMessages.AsNoTracking().Where(m => m.Id == job.RefId).Select(m => m.CreatedAt).FirstOrDefaultAsync(ct);
                if (now - at > TimeSpan.FromMinutes(10)
                    && await db.ChatMessages.AsNoTracking().AnyAsync(m => m.RoomId == roomId && m.CreatedAt > at && !m.IsDeleted && m.Type != "system", ct)) return;
            }
            var online = now - NotifierDevice.OnlineWindow;
            foreach (var user in await db.NotifierDevices.AsNoTracking().Where(d => users.Contains(d.UserId) && d.LastSeenAt >= online).Select(d => d.UserId).Distinct().ToListAsync(ct))
                await desktop.ChatReadAsync(user, roomId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { log.LogWarning("Closing toasts for job {JobId} on the Notifier failed ({Error}).", job.Id, ex.GetType().Name); }
    }

    private static Audience TestAudience(PushJob job, IReadOnlyCollection<Guid>? only)
    {
        var users = Restrict(ParseIds(job.UserIds), only);
        var tag = $"test:{job.Id:N}";
        return new Audience("test", users,
            uid => users.Contains(uid) ? new PushPayload("test", "iPop", "Notifications are on ✔", "/notifications/settings", tag) : null,
            true, job.CreatedAt + TimeSpan.FromMinutes(10));
    }

    /// A new chat message → a toast for every other member of the room, except where the
    /// room is muted/archived, chat is a muted type or quiet hours
    /// apply, or the member is @-mentioned (the mention notification toasts instead).
    private async Task<Audience?> ChatAudienceAsync(PushJob job, IReadOnlyCollection<Guid>? only, DateTime now, CancellationToken ct)
    {
        var msg = await db.ChatMessages.AsNoTracking()
            .Where(m => m.Id == job.RefId)
            .Select(m => new { m.Id, m.RoomId, m.SenderId, SenderName = m.Sender.Name, m.Type, m.Content, m.IsDeleted, m.CreatedAt,
                RoomType = m.Room.Type, RoomName = m.Room.Name, Files = m.Attachments.Count })
            .FirstOrDefaultAsync(ct);
        if (msg is null || msg.IsDeleted || msg.Type == "system") return null;
        var emergency = msg.Type == "emergency";

        var membersQ = db.ChatRoomMembers.AsNoTracking()
            .Where(m => m.RoomId == msg.RoomId && m.LeftAt == null && m.UserId != msg.SenderId && m.User.IsActive);
        if (only is not null) membersQ = membersQ.Where(m => only.Contains(m.UserId));
        var members = await membersQ.Select(m => m.UserId).ToListAsync(ct);
        if (members.Count == 0) return new Audience("chat", NoUsers, _ => null, emergency, msg.CreatedAt);

        var silencedRoom = await db.ChatRoomUserSettings.AsNoTracking()
            .Where(s => s.RoomId == msg.RoomId && members.Contains(s.UserId)
                && (s.IsArchived || (s.IsMuted && (s.MuteExpiresAt == null || s.MuteExpiresAt > now))))
            .Select(s => s.UserId).ToListAsync(ct);
        var mentioned = await db.ChatMentions.AsNoTracking()
            .Where(m => m.MessageId == msg.Id && !m.SuppressNotification)
            .Select(m => m.UserId).ToListAsync(ct);
        var silenced = (await ChatQuietAsync(members, msg.SenderId, msg.RoomType, now, ct)).Keys;

        // Emergency broadcasts ignore room mutes, quiet hours and muted types.
        var recipients = (emergency
            ? members
            : members.Except(silencedRoom).Except(mentioned).Except(silenced)).ToHashSet();

        var previewOff = emergency ? [] : await NotificationQuiet.HidesContentAsync(db, recipients, isChat: true, opts, ct);
        var title = emergency ? $"🚨 EMERGENCY · {msg.RoomName ?? msg.SenderName}"
            : msg.RoomType == "group" ? $"{msg.SenderName} · {msg.RoomName ?? "Group"}" : msg.SenderName;
        var preview = msg.Type == "sticker" ? "🎨 Sticker" : ChatPreview(msg.Content, msg.Files);
        var url = $"/chat/{msg.RoomId}";
        var tag = emergency ? $"emergency:{msg.Id:N}" : $"chat:{msg.RoomId}";

        return new Audience("chat", recipients.ToList(),
            uid => recipients.Contains(uid)
                ? new PushPayload("chat", title, previewOff.Contains(uid) ? "New message" : preview, url, tag, RequireInteraction: emergency,
                    SenderId: msg.SenderId, MessageId: msg.Id)
                : null,
            emergency, msg.CreatedAt + TimeSpan.FromHours(emergency ? 1 : 12));
    }

    /// Every call change queues a "call" job: once the call is over, missed-call rows for the people who missed it.
    private async Task MissedCallHistoryAsync(PushJob job, CancellationToken ct)
    {
        try
        {
            if (job.RefId is not { } callId || await LoadCallAsync(callId, ct) is not { } room) return;
            var added = await IPop.Infrastructure.Notifications.MissedCallNotifications.SyncAsync(db, room, ct);
            IPop.Infrastructure.Notifications.ChatHistoryNotifications.DetachRows(db);
            if (added.Count > 0 && realtime is not null)
            {
                var niks = await db.Users.AsNoTracking().Where(u => added.Contains(u.Id)).Select(u => u.Nik).ToListAsync(ct);
                await realtime.ToUsersAsync(niks, IPop.Application.Realtime.RealtimeEvents.NotificationsChanged, ct: ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            IPop.Infrastructure.Notifications.ChatHistoryNotifications.DetachRows(db);
            log.LogWarning("Missed-call row for job {JobId} failed ({Error}).", job.Id, ex.GetType().Name);
        }
    }

    /// Chat history row ("Ursula · 3 new messages") for every other member who would see this message: not for a muted
    /// or archived room, or the person @-mentioned in it (the mention row covers it). Quiet hours and
    /// Busy still keep history (they only silence the toast). A thread reply gets a row only for whom its toast is held back
    /// (ThreadReplyNotifications). Failure never blocks the toast.
    private async Task ChatHistoryAsync(PushJob job, CancellationToken ct)
    {
        try
        {
            var msg = await db.ChatMessages.AsNoTracking().Where(m => m.Id == job.RefId)
                .Select(m => new { m.Id, m.RoomId, m.SenderId, SenderName = m.Sender.Name, m.Type, m.Content, m.IsDeleted, m.CreatedAt,
                    m.ThreadParentId, RoomType = m.Room.Type, RoomName = m.Room.Name, Files = m.Attachments.Count })
                .FirstOrDefaultAsync(ct);
            if (msg is null || msg.IsDeleted || msg.Type is "system" or "emergency") return;
            var now = DateTime.UtcNow;
            var members = await db.ChatRoomMembers.AsNoTracking()
                .Where(m => m.RoomId == msg.RoomId && m.LeftAt == null && m.UserId != msg.SenderId && m.User.IsActive)
                .Select(m => m.UserId).ToListAsync(ct);
            if (members.Count == 0) return;
            var quietRoom = await db.ChatRoomUserSettings.AsNoTracking()
                .Where(s => s.RoomId == msg.RoomId && members.Contains(s.UserId)
                    && (s.IsArchived || (s.IsMuted && (s.MuteExpiresAt == null || s.MuteExpiresAt > now))))
                .Select(s => s.UserId).ToListAsync(ct);
            var mentioned = await db.ChatMentions.AsNoTracking().Where(m => m.MessageId == msg.Id && !m.SuppressNotification)
                .Select(m => m.UserId).ToListAsync(ct);
            var recipients = members.Except(quietRoom).Except(mentioned).ToList();
            var quiet = await ChatQuietAsync(recipients, msg.SenderId, msg.RoomType, now, ct);
            var isGroup = msg.RoomType == "group";
            var preview = msg.Type == "sticker" ? "🎨 Sticker" : ChatPreview(msg.Content, msg.Files);
            var name = isGroup ? (string.IsNullOrWhiteSpace(msg.RoomName) ? "Group" : msg.RoomName!) : msg.SenderName;
            var body = isGroup ? $"{msg.SenderName}: {preview}" : preview;
            var changed = msg.ThreadParentId is { } parent
                ? await ThreadReplyNotifications.HoldAsync(db, new(msg.Id, msg.RoomId, parent, msg.SenderId, msg.CreatedAt), name,
                    isGroup ? $"{msg.SenderName} replied in a thread: {preview}" : $"Replied in a thread: {preview}", quiet, ct, log)
                : await IPop.Infrastructure.Notifications.ChatHistoryNotifications.UpsertAsync(db, msg.RoomId, msg.SenderId, name, body,
                    recipients, msg.CreatedAt, ct, quiet, log);
            await ChatNotificationCleanup.RecheckAsync(db, msg.Id, changed, ct);
            IPop.Infrastructure.Notifications.ChatHistoryNotifications.DetachRows(db);
            if (changed.Count > 0 && realtime is not null)
            {
                var niks = await db.Users.AsNoTracking().Where(u => changed.Contains(u.Id)).Select(u => u.Nik).ToListAsync(ct);
                await realtime.ToUsersAsync(niks, IPop.Application.Realtime.RealtimeEvents.NotificationsChanged, ct: ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            IPop.Infrastructure.Notifications.ChatHistoryNotifications.DetachRows(db);
            log.LogWarning("Chat history row for job {JobId} failed ({Error}).", job.Id, ex.GetType().Name);
        }
    }

    /// Gateway notifications (mentions, emergencies, module events). The producer filtered the
    /// recipients; a retry re-checks quiet hours/muted types and, for chat links, room membership.
    private async Task<Audience?> NotifAudienceAsync(PushJob job, IReadOnlyCollection<Guid>? only, DateTime now, CancellationToken ct)
    {
        var req = await db.NotificationRequests.AsNoTracking().Where(r => r.Id == job.RefId)
            .Select(r => new { r.Id, r.Title, r.Body, r.TargetUrl, r.EventType, r.Priority, r.TagMask, r.ActorUserId }).FirstOrDefaultAsync(ct);
        if (req is null || NotificationCleanup.IsDeletedText(req.Body)) return null;   // deleted while this waited
        var eventType = job.EventType ?? req.EventType;
        var priority = job.Priority ?? req.Priority;
        var isChat = NotificationGatewayService.ClassifyEventType(eventType) == "chat";
        var emergency = eventType == "chat.emergency";

        var candidates = Restrict(ParseIds(job.UserIds), only);
        var users = await db.Users.AsNoTracking().Where(u => candidates.Contains(u.Id) && u.IsActive).Select(u => u.Id).ToListAsync(ct);
        // No copy in the inbox any more (deleted, or access to a private topic was taken away): no toast either.
        var levels = await db.NotificationDeliveries.AsNoTracking()
            .Where(d => d.RequestId == req.Id && users.Contains(d.UserId)).ToDictionaryAsync(d => d.UserId, d => d.Level, ct);
        users = [.. levels.Keys];
        // Chat notifications share the room's tag so they replace that room's message toast.
        var roomId = isChat ? ChatRoomOf(req.TargetUrl) : null;
        if (roomId is { } rid)
            users = await db.ChatRoomMembers.AsNoTracking()
                .Where(m => m.RoomId == rid && m.LeftAt == null && users.Contains(m.UserId)).Select(m => m.UserId).ToListAsync(ct);
        if (!emergency)
        {
            var silenced = await NotificationQuiet.ReasonsAsync(db, users, new QuietFacts(eventType, req.TargetUrl, priority, req.TagMask, req.ActorUserId, levels.GetValueOrDefault, BusyMutes: true), opts, now, ct);
            users = users.Where(u => !silenced.ContainsKey(u)).ToList();
        }
        var recipients = users.ToHashSet();
        // Answered while it rang: nothing left to tell.
        foreach (var ring in await RingsWithAsync(job, eventType, req.TargetUrl, users, ct)) if (ring.IsSettled) recipients.Remove(ring.UserId);
        var previewOff = emergency ? [] : await NotificationQuiet.HidesContentAsync(db, recipients, isChat, opts, ct);
        var tag = roomId is { } r ? $"chat:{r}" : $"notif:{req.Id:N}";
        var (title, body) = (NotificationPlainText.Of(eventType, job.Title ?? req.Title), NotificationPlainText.Of(eventType, req.Body));
        var hidden = NotificationHiddenText.Of(eventType, req.TargetUrl, title, body);
        return new Audience(isChat ? "chat" : "notif", recipients.ToList(),
            uid => recipients.Contains(uid)
                ? new PushPayload(isChat ? "chat" : "notif", previewOff.Contains(uid) ? hidden.Title : title, previewOff.Contains(uid) ? hidden.Body : body,
                    req.TargetUrl ?? "/notifications", tag, RequireInteraction: emergency, MessageId: isChat ? JumpOf(req.TargetUrl) : null,
                    Sound: NotificationEffects.SoundOf(req.TagMask, levels.GetValueOrDefault(uid)))
                : null,
            priority == "high", job.CreatedAt + TimeSpan.FromHours(emergency ? 1 : 24));
    }

    /// One line for the toast body: mention markup flattened, cards/attachments named.
    internal static string ChatPreview(string content, int attachments)
    {
        if (IPop.Application.Chat.PollVotes.IsPollLike(content)) return "📊 Poll";
        if (content.StartsWith("[note]")) return "📝 Shared a note";
        // Hide meeting links before the cut: no part of a passcode may be left at the end.
        var text = MeetingLinkMask.Hide(IPop.Application.Chat.Mentions.MentionPlainText.Project(content));
        text = (text.Length > 120 ? text[..120] : text).Trim();
        if (text.Length > 0) return text;
        return attachments switch { 0 => "New message", 1 => "📎 Attachment", _ => $"📎 {attachments} attachments" };
    }

    /// Last step before Web Push, FCM and the Notifier: no meeting passcode in the text or the link.
    /// The stored notification still has it for the invitee inside iPop.
    private static PushPayload HidePasscodes(PushPayload p) =>
        p with { Title = PasscodeMask.Title(p.Title), Body = PasscodeMask.Body(p.Body), Url = PasscodeMask.Url(p.Url) };

    /// The message a mention links to (/chat/{room}?jump={message}).
    internal static Guid? JumpOf(string? url) =>
        url?.IndexOf("?jump=", StringComparison.Ordinal) is > 0 and var i && Guid.TryParse(url.AsSpan(i + 6), out var id) ? id : null;

    internal static Guid? ChatRoomOf(string? url) =>
        url is not null && url.StartsWith("/chat/") && url.Length >= 42 && Guid.TryParse(url.AsSpan(6, 36), out var id) ? id : null;

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// Account binding for the service worker: first 16 hex of SHA-256("ipop-push:" + userId).
    /// Not reversible to the id without a candidate list; never logged.
    public static string AcctOf(Guid userId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("ipop-push:" + userId.ToString("D").ToLowerInvariant())))[..16];

    /// Push service family from the endpoint host — diagnostics never expose the endpoint itself.
    public static string ProviderOf(string endpoint)
    {
        if (NativePush.IsNative(endpoint)) return "fcm-app";
        var host = Uri.TryCreate(endpoint, UriKind.Absolute, out var u) ? u.Host : "";
        return host.EndsWith("googleapis.com") ? "fcm"
            : host.EndsWith("mozilla.com") || host.EndsWith("mozaws.net") ? "mozilla"
            : host.EndsWith("notify.windows.com") ? "wns"
            : host.EndsWith("push.apple.com") ? "apple"
            : "other";
    }

    internal static string JoinIds(IEnumerable<Guid> ids) => string.Join(',', ids.Distinct().Select(i => i.ToString("N")));

    private static List<Guid> ParseIds(string? ids) =>
        (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty).Distinct().ToList();

    private static List<Guid> Restrict(List<Guid> ids, IReadOnlyCollection<Guid>? only) =>
        only is null ? ids : ids.Where(only.Contains).ToList();

    /// RFC 8030 topic (≤32 URL-safe chars): a newer message replaces a still-queued one with the same tag.
    private static string? TopicOf(string tag)
    {
        var clean = new string(tag.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        return clean.Length == 0 ? null : clean.Length <= 32 ? clean : clean[..32];
    }
}
