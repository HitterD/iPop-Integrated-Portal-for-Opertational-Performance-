using System.Threading.Channels;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notifications.Push;

/// Web Push producers write a durable <see cref="PushJob"/> (references only) to the database;
/// <see cref="PushWorker"/> expands and sends it with per-browser retry. This singleton only
/// wakes the worker so a toast leaves within milliseconds; the timer covers retries and restarts.
public sealed class PushQueue
{
    private readonly Channel<bool>[] signals = [.. Enum.GetValues<PushLane>().Select(_ =>
        Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite }))];

    /// There is a new job.
    public void Notify() => signals[(int)PushLane.Expand].Writer.TryWrite(true);

    /// Jobs were expanded: there is something to send.
    internal void NotifySenders()
    {
        foreach (var lane in new[] { PushLane.SendCall, PushLane.SendUrgent, PushLane.SendNew, PushLane.SendBacklog }) signals[(int)lane].Writer.TryWrite(true);
    }

    /// True when woken, false when the time passed.
    internal async Task<bool> WaitAsync(PushLane lane, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { return await signals[(int)lane].Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    /// Stages a job in the caller's unit of work (saved with the caller's next SaveChanges).
    /// Call <see cref="Notify"/> after that save commits.
    public static PushJob Add(IPopDbContext db, string kind, Guid? refId, IEnumerable<Guid>? userIds = null,
        string? eventType = null, string? priority = null, string? title = null)
    {
        var now = DateTime.UtcNow;
        var job = new PushJob
        {
            Id = Guid.NewGuid(), Kind = kind, RefId = refId,
            UserIds = userIds is null ? null : PushDispatcher.JoinIds(userIds),
            EventType = eventType, Priority = priority, Title = title is { Length: > 300 } ? title[..300] : title,
            CreatedAt = now, NextAttemptAt = now,
        };
        db.PushJobs.Add(job);
        return job;
    }

    /// Persists a job on its own (the source change was already committed) and wakes the worker.
    /// Returns once the intent is durable.
    public async Task<Guid> EnqueueAsync(IPopDbContext db, string kind, Guid? refId, CancellationToken ct,
        IEnumerable<Guid>? userIds = null, string? eventType = null, string? priority = null, string? title = null)
    {
        var job = Add(db, kind, refId, userIds, eventType, priority, title);
        try { await db.SaveChangesAsync(ct); }
        catch
        {
            // Leave the caller's unit of work as it was: only the unsaved job is dropped.
            db.Entry(job).State = Microsoft.EntityFrameworkCore.EntityState.Detached;
            throw;
        }
        Notify();
        return job.Id;
    }
}

public sealed class PushWorker(PushQueue queue, IServiceScopeFactory scopes, ILogger<PushWorker> log) : BackgroundService
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PurgeEvery = TimeSpan.FromHours(1);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enum.GetValues<PushLane>().Select(lane => RunAsync(lane, stoppingToken)));

    private async Task RunAsync(PushLane lane, CancellationToken stoppingToken)
    {
        var nextPurge = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                int processed;
                do
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var dispatcher = scope.ServiceProvider.GetRequiredService<PushDispatcher>();
                    processed = await dispatcher.ProcessAsync(lane, DateTime.UtcNow, stoppingToken);
                    if (processed > 0 && lane is PushLane.Expand or PushLane.ExpandBacklog) queue.NotifySenders();
                    if (lane == PushLane.ExpandBacklog && DateTime.UtcNow >= nextPurge)
                    {
                        nextPurge = DateTime.UtcNow + PurgeEvery;
                        await dispatcher.PurgeAsync(DateTime.UtcNow, stoppingToken);
                    }
                } while (processed > 0 && !stoppingToken.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogError("Web push outbox pass ({Lane}) failed ({Error}); will retry.", lane, ex.GetType().Name);
            }
            try { await queue.WaitAsync(lane, Idle, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
