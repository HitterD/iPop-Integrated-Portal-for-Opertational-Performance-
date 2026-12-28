using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// An API restart drops every PC in the same instant; they must not all come back in the same second (N1).
public class NotifierReconnectDelayTests
{
    private const int Pcs = 100;

    /// When each PC gets through, in seconds after the drop, when the API answers again at <paramref name="backAt"/>.
    private static List<double> Reconnects(double backAt) => [.. Enumerable.Range(0, Pcs).Select(pc =>
    {
        var random = new Random(pc);
        var at = 0d;
        for (var attempt = 0; at < backAt; attempt++) at += ReconnectDelay.Retry(attempt, random).TotalSeconds;
        return at;
    })];

    private static int BusiestSecond(List<double> times) => times.GroupBy(t => (int)t).Max(g => g.Count());

    [Theory]
    [InlineData(10)]
    [InlineData(39)]
    [InlineData(120)]
    public void Pcs_dropped_together_do_not_come_back_in_the_same_second(double backAt) =>
        Assert.InRange(BusiestSecond(Reconnects(backAt)), 1, Pcs / 3);

    [Theory]
    [InlineData(0, 2, 2)] // a short blip is not slower than before
    [InlineData(1, 3.5, 7)]
    [InlineData(2, 6, 12)]
    [InlineData(6, 15, 30)]
    [InlineData(1000, 15, 30)]
    public void A_retry_never_waits_longer_than_its_step_and_never_over_30_seconds(long retries, double min, double max)
    {
        var random = new Random(1);
        Assert.All(Enumerable.Range(0, 1000), _ => Assert.InRange(ReconnectDelay.Retry(retries, random).TotalSeconds, min, max));
    }
}
