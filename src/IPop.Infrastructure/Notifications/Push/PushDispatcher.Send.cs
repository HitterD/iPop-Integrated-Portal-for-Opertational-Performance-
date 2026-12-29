using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using IPop.Application.Calls;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications.Push;

/// Sending: claim a few rows, build their toasts, send several at once (one after the other per device, so its toasts stay in
/// order) and save each result as soon as the push service answers, so a restart sends nothing twice.
public sealed partial class PushDispatcher
{
    /// How long pushes already under way may take once the API is stopping (the host allows 25 s for everything).
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(8);
    /// No new send this late in a claim: the push service may take 15 s and the result must be saved before the lease ends.
    private static readonly TimeSpan SendWithin = Lease - TimeSpan.FromSeconds(30);

    /// One push to make. Covered = older rows of the same device that this one speaks for (PushDispatcher.CatchUp.cs).
    private sealed record Outgoing(PushDelivery Row, PushSubscription Sub, PushPayload Payload, bool Urgent, DateTime ClaimedFrom)
    {
        public IReadOnlyList<PushDelivery> Covered { get; init; } = [];
    }

    /// Outcome null = not tried (stopping, service paused, or the push before it to this device failed): back in the queue.
    private readonly record struct Answer(Outgoing Push, PushSendOutcome? Outcome, DateTime At, DateTime? NotBefore = null);

    public async Task<int> SendDueAsync(DateTime now, CancellationToken ct, PushLane? lane = null)
    {
        var clock = Stopwatch.StartNew();
        var due = await PickAsync(lane, now, ct);
        if (due.Count == 0) return 0;

        // Claim. The lease end is unique to this pass, so reading it back shows which rows are ours and not another API's. From here
        // on nothing is cancelled: a stop skips the sending and puts the rows back.
        var ids = due.Keys.ToList();
        var lease = now + Lease + TimeSpan.FromMicroseconds(Random.Shared.Next(1_000_000));
        lease = lease.AddTicks(-(lease.Ticks % 10));   // PostgreSQL keeps microseconds
        await db.PushDeliveries.Where(d => ids.Contains(d.Id) && d.NextAttemptAt <= now
                && (d.Status == Status.Queued || d.Status == Status.Retrying || d.Status == Status.Sending))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Status.Sending).SetProperty(d => d.NextAttemptAt, lease), CancellationToken.None);
        var rows = await db.PushDeliveries.AsNoTracking().Include(d => d.Job)
            .Where(d => ids.Contains(d.Id) && d.Status == Status.Sending && d.NextAttemptAt == lease).ToListAsync(CancellationToken.None);

        var ready = await PrepareAsync(rows, due, lease, now);
        ready = await CatchUpAsync(ready, lease, now);

        using var stopping = new CancellationTokenSource();
        using var onStop = ct.Register(() => stopping.CancelAfter(StopGrace));
        using var slots = new SemaphoreSlim(Math.Clamp(push.Parallel, 1, 32));
        var answers = Channel.CreateUnbounded<Answer>();
        // Calls first, on each device and between devices: a ring lasts 45 s. A call's own pushes (ring, close) stay in the order they came.
        var devices = ready.GroupBy(p => p.Sub.Id)
            .Select(g => g.OrderByDescending(IsCall).ThenBy(p => p.Row.Job.CreatedAt).ThenBy(p => p.Row.CreatedAt).ToList())
            .OrderByDescending(d => IsCall(d[0])).ThenByDescending(d => d.Exists(p => p.Urgent)).ThenByDescending(d => d.Exists(p => p.Row.Kind == "chat"))
            .ThenBy(d => d[0].Row.Job.CreatedAt).ToList();
        var sending = Task.WhenAll(devices.Select(SendToDeviceAsync));
        _ = sending.ContinueWith(t => answers.Writer.TryComplete(t.Exception), TaskScheduler.Default);
        await foreach (var a in answers.Reader.ReadAllAsync(CancellationToken.None)) await SettleAsync(a, lease);
        return rows.Count;

        async Task SendToDeviceAsync(List<Outgoing> pushes)
        {
            await slots.WaitAsync(CancellationToken.None);
            try
            {
                DateTime? notBefore = null;
                var (failed, gone) = (false, false);
                foreach (var p in pushes)
                {
                    var at = now + clock.Elapsed;
                    // A ring is always tried, whatever happened to the push before it, and never waits for that one's next try.
                    var ring = RingKinds.Contains(p.Row.Kind);
                    if (gone || ct.IsCancellationRequested || clock.Elapsed > SendWithin || !ring && (failed || !gate.TryEnter(p.Row.Provider, at)))
                    {
                        answers.Writer.TryWrite(new(p, null, at, ring ? null : notBefore));
                        continue;
                    }
                    var outcome = at >= p.Row.ExpiresAt ? null : await SendAsync(p, p.Row.ExpiresAt - at, stopping.Token);
                    at = now + clock.Elapsed;
                    if (outcome is not null)
                    {
                        // Our own stop says nothing about the service.
                        if (!stopping.IsCancellationRequested) gate.Report(p.Row.Provider, p.Sub.Id, outcome, at);
                        // The next ones wait with it: they would meet the same trouble, and an older toast must not come after a newer one.
                        gone = outcome.Result == PushSendResult.Gone;
                        failed = outcome.Result == PushSendResult.Transient;
                        notBefore = failed ? at + WaitAfter(p.Row.Attempts + 1, outcome) : null;
                    }
                    answers.Writer.TryWrite(new(p, outcome, at));
                }
            }
            finally { slots.Release(); }
        }
    }

    private static bool IsCall(Outgoing p) => RingKinds.Contains(p.Row.Job.Kind);

    /// Ids to claim, with the due time each had.
    private async Task<Dictionary<Guid, DateTime>> PickAsync(PushLane? lane, DateTime now, CancellationToken ct)
    {
        var q = db.PushDeliveries.AsNoTracking()
            .Where(d => (d.Status == Status.Queued || d.Status == Status.Retrying || d.Status == Status.Sending) && d.NextAttemptAt <= now)
            // "Take the toast away" waits until a toast on its way to that device has arrived.
            .Where(d => d.Kind != "close" || RingKinds.Contains(d.Job.Kind) || !db.PushDeliveries.Any(o => o.SubscriptionId == d.SubscriptionId && o.Kind != "close"
                && o.Status == Status.Sending && o.NextAttemptAt > now));
        if (gate.Paused(now) is { Count: > 0 } paused) q = q.Where(d => RingKinds.Contains(d.Kind) || !paused.Contains(d.Provider));

        var cutoff = now - NewFor;
        q = lane switch
        {
            PushLane.SendCall => q.Where(d => RingKinds.Contains(d.Job.Kind)).OrderBy(d => d.Job.CreatedAt),
            PushLane.SendUrgent => q.Where(d => d.Job.Kind == "test" || !RingKinds.Contains(d.Job.Kind) && d.Job.Priority == "high").OrderBy(d => d.Job.CreatedAt),
            PushLane.SendNew => q.Where(d => !(d.Job.Kind == "call" || d.Job.Kind == "test" || d.Job.Priority == "high") && d.Job.CreatedAt >= cutoff)
                .OrderByDescending(d => d.Kind == "chat").ThenBy(d => d.Job.CreatedAt),
            PushLane.SendBacklog => q.Where(d => !(d.Job.Kind == "call" || d.Job.Kind == "test" || d.Job.Priority == "high") && d.Job.CreatedAt < cutoff)
                .OrderBy(d => d.NextAttemptAt),
            _ => q.OrderBy(d => d.NextAttemptAt),
        };
        if (lane is null or PushLane.SendBacklog) q = await HoldLateAsync(q, now, ct);
        var due = await q.Take(lane is PushLane.SendCall or PushLane.SendUrgent ? 20 : Batch).Select(d => new { d.Id, d.NextAttemptAt }).ToDictionaryAsync(d => d.Id, d => d.NextAttemptAt, ct);
        if (lane is null or PushLane.SendBacklog) await AddLateOfSameDevicesAsync(due, now, ct);
        return due;
    }

    /// The toast for each row from current data. Rows that must not go out any more are closed here.
    private async Task<List<Outgoing>> PrepareAsync(List<PushDelivery> rows, Dictionary<Guid, DateTime> due, DateTime lease, DateTime now)
    {
        var none = CancellationToken.None;
        var ready = new List<Outgoing>();
        var closed = new List<PushDelivery>();
        void Close(PushDelivery row, string status, string code) { (row.Status, row.Code) = (status, code); closed.Add(row); }

        var subIds = rows.Select(r => r.SubscriptionId).Distinct().ToList();
        var subs = await db.PushSubscriptions.AsNoTracking().Where(s => subIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, none);
        var live = await PushSessions.LiveAsync(db, subs.Values.Select(PushSessions.Device.Of).ToList(), now, none);
        foreach (var group in rows.GroupBy(r => r.JobId))
        {
            var job = group.First().Job;
            Audience? audience = null;
            CallRoomDto? call = null;
            try
            {
                if (job.Kind == "call") call = job.RefId is { } cid ? await LoadCallAsync(cid, none) : null;
                else audience = await AudienceAsync(job, group.Select(r => r.UserId).Distinct().ToList(), now, none);
            }
            catch (Exception ex)
            {
                // Only this job waits, not the others claimed with it.
                log.LogWarning("Web push job {JobId} ({Kind}) could not be prepared: {Error}.", job.Id, job.Kind, ex.GetType().Name);
                foreach (var row in group) { row.Attempts++; Apply(row, new(PushSendResult.Transient, "prepare-error"), now); closed.Add(row); }
                continue;
            }
            foreach (var row in group)
            {
                if (now >= row.ExpiresAt) { Close(row, Status.Expired, "expired"); continue; }
                if (!subs.TryGetValue(row.SubscriptionId, out var sub)) { Close(row, Status.Suppressed, "unsubscribed"); continue; }
                // The browser now belongs to someone else (re-subscribed after an account switch).
                if (sub.UserId != row.UserId) { Close(row, Status.Suppressed, "rebound"); continue; }
                // Locked, signed out or the tab closed since this was queued. A "close" only takes a toast away, so it still goes.
                if (!live.TryGetValue(sub.Id, out var tabCheck) && row.Kind != "close") { Close(row, Status.Suppressed, "signed-out"); continue; }

                var payload = job.Kind == "call" ? CallPayload(call, row, now)
                    : job.Kind == MeetingRingKind && row.Kind == "close" ? new PushPayload("close", "", "", null, RingTag(row.Key))
                    : audience?.PayloadFor(row.UserId);
                if (payload is null) { Close(row, Status.Suppressed, job.Kind == "call" ? "stale-call" : "not-authorized"); continue; }
                payload = HidePasscodes(payload) with
                {
                    ApiBase = sub.ApiBase, DeliveryId = row.Id.ToString("N"), JobId = job.Id.ToString("N"), Acct = AcctOf(sub.UserId), TabCheck = tabCheck,
                };
                ready.Add(new(row, sub, payload, job.Kind is "call" or "test" or MeetingRingKind || (audience?.Urgent ?? false), due[row.Id]));
            }
        }
        foreach (var g in closed.GroupBy(r => (r.Status, r.Code, r.NextAttemptAt, r.Attempts)))
            await SaveAsync([.. g.Select(r => r.Id)], lease, g.First(), now);
        return ready;
    }

    private async Task<PushSendOutcome> SendAsync(Outgoing p, TimeSpan ttl, CancellationToken ct)
    {
        try
        {
            if (NativePush.IsNative(p.Sub.Endpoint))
                return native is { IsConfigured: true } n ? await n.SendAsync(p.Sub, p.Payload, ttl, p.Urgent, ct) : new(PushSendResult.Rejected, "native-disabled");
            // A close for one message must not replace a newer message of that chat still waiting at the push service.
            var topic = p.Payload is { Kind: "close", MessageId: not null } ? null : TopicOf(p.Payload.Tag);
            return await transport.SendAsync(p.Sub, JsonSerializer.Serialize(p.Payload, Json), ttl, p.Urgent, topic, ct);
        }
        catch (OperationCanceledException) { return new(PushSendResult.Transient, "timeout"); }   // stopping, and the service never answered
    }

    /// Saves one result at once: after this the push is never sent again.
    private async Task SettleAsync(Answer a, DateTime lease)
    {
        var row = a.Push.Row;
        var covered = a.Push.Covered.Select(r => r.Id).ToList();
        if (a.Outcome is null && a.At >= row.ExpiresAt) (row.Status, row.Code) = (Status.Expired, "expired");
        else if (a.Outcome is null)
        {
            row.Status = row.Attempts == 0 ? Status.Queued : Status.Retrying;
            row.NextAttemptAt = a.NotBefore ?? a.Push.ClaimedFrom;
        }
        else
        {
            row.Attempts++;
            Apply(row, a.Outcome, a.At);
        }

        if (row.Status == Status.Accepted && covered.Count > 0) await SaveWithCoveredAsync(row, covered, lease, a.At);
        else
        {
            await SaveAsync([row.Id], lease, row, a.At);
            // The one that spoke for them did not get through: they stay in the queue together with it.
            foreach (var g in a.Push.Covered.GroupBy(r => r.Attempts == 0 ? Status.Queued : Status.Retrying))
                await SaveAsync([.. g.Select(r => r.Id)], lease, null, a.At, g.Key, row.Status is Status.Queued or Status.Retrying ? row.NextAttemptAt : a.At);
        }

        if (row.Status == Status.Gone)
        {
            var (id, endpoint) = (a.Push.Sub.Id, a.Push.Sub.Endpoint);
            // An error here must not end the pass: the results still to come would not be saved and their pushes go out twice.
            await KeepTryingAsync(async () =>
            {
                if (await db.PushSubscriptions.Where(s => s.Id == id && s.Endpoint == endpoint).ExecuteDeleteAsync(CancellationToken.None) > 0)
                    log.LogInformation("Removed an expired push subscription.");
            });
        }
        // Final failures used to vanish into debug logs; a toast nobody got must be visible.
        else if (row.Status is Status.AuthError or Status.Rejected or Status.Failed || row is { Status: Status.Expired, Attempts: > 0 })
            log.LogWarning("Web push {Kind} delivery {DeliveryId} for user {UserId} failed permanently: {Status} ({Code}).",
                row.Kind, row.Id, row.UserId, row.Status, row.Code ?? "-");
    }

    /// Writes the outcome, only while the rows are still ours. Tried again for a while: a lost "accepted" would send the push twice.
    private Task SaveAsync(List<Guid> ids, DateTime lease, PushDelivery? r, DateTime at, string? status = null, DateTime? next = null)
    {
        var mine = db.PushDeliveries.Where(d => ids.Contains(d.Id) && d.Status == Status.Sending && d.NextAttemptAt == lease);
        if (ids.Count == 0) return Task.CompletedTask;
        if (r is null)
            return KeepTryingAsync(() => mine.ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status!).SetProperty(d => d.NextAttemptAt, next!.Value)
                .SetProperty(d => d.UpdatedAt, at), CancellationToken.None));
        return KeepTryingAsync(() => mine.ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, r.Status).SetProperty(d => d.Code, r.Code)
            .SetProperty(d => d.Attempts, r.Attempts).SetProperty(d => d.NextAttemptAt, r.NextAttemptAt)
            .SetProperty(d => d.AcceptedAt, r.AcceptedAt).SetProperty(d => d.UpdatedAt, at), CancellationToken.None));
    }

    private async Task KeepTryingAsync(Func<Task> save)
    {
        for (var i = 0; ; i++)
        {
            try { await save(); return; }
            catch (Exception ex)
            {
                if (i == 5) { log.LogError(ex, "A push result could not be saved; a push still marked as sending goes out again when its claim ends."); return; }
                log.LogWarning("Saving a push result failed ({Error}); trying again.", ex.GetType().Name);
                await Task.Delay(200 * (1 << i));
            }
        }
    }

    /// Maps a transport outcome to the row: accepted is final, a passing trouble (service down, no internet, 429) is tried again until
    /// the push expires, however often that is; everything else is final.
    internal static void Apply(PushDelivery row, PushSendOutcome outcome, DateTime now)
    {
        row.Code = outcome.Code;
        switch (outcome.Result)
        {
            case PushSendResult.Sent:
                row.Status = Status.Accepted; row.AcceptedAt = now; row.Code = null; return;
            case PushSendResult.Gone:
                row.Status = Status.Gone; return;
            case PushSendResult.AuthError:
                row.Status = Status.AuthError; return;
            case PushSendResult.Rejected:
                row.Status = Status.Rejected; return;
        }
        var wait = WaitAfter(row.Attempts, outcome);
        if (now + wait >= row.ExpiresAt) row.Status = Status.Expired;
        else { row.Status = Status.Retrying; row.NextAttemptAt = now + wait; }
    }

    /// 5 s doubling to 5 minutes, or longer when the push service asks for it (Retry-After).
    private static TimeSpan WaitAfter(int attempts, PushSendOutcome outcome)
    {
        var wait = TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(attempts - 1, 10))));
        return outcome.RetryAfter is { } asked && asked > wait ? asked : wait;
    }
}
