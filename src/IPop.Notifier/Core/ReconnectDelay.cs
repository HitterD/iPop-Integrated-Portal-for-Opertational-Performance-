namespace IPop.Notifier.Core;

/// The waits around a lost connection. Every PC loses it at the same moment (an API restart), so fixed waits brought
/// them all back in the same second. Pure, no Windows parts (compiled into IPop.Tests).
public static class ReconnectDelay
{
    private const int MaxSeconds = 30;

    /// 2, then 7, 12 … seconds up to 30. The first stays at 2 so a short blip is back as quickly as ever.
    public static TimeSpan Retry(long previousRetries, Random random) =>
        previousRetries == 0 ? TimeSpan.FromSeconds(2) : Spread(2 + previousRetries * 5, random);

    /// A random part of up to half is cut off, so no PC ever waits longer than the step itself.
    public static TimeSpan Spread(double seconds, Random random) =>
        TimeSpan.FromSeconds(Math.Min(MaxSeconds, seconds) * (1 - random.NextDouble() / 2));

    /// The reads after a reconnect (focus settings, inbox) wait 0 to 10 s. Live events are not held back.
    public static TimeSpan CatchUp(Random random) => TimeSpan.FromSeconds(random.NextDouble() * 10);
}
