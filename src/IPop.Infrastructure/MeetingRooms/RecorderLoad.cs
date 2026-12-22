using Microsoft.Extensions.Configuration;

namespace IPop.Infrastructure.MeetingRooms;

/// How many server recordings fit at once. LiveKit has no call for "is a recorder free", so it is either set
/// (MeetingRooms:ServerRecorders, measured in the load test) or learned: when a recorder refused while n others were running,
/// n counts as full for the next ten minutes. Singleton, in memory.
public sealed class RecorderLoad(TimeProvider? time = null)
{
    public const string ConfigKey = "MeetingRooms:ServerRecorders";
    public static readonly TimeSpan Remember = TimeSpan.FromMinutes(10);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly object gate = new();
    private int fullAt;
    private DateTimeOffset until;

    public bool IsFull(IConfiguration config, int running)
    {
        if (int.TryParse(config[ConfigKey], out var max) && max > 0) return running >= max;
        lock (gate) return clock.GetUtcNow() < until && running >= fullAt;
    }

    /// With nothing running (429 from an overloaded recorder) nothing is learned: the next click must try again.
    public void Refused(int running)
    {
        if (running <= 0) return;
        lock (gate) { fullAt = running; until = clock.GetUtcNow() + Remember; }
    }
}
