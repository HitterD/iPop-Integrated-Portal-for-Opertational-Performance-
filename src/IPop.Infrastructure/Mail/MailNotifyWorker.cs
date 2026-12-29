using System.Threading.Channels;
using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Mail;

/// Wakes <see cref="MailNotifyWorker"/> as soon as a send queues a <see cref="IPop.Core.Entities.MailNotifyJob"/>,
/// so small mails still notify within milliseconds; the timer only covers retries and restarts.
public sealed class MailNotifySignal
{
    private readonly Channel<bool> _ch = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Notify() => _ch.Writer.TryWrite(true);

    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await _ch.Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}

/// Drains the durable "new mail" notification queue (badges, banners, push) with retry.
public sealed class MailNotifyWorker(IServiceScopeFactory scopes, MailNotifySignal signal, ILogger<MailNotifyWorker> log) : BackgroundService
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(15);

    /// Mails handled at the same time, each with its own database connection. Only this loop picks, so none is taken twice here.
    private const int AtOnce = 3;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                int processed;
                do
                {
                    var due = await DueAsync(stoppingToken);
                    processed = 0;
                    await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = stoppingToken }, async (id, ct) =>
                    {
                        try
                        {
                            await using var scope = scopes.CreateAsyncScope();
                            await scope.ServiceProvider.GetRequiredService<IMailService>().ProcessNotifyJobsAsync(ct, id);
                            Interlocked.Increment(ref processed);
                        }
                        // One that cannot be saved must not hold back the others; it is still due and comes again.
                        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Mail notification job {JobId} failed; will retry", id); }
                    });
                } while (processed > 0 && !stoppingToken.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Mail notification queue failed; will retry");
            }
            try { await signal.WaitAsync(Idle, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<List<Guid>> DueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var now = DateTime.UtcNow;
        return await scope.ServiceProvider.GetRequiredService<IPopDbContext>().MailNotifyJobs.AsNoTracking()
            .Where(j => j.DoneAt == null && j.NextAttemptAt <= now && j.Attempts < MailNotifyJob.MaxAttempts)
            .OrderBy(j => j.NextAttemptAt).Take(30).Select(j => j.Id).ToListAsync(ct);
    }
}
