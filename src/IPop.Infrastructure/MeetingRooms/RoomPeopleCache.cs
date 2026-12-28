using IPop.Infrastructure.Calls;

namespace IPop.Infrastructure.MeetingRooms;

/// Who LiveKit says is in each media room, shared by everyone who looks at the room list (singleton). Requests at the same
/// moment wait for one question; its answer is reused for <see cref="Keep"/>. ONLY the list reads it: joining, chat, recording
/// and the workers ask LiveKit themselves. It holds nothing about the viewer: no role, title or passcode.
public sealed class RoomPeopleCache(TimeProvider? timeProvider = null)
{
    public static readonly TimeSpan Keep = TimeSpan.FromSeconds(2);

    private sealed class Entry
    {
        public Task<IReadOnlyList<LiveKitParticipant>?> People = null!;
        public long? AnsweredAt;
    }

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<string, Entry> entries = [];

    /// <paramref name="ask"/> must not use the caller's DbContext or cancellation: others may still wait after the caller has gone.
    public Task<IReadOnlyList<LiveKitParticipant>?> GetAsync(string mediaRoom, Func<Task<IReadOnlyList<LiveKitParticipant>?>> ask, CancellationToken ct)
    {
        Entry entry;
        lock (entries)
        {
            foreach (var old in entries.Where(e => Expired(e.Value)).Select(e => e.Key).ToList()) entries.Remove(old);
            if (!entries.TryGetValue(mediaRoom, out entry!))
            {
                var asked = entries[mediaRoom] = entry = new Entry();
                asked.People = Task.Run(async () =>
                {
                    var people = await ask();
                    lock (entries) asked.AnsweredAt = clock.GetTimestamp();
                    return people;
                }, CancellationToken.None);
            }
        }
        return entry.People.WaitAsync(ct);
    }

    private bool Expired(Entry e) => e.People.IsFaulted || (e.AnsweredAt is { } at && clock.GetElapsedTime(at) >= Keep);
}
