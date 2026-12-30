using IPop.Application.MeetingRooms;

namespace IPop.Web.Services;

/// Who makes the sound of a meeting ring: the iPop Notifier on this PC, as long as it says it is really sounding, else this tab.
/// Two at once is better than none, so any doubt (no answer, an old version, another PC, a lost connection) means this tab sounds.
/// The card itself always shows. Contract: ipop-meeting-facts/kontrak-dering-dobel.md.
public sealed class MeetingRingSound(Func<Task<IReadOnlyCollection<Guid>>> askThisPc, Func<Task> play, Func<Task> stop, TimeProvider? time = null)
{
    /// How long the sound waits for the Notifier's first word, from the moment the ring came.
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(1.5);
    /// The Notifier says it again every 2 seconds; silent this long = it is not sounding any more.
    public static readonly TimeSpan Holds = TimeSpan.FromSeconds(5);
    /// "ended" comes just before the answer that takes the card away: no blip in between.
    public static readonly TimeSpan AfterEnd = TimeSpan.FromSeconds(1);

    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly Lock gate = new();
    private Current? ring;

    /// Moments are clock.GetTimestamp(), which only runs forward: the PC's own clock may be set back while it rings.
    private long In(TimeSpan span) => clock.GetTimestamp() + (long)(span.TotalSeconds * clock.TimestampFrequency);

    private sealed class Current(Guid id, long waitUntil)
    {
        public Guid Id { get; } = id;
        public long WaitUntil { get; } = waitUntil;
        /// The Notifiers on this PC (0 or 1); null = not answered yet.
        public IReadOnlyCollection<Guid>? Mine { get; set; }
        /// Until when each Notifier of this person counts as sounding; may come before we know which one is here.
        public Dictionary<Guid, long> SoundingUntil { get; } = [];
        /// Closed there with X: seen, so this ring stays silent here too.
        public HashSet<Guid> Dismissed { get; } = [];
        public bool Playing { get; set; }
        public CancellationTokenSource Over { get; } = new();
    }

    /// A ring card came up. Returns at once: the hub must stay free to deliver the Notifier's word.
    public void Start(Guid ringId)
    {
        Current mine;
        lock (gate)
        {
            ring?.Over.Cancel();
            ring = mine = new Current(ringId, In(Wait));
        }
        _ = AskAsync(mine);
        _ = CheckAtAsync(mine, mine.WaitUntil);
    }

    public void Heard(MeetingRingSoundingDto word)
    {
        Current mine;
        long? until = null;
        lock (gate)
        {
            if (ring is not { } now || now.Id != word.RingId) return;
            mine = now;
            if (word.Sounding) until = In(Holds);
            else if (word.Reason == MeetingRingEvents.SoundDismissed) now.Dismissed.Add(word.DeviceId);
            else if (word.Reason == MeetingRingEvents.SoundEnded) until = In(AfterEnd);
            if (until is { } hold) now.SoundingUntil[word.DeviceId] = hold;
            else now.SoundingUntil.Remove(word.DeviceId);
        }
        if (until is { } at) _ = CheckAtAsync(mine, at);
        _ = DecideAsync(mine);
    }

    /// The card is gone. Whoever closed it stops the tones: a call may be ringing by now.
    public void End()
    {
        lock (gate) { ring?.Over.Cancel(); ring = null; }
    }

    private async Task AskAsync(Current mine)
    {
        IReadOnlyCollection<Guid> here = [];
        try { here = await askThisPc(); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException) { }
        lock (gate) mine.Mine = here;
        await DecideAsync(mine);
    }

    /// Looks again once that moment has really passed: a timer may fire a little early, and then nothing would look any more.
    private async Task CheckAtAsync(Current mine, long moment)
    {
        try
        {
            while (clock.GetElapsedTime(clock.GetTimestamp(), moment) is { Ticks: > 0 } left)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(left.TotalMilliseconds)), clock, mine.Over.Token);
        }
        catch (OperationCanceledException) { return; }
        await DecideAsync(mine);
    }

    private Task DecideAsync(Current mine)
    {
        lock (gate)
        {
            if (ring != mine) return Task.CompletedTask;
            var now = clock.GetTimestamp();
            var sound = mine.Mine is { } here
                ? !here.Any(d => mine.Dismissed.Contains(d) || mine.SoundingUntil.GetValueOrDefault(d) > now) && (here.Count == 0 || now >= mine.WaitUntil)
                : now >= mine.WaitUntil;
            if (sound == mine.Playing) return Task.CompletedTask;
            mine.Playing = sound;
            return sound ? play() : stop();
        }
    }
}
