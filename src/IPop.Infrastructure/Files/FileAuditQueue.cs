using System.Threading.Channels;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Files;

/// <summary>
/// Files audit rows wait here instead of being saved inside the request (audit item 62, F-3): a folder open no longer
/// pays a database round trip for its own audit line. <see cref="FileAuditWriter"/> saves them in batches.
/// The queue holds at most <see cref="DefaultCapacity"/> rows, so a long database outage cannot eat the API's memory;
/// when it is full <see cref="TryEnqueue"/> says so and the caller saves that row itself, in the request (the way every
/// audit row was saved before the queue existed). No row is ever dropped without being written.
/// </summary>
public sealed class FileAuditQueue(int capacity = FileAuditQueue.DefaultCapacity)
{
    public const int DefaultCapacity = 50_000;

    private readonly Channel<AuditLog> _channel = Channel.CreateBounded<AuditLog>(
        new BoundedChannelOptions(Math.Max(1, capacity)) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });   // Wait: a full queue makes TryWrite return false (DropWrite would say true and discard the row)

    /// <returns>False when the queue is full: the caller must write the row itself.</returns>
    public bool TryEnqueue(AuditLog row) => _channel.Writer.TryWrite(row);

    /// <summary>Puts a row back (a save failed during shutdown). Same result as <see cref="TryEnqueue"/>.</summary>
    public bool Enqueue(AuditLog row) => TryEnqueue(row);

    public ChannelReader<AuditLog> Reader => _channel.Reader;
}

public sealed class FileAuditWriter(FileAuditQueue queue, IServiceScopeFactory scopes, ILogger<FileAuditWriter> log) : BackgroundService
{
    /// <summary>How long a burst may gather before it is saved: one save covers a whole folder-click spree.</summary>
    public static readonly TimeSpan BatchWindow = TimeSpan.FromMilliseconds(250);
    public const int MaxBatch = 200;
    /// <summary>Wait before a failed save is tried again.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>Clock behind <see cref="BatchWindow"/>; tests swap in a fake one so no wall-clock wait decides the outcome.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await queue.Reader.WaitToReadAsync(stoppingToken))
            {
                await Task.Delay(BatchWindow, Time, stoppingToken);
                await DrainAsync(retryUntil: stoppingToken);
            }
        }
        catch (OperationCanceledException) { /* stopping: StopAsync flushes what is left */ }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        // Rows queued in the last moments: one bounded try, so a dead database cannot hold the shutdown.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        await DrainAsync(retryUntil: limit.Token, attemptsPerBatch: 3);
    }

    /// <summary>Saves everything queued so far, <see cref="MaxBatch"/> rows per save. Public so tests need no clock.</summary>
    public async Task DrainAsync(CancellationToken retryUntil = default, int attemptsPerBatch = int.MaxValue)
    {
        var batch = new List<AuditLog>(MaxBatch);
        while (queue.Reader.TryRead(out var row))
        {
            batch.Add(row);
            if (batch.Count >= MaxBatch) { await SaveAsync(batch, retryUntil, attemptsPerBatch); batch.Clear(); }
        }
        if (batch.Count > 0) await SaveAsync(batch, retryUntil, attemptsPerBatch);
    }

    private async Task SaveAsync(List<AuditLog> batch, CancellationToken retryUntil, int attempts)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<IPopDbContext>();
                db.AuditLogs.AddRange(batch);
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (Exception ex) when (attempt < attempts && !retryUntil.IsCancellationRequested)
            {
                log.LogWarning(ex, "Files audit save failed (attempt {Attempt}); {Rows} rows kept for a retry.", attempt, batch.Count);
                try { await Task.Delay(RetryDelay, retryUntil); }
                catch (OperationCanceledException) { }
            }
            catch (Exception ex)
            {
                if (attempts == int.MaxValue)
                {
                    // The host is stopping while the database is down: back in the queue, for StopAsync's last try.
                    foreach (var r in batch)
                        if (!queue.Enqueue(r)) log.LogError("Files audit row lost: {At:o} {Nik} {Action} {Entity}", r.CreatedAt, r.ActorNik, r.Action, r.EntityId);
                    return;
                }
                // The last try failed too: the rows go to the log rather than vanishing without a trace.
                foreach (var r in batch) log.LogError("Files audit row lost: {At:o} {Nik} {Action} {Entity}", r.CreatedAt, r.ActorNik, r.Action, r.EntityId);
                log.LogError(ex, "Files audit rows could not be saved.");
                return;
            }
        }
    }
}
