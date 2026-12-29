using IPop.Application.Calls;
using IPop.Application.Notifications;
using IPop.Application.Notifier;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications.Push;

/// A meeting that is going on rings the people just invited: one toast with Join/Decline per browser, taken away when the ring ends.
/// The stored meeting.invited notification stays the lasting trace; its own toast waits until the ring is over and comes only when
/// the ring was missed. One job per change of a ring (RefId = ring): the job looks at the ring and sends what is still to be sent.
public sealed partial class PushDispatcher
{
    /// Job kind and payload kind.
    public const string MeetingRingKind = "meeting-ring";
    public const string MeetingRingActionPurpose = "push.meeting-ring-decline";
    private const string InvitedEvent = "meeting.invited";

    /// Kinds that ring for less than a minute: sent before everything else and always tried.
    private static readonly string[] RingKinds = ["call", MeetingRingKind];

    /// The invitation published with a ring: saved this close to it.
    private static readonly TimeSpan SameInvitation = TimeSpan.FromSeconds(30);
    /// This soon after the ring it is surely the ring's own invitation, also when the ring was answered before it was saved.
    private static readonly TimeSpan OwnInvitation = TimeSpan.FromSeconds(3);

    /// The ring started or ended. Stages the push in the caller's unit of work, together with the ring row;
    /// call <see cref="PushQueue.Notify"/> after the save. An expired ring needs no call: its toast goes away by itself.
    public static void StageMeetingRing(IPopDbContext db, Guid ringId) => PushQueue.Add(db, MeetingRingKind, ringId, priority: "high");

    /// Who must not be rung now: Busy, quiet hours, meeting notifications muted, or in a call. Calls & Meetings asks this before it
    /// makes a ring, so the page and the push agree, and adds who is in another meeting (only LiveKit knows).
    public static async Task<HashSet<Guid>> NotRungAsync(IPopDbContext db, IReadOnlyCollection<Guid> userIds, DateTime now, CancellationToken ct)
    {
        var facts = new QuietFacts(InvitedEvent, MeetingUrl(Guid.Empty), "normal", 0, null, _ => null, BusyMutes: true);
        var quiet = (await NotificationQuiet.ReasonsAsync(db, userIds, facts, NotificationOptions.Default, now, ct)).Keys.ToHashSet();
        quiet.UnionWith(await db.CallParticipants.AsNoTracking()
            .Where(p => userIds.Contains(p.UserId) && p.Status == CallParticipantStatus.Accepted
                && (p.Call.Status == CallStatus.Active || p.Call.Status == CallStatus.Ringing))
            .Select(p => p.UserId).ToListAsync(ct));
        return quiet;
    }

    /// Opens the meeting itself; no passcode in it.
    public static string MeetingUrl(Guid meetingId) => $"/calls?tab=scheduled&meeting={meetingId:D}&join=1";
    private static string RingTag(string? meetingId) => $"meeting:{meetingId}";

    private async Task ExpandMeetingRingAsync(PushJob job, DateTime now, CancellationToken ct)
    {
        if (meetingRings is null || job.RefId is not { } ringId) return;
        var ring = await meetingRings.GetAsync(ringId, ct);
        var sent = await db.PushDeliveries.AsNoTracking().Where(d => d.Job.Kind == MeetingRingKind && d.Job.RefId == ringId)
            .Select(d => new { d.SubscriptionId, d.UserId, d.Kind, d.Key, d.Status }).ToListAsync(ct);
        if (ring is null || !ring.IsLive(now))
        {
            // Only where the toast may be on screen. While a newer ring of the same meeting is on, a close would take that one away.
            var shown = sent.Where(d => d.Kind == MeetingRingKind && d.Status is Status.Accepted or Status.Sending or Status.Retrying).ToList();
            if (shown.Count == 0 || sent.Exists(d => d.Kind == "close")) return;
            if (ring is not null && (await meetingRings.NewestAsync(ring.MeetingId, [ring.UserId], ct)).Any(r => r.Id != ringId && r.IsLive(now))) return;
            var ids = shown.ConvertAll(d => d.SubscriptionId);
            var there = await db.PushSubscriptions.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.UserId, s.Endpoint }).ToListAsync(ct);
            foreach (var s in there.Where(s => Deliverable(s.Endpoint) && s.UserId == shown[0].UserId))
                db.PushDeliveries.Add(NewDelivery(job, s.Id, s.UserId, s.Endpoint, "close", shown[0].Key, now + TimeSpan.FromHours(12), now));
            return;
        }

        if (sent.Count > 0 || (await NotRungAsync(db, [ring.UserId], now, ct)).Count > 0) return;
        var subs = await db.PushSubscriptions.AsNoTracking().Where(s => s.UserId == ring.UserId).ToListAsync(ct);
        var live = await PushSessions.LiveAsync(db, subs.ConvertAll(PushSessions.Device.Of), now, ct);
        subs.RemoveAll(s => !live.ContainsKey(s.Id));
        // The Android app does not know this kind and the Notifier pops the invitation up itself: both show the invitation at once.
        // A ring there too would be the same thing twice.
        var native = subs.Exists(s => NativePush.IsNative(s.Endpoint));
        var since = now - NotifierDevice.OnlineWindow;
        var pcs = (await db.NotifierDevices.AsNoTracking().Where(d => d.UserId == ring.UserId && d.LastSeenAt >= since)
            .Select(d => new { d.RemoteIp, d.LocalIps }).ToListAsync(ct)).ConvertAll(d => new NotifierPc(d.RemoteIp, d.LocalIps));
        var rung = subs.Where(s => !NativePush.IsNative(s.Endpoint) && transport.IsConfigured
            && !(native && IsAndroidBrowser(s.Endpoint, s.Label)) && !NotifierPresence.CoversBrowser(s.Label, s.ClientIp, pcs)).ToList();
        foreach (var s in rung)
            db.PushDeliveries.Add(NewDelivery(job, s.Id, s.UserId, s.Endpoint, MeetingRingKind, ring.MeetingId.ToString("D"), ring.ExpiresAt, now));
        // The toast stays until something takes it away: look again when the time is up, also after a restart.
        if (rung.Count > 0) PushQueue.Add(db, MeetingRingKind, ringId, priority: "high").NextAttemptAt = ring.ExpiresAt;
    }

    /// The ring toast, only while this ring is still on.
    private async Task<Audience?> MeetingRingAudienceAsync(PushJob job, DateTime now, CancellationToken ct)
    {
        if (meetingRings is null || job.RefId is not { } ringId || await meetingRings.GetAsync(ringId, ct) is not { } ring || !ring.IsLive(now)
            || (await NotRungAsync(db, [ring.UserId], now, ct)).Count > 0) return null;
        var hide = (await NotificationQuiet.HidesContentAsync(db, [ring.UserId], isChat: false, opts, ct)).Count > 0;
        var token = dataProtection.CreateProtector(MeetingRingActionPurpose).ToTimeLimitedDataProtector()
            .Protect($"{ring.Id:N}|{ring.UserId:N}", CallActionLifetime);
        var payload = new PushPayload(MeetingRingKind, hide ? "Meeting invitation" : $"{ring.FromName} invites you to a meeting",
            hide ? "The meeting is going on now" : $"{ring.MeetingTitle} · {ring.RoomName}", MeetingUrl(ring.MeetingId), RingTag(ring.MeetingId.ToString("D")),
            RequireInteraction: true, ActionToken: token);
        return new Audience(MeetingRingKind, [ring.UserId], u => u == ring.UserId ? payload : null, true, ring.ExpiresAt);
    }

    /// Reads a toast's Decline token back; null when forged or older than two minutes.
    public static (Guid RingId, Guid UserId)? ReadMeetingRingToken(IDataProtectionProvider dp, string? token)
    {
        try
        {
            var parts = dp.CreateProtector(MeetingRingActionPurpose).ToTimeLimitedDataProtector().Unprotect(token ?? "").Split('|');
            return parts.Length == 2 && Guid.TryParse(parts[0], out var r) && Guid.TryParse(parts[1], out var u) ? (r, u) : null;
        }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    // ── The invitation published together with a ring ─────────────────────────

    /// The ring made with this invitation, per person. Empty for every other notification. A ring that was over before the
    /// invitation was made belongs to an earlier one: the person said no (or was taken off) and is asked again.
    private async Task<IReadOnlyList<MeetingRing>> RingsWithAsync(PushJob job, string? eventType, string? url, IReadOnlyCollection<Guid> users, CancellationToken ct)
    {
        if (meetingRings is null || eventType != InvitedEvent || users.Count == 0 || NotificationTargetKey.Of(url) is not { } key
            || !key.StartsWith("meeting:", StringComparison.Ordinal)) return [];
        return [.. (await meetingRings.NewestAsync(Guid.Parse(key.AsSpan(8)), users, ct)).Where(r =>
            (r.StartedAt - job.CreatedAt).Duration() <= SameInvitation
            && (r.EndedAt is not { } ended || ended >= job.CreatedAt || job.CreatedAt - r.StartedAt <= OwnInvitation))];
    }

    /// Until when a browser's invitation toast waits: the ring's toast is on that screen now.
    private async Task<Dictionary<Guid, DateTime>> WaitForRingAsync(PushJob job, IReadOnlyCollection<Guid> users, DateTime now, CancellationToken ct)
    {
        if (meetingRings is null || job.Kind != "notif" || job.EventType != InvitedEvent) return [];
        var url = await db.NotificationRequests.AsNoTracking().Where(r => r.Id == job.RefId).Select(r => r.TargetUrl).FirstOrDefaultAsync(ct);
        return (await RingsWithAsync(job, job.EventType, url, users, ct)).Where(r => r.IsLive(now)).ToDictionary(r => r.UserId, r => r.ExpiresAt.AddSeconds(1));
    }
}
