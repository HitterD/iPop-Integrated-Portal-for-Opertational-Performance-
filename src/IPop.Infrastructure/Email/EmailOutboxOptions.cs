using Microsoft.Extensions.Configuration;

namespace IPop.Infrastructure.Email;

/// "Email:Outbox" config. Defaults are conservative for a real mail server (80 mails a minute, the rate the old fixed batch gave, one worker loop);
/// a lab with a fake sink raises them. Validated at startup so a typo fails loudly instead of hammering a mail server.
public sealed class EmailOutboxOptions
{
    public int BatchSize { get; set; } = 20;
    public int Concurrency { get; set; } = 1;
    public int MaxPerMinute { get; set; } = 80;
    public int IdleSeconds { get; set; } = 15;
    /// Must outlive one send (SmtpEmailSender times out at 20 s), else a slow send looks like a crash.
    public int LeaseSeconds { get; set; } = 120;
    public static EmailOutboxOptions Bind(IConfiguration cfg)
    {
        var o = cfg.GetSection("Email:Outbox").Get<EmailOutboxOptions>() ?? new EmailOutboxOptions();
        o.Validate();
        return o;
    }

    public void Validate()
    {
        static void Range(string name, int v, int lo, int hi)
        {
            if (v < lo || v > hi) throw new InvalidOperationException($"Email:Outbox:{name} must be {lo}-{hi} (was {v}).");
        }
        Range(nameof(BatchSize), BatchSize, 1, 200);
        Range(nameof(Concurrency), Concurrency, 1, 16);
        Range(nameof(MaxPerMinute), MaxPerMinute, 1, 6000);
        Range(nameof(IdleSeconds), IdleSeconds, 1, 300);
        Range(nameof(LeaseSeconds), LeaseSeconds, 60, 3600);
    }
}
