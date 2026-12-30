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

    private sealed class Current(Guid id, DateTimeOffset waitUntil)
    {
        public Guid Id { get; } = id;
        public DateTimeOffset WaitUntil { get; } = waitUntil;
        /// The Notifiers on this PC (0 or 1); null = not answered yet.
        public IReadOnlyCollection<Guid>? Mine { get; set; }
        /// Until when each Notifier of this person counts as sounding; may come before we know which one is here.
        public Dictionary<Guid, DateTimeOffset> SoundingUntil { get; } = [];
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
            ring = mine = new Current(ringId, clock.GetUtcNow() + Wait);
        }
        _ = AskAsync(mine);
        CheckIn(mine, Wait);
    }

    public void Heard(MeetingRingSoundingDto word)
    {
        Current mine;
        TimeSpan? again = null;
        lock (gate)
        {
            if (ring is not { } now || now.Id != word.RingId) return;
            mine = now;
            if (word.Sounding) again = Holds;
            else if (word.Reason == MeetingRingEvents.SoundDismissed) now.Dismissed.Add(word.DeviceId);
            else if (word.Reason == MeetingRingEvents.SoundEnded) again = AfterEnd;
            if (again is { } hold) now.SoundingUntil[word.DeviceId] = clock.GetUtcNow() + hold;
            else now.SoundingUntil.Remove(word.DeviceId);
        }
        if (again is { } t) CheckIn(mine, t);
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

    private void CheckIn(Current mine, TimeSpan after) => _ = CheckAsync(mine, after);

    private async Task CheckAsync(Current mine, TimeSpan after)
    {
        try { await Task.Delay(after, clock, mine.Over.Token); }
        catch (OperationCanceledException) { return; }
        await DecideAsync(mine);
    }

    private Task DecideAsync(Current mine)
    {
        lock (gate)
        {
            if (ring != mine) return Task.CompletedTask;
            var now = clock.GetUtcNow();
            var sound = mine.Mine is { } here
                ? !here.Any(d => mine.Dismissed.Contains(d) || mine.SoundingUntil.GetValueOrDefault(d) > now) && (here.Count == 0 || now >= mine.WaitUntil)
                : now >= mine.WaitUntil;
            if (sound == mine.Playing) return Task.CompletedTask;
            mine.Playing = sound;
            return sound ? play() : stop();
        }
    }
}
