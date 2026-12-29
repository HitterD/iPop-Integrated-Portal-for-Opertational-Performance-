using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications.Push;

/// Which part of the outbox a worker loop takes. Each runs on its own, so an old backlog never holds back a call or a new message,
/// and new messages never stop the backlog. Safe with more than one API: every row is claimed in the database first.
/// Calls have a sender of their own: a device that does not answer holds its loop for up to 15 s, a third of a ring.
public enum PushLane { Expand, ExpandBacklog, SendCall, SendUrgent, SendNew, SendBacklog }

public sealed partial class PushDispatcher
{
    /// Older than this is backlog.
    internal static readonly TimeSpan NewFor = TimeSpan.FromSeconds(60);

    /// One pass of one worker loop.
    public Task<int> ProcessAsync(PushLane lane, DateTime now, CancellationToken ct) =>
        lane is PushLane.Expand or PushLane.ExpandBacklog ? ExpandDueJobsAsync(now, ct, lane) : SendDueAsync(now, ct, lane);

    /// Small passes when the lanes share the work, so what matters most is looked up again often.
    public async Task<int> ExpandDueJobsAsync(DateTime now, CancellationToken ct, PushLane? lane = null)
    {
        var cutoff = now - NewFor;
        var jobs = db.PushJobs.AsNoTracking().Where(j => j.ExpandedAt == null && j.NextAttemptAt <= now);
        // Every "call" job in one loop: two at once for the same call would each queue the ring.
        jobs = lane switch
        {
            PushLane.Expand => jobs.Where(j => j.Kind == "call" || j.Kind == "test" || j.Priority == "high" || j.CreatedAt >= cutoff)
                .OrderByDescending(j => j.Kind == "call").ThenByDescending(j => j.Kind == "test" || j.Priority == "high")
                .ThenByDescending(j => j.Kind == "chat").ThenBy(j => j.CreatedAt),
            PushLane.ExpandBacklog => jobs.Where(j => !(j.Kind == "call" || j.Kind == "test" || j.Priority == "high" || j.CreatedAt >= cutoff))
                .OrderBy(j => j.NextAttemptAt),
            _ => jobs.OrderBy(j => j.NextAttemptAt),
        };
        var due = await jobs.Take(lane is null ? Batch : 10).Select(j => new { j.Id, j.NextAttemptAt }).ToListAsync(ct);
        var done = 0;
        foreach (var d in due)
        {
            if (ct.IsCancellationRequested) break;
            // Claim: whoever moves NextAttemptAt first owns the job until the lease passes. From here on it is finished even when
            // the API is stopping: half an expansion would show the Notifier toast again after the restart.
            var claimed = await db.PushJobs.Where(j => j.Id == d.Id && j.ExpandedAt == null && j.NextAttemptAt == d.NextAttemptAt)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.NextAttemptAt, now + Lease).SetProperty(j => j.Attempts, j => j.Attempts + 1), CancellationToken.None);
            if (claimed == 0) continue;
            var job = await db.PushJobs.FirstAsync(j => j.Id == d.Id, CancellationToken.None);
            try
            {
                await ExpandAsync(job, now, CancellationToken.None);
                job.ExpandedAt = now;
                job.LastError = null;
            }
            catch (Exception ex)
            {
                db.ChangeTracker.Clear();
                job = await db.PushJobs.FirstAsync(j => j.Id == d.Id, CancellationToken.None);
                job.LastError = job.Attempts >= PushJob.MaxExpandAttempts ? "max-attempts" : "expand-error";
                if (job.Attempts >= PushJob.MaxExpandAttempts)
                {
                    job.ExpandedAt = now;
                    log.LogError(ex, "Web push job {JobId} ({Kind}) dropped after {Attempts} expansion attempts.", job.Id, job.Kind, job.Attempts);
                }
                else job.NextAttemptAt = now.AddSeconds(Math.Min(300, 5 * Math.Pow(2, job.Attempts)));
                log.LogWarning("Web push job {JobId} ({Kind}) expansion failed: {Error}.", job.Id, job.Kind, ex.GetType().Name);
            }
            await db.SaveChangesAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            done++;
        }
        return done;
    }
}
