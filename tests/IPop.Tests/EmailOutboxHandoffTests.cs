using System.Net;
using System.Net.Sockets;
using System.Text;
using IPop.Core.Entities;
using IPop.Infrastructure.Email;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// The SMTP hand-off boundary with the real sender against an in-process fake server: a timeout or cancel AFTER the
/// message may have been accepted must never end as a retryable failure; one that is provably BEFORE it may retry.
public class EmailOutboxHandoffTests
{
    internal enum Mode { HoldAfterData, NoGreeting, AcceptAfterData, GatedGreeting }

    internal sealed class FakeSmtp : IDisposable
    {
        private readonly TcpListener _l = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Mode _mode;
        private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _data = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _greeting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseGreeting() => _greeting.TrySetResult();
        public Task Connected => _connected.Task;
        public Task ReceivedData => _data.Task;
        public int DataReceived;
        public int Port => ((IPEndPoint)_l.LocalEndpoint).Port;

        public FakeSmtp(Mode mode) { _mode = mode; _l.Start(); _ = Task.Run(AcceptLoop); }

        private async Task AcceptLoop()
        {
            try { while (!_stop.IsCancellationRequested) _ = Serve(await _l.AcceptTcpClientAsync(_stop.Token)); }
            catch { /* stopped */ }
        }

        private async Task Serve(TcpClient c)
        {
            using var _ = c;
            _connected.TrySetResult();
            var s = c.GetStream(); var buf = new byte[4096]; var seen = new StringBuilder(); var inData = false;
            async Task Say(string t) => await s.WriteAsync(Encoding.ASCII.GetBytes(t + "\r\n"), _stop.Token);
            try
            {
                if (_mode == Mode.NoGreeting) { await Task.Delay(Timeout.Infinite, _stop.Token); return; }
                if (_mode == Mode.GatedGreeting) await _greeting.Task.WaitAsync(_stop.Token);
                await Say("220 fake");
                while (!_stop.IsCancellationRequested)
                {
                    var n = await s.ReadAsync(buf, _stop.Token); if (n == 0) return;
                    seen.Append(Encoding.ASCII.GetString(buf, 0, n));
                    while (true)
                    {
                        var all = seen.ToString();
                        if (inData)
                        {
                            var end = all.IndexOf("\r\n.\r\n", StringComparison.Ordinal); if (end < 0) break;
                            seen.Remove(0, end + 5); inData = false; Interlocked.Increment(ref DataReceived);
                            _data.TrySetResult();
                            if (_mode == Mode.HoldAfterData) { await Task.Delay(Timeout.Infinite, _stop.Token); return; }
                            await Say("250 queued"); continue;
                        }
                        var i = all.IndexOf("\r\n", StringComparison.Ordinal); if (i < 0) break;
                        var line = all[..i].ToUpperInvariant(); seen.Remove(0, i + 2);
                        if (line.StartsWith("EHLO") || line.StartsWith("HELO")) await Say("250 fake");
                        else if (line == "DATA") { inData = true; await Say("354 go"); }
                        else if (line.StartsWith("QUIT")) { await Say("221 bye"); return; }
                        else await Say("250 ok");
                    }
                }
            }
            catch { /* client went away or test ended */ }
        }

        public void Dispose() { _stop.Cancel(); _l.Stop(); }
    }

    private static (EmailOutboxProcessor P, TestDb T) Build(FakeSmtp smtp, int leaseSeconds)
    {
        var t = new TestDb();
        var opts = new SmtpOptions { Host = "127.0.0.1", Port = smtp.Port, From = "sender@example.invalid", UseStartTls = false, ImplicitTls = false };
        var sender = new SmtpEmailSender(new SmtpSettingsStore(t.Db, opts, new EphemeralDataProtectionProvider()), NullLogger<SmtpEmailSender>.Instance);
        return (new EmailOutboxProcessor(t.Db, sender, NullLogger<EmailOutboxProcessor>.Instance, null, new EmailOutboxOptions { LeaseSeconds = leaseSeconds }), t);
    }

    private static async Task<Guid> Enqueue(TestDb t)
    {
        await new DbEmailQueue(t.Db).EnqueueAsync(new IPop.Application.Email.EmailMessage(["a@t.co"], "Hi", "<p>x</p>"));
        return (await t.Verify().EmailOutbox.SingleAsync()).Id;
    }

    [Fact]
    public async Task A_timeout_while_the_server_holds_its_reply_after_the_message_was_sent_ends_ambiguous_and_is_never_resent()
    {
        using var smtp = new FakeSmtp(Mode.HoldAfterData);
        var (p, t) = Build(smtp, leaseSeconds: 2);                             // outer cap = 1 s
        using var _ = t;
        var id = await Enqueue(t);

        await p.ProcessDueAsync(DateTime.UtcNow.AddSeconds(5));
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(1, smtp.DataReceived);                                    // the server really got the body
        Assert.Equal(EmailOutboxMessage.FailureAmbiguous, row.FailureKind);
        Assert.Null(row.SentAt);
        Assert.Equal(EmailOutboxMessage.MaxAttempts, row.Attempts);
        Assert.Equal(0, await p.ProcessDueAsync(DateTime.UtcNow.AddDays(1)));
        Assert.Equal(1, smtp.DataReceived);                                    // and was not sent again
    }

    [Fact]
    public async Task A_timeout_before_the_server_even_greets_is_temporary_and_retried_later()
    {
        using var smtp = new FakeSmtp(Mode.NoGreeting);
        var (p, t) = Build(smtp, leaseSeconds: 2);
        using var _ = t;
        var id = await Enqueue(t);

        await p.ProcessDueAsync(DateTime.UtcNow.AddSeconds(5));
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(0, smtp.DataReceived);
        Assert.Null(row.FailureKind);                                          // nothing was handed over: safe to retry
        Assert.Equal("smtp-timeout", row.LastError);
        Assert.True(row.NextAttemptAt > DateTime.UtcNow);
        Assert.Null(row.SendStartedAt);
    }

    [Fact]
    public async Task A_shutdown_cancel_while_the_server_holds_its_reply_is_never_resent_and_recovery_marks_it_ambiguous()
    {
        using var smtp = new FakeSmtp(Mode.HoldAfterData);
        var (p, t) = Build(smtp, leaseSeconds: 60);
        using var _ = t;
        var id = await Enqueue(t);
        using var stop = new CancellationTokenSource();
        var run = p.ProcessDueAsync(DateTime.UtcNow.AddSeconds(5), stop.Token);
        await smtp.ReceivedData.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, smtp.DataReceived);

        stop.Cancel();
        await run;
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Null(row.SentAt);
        Assert.NotNull(row.SendStartedAt);                                     // in-flight or ambiguous, never plain retryable
        Assert.True(row.FailureKind is null or EmailOutboxMessage.FailureAmbiguous);
        // The next process after the lease ended: recovery finalizes it; nothing is sent.
        Assert.Equal(0, await p.ProcessDueAsync(DateTime.UtcNow.AddMinutes(5)));
        var after = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);
        Assert.Equal(EmailOutboxMessage.FailureAmbiguous, after.FailureKind);
        Assert.Equal(1, smtp.DataReceived);
    }

    [Fact]
    public async Task A_shutdown_cancel_before_the_server_greets_hands_the_row_back_for_a_retry()
    {
        using var smtp = new FakeSmtp(Mode.NoGreeting);
        var (p, t) = Build(smtp, leaseSeconds: 60);
        using var _ = t;
        var id = await Enqueue(t);
        using var stop = new CancellationTokenSource();
        var run = p.ProcessDueAsync(DateTime.UtcNow.AddSeconds(5), stop.Token);
        await smtp.Connected.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await run;
        var row = await t.Verify().EmailOutbox.SingleAsync(m => m.Id == id);

        Assert.Equal(0, smtp.DataReceived);
        Assert.Null(row.SentAt);
        Assert.Null(row.FailureKind);                                          // provably not handed over: not marked ambiguous
        Assert.Null(row.SendStartedAt);
        Assert.Null(row.ClaimedUntil);                                         // free for the next worker at once
    }
}
