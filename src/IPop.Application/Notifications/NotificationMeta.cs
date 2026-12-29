namespace IPop.Application.Notifications;

/// The four official mail tags that change how a notification behaves, strongest first. Any other tag never comes here.
public enum NotificationTag { Urgent, Sign, Kpi, Info }

/// What a module may add to a notification it publishes. Everything left out is worked out from the event type and the link
/// (NotificationRules, NotificationTargetKey). Outside gateway clients cannot send this.
/// <param name="TargetKey">Only when the link does not name the thing itself (a room meeting's reminder: "meeting:{id}").</param>
/// <param name="Needs">One of <see cref="NotificationNeed"/>; an unknown value is ignored.</param>
/// <param name="NeedsUntil">When the action is pointless anyway (the meeting is over).</param>
/// <param name="Silent">Only a line in the list: no pop-up, sound or push (a task that is due today).</param>
public sealed record NotificationMeta(IReadOnlyList<NotificationTag>? Tags = null, string? TargetKey = null,
    string? Needs = null, DateTime? NeedsUntil = null, bool Silent = false);

/// What a notification waits for (NotificationDelivery.Needs).
public static class NotificationNeed
{
    public const string Reply = "reply", Sign = "sign", Rsvp = "rsvp", Ack = "ack", Task = "task", Call = "call", Urgent = "urgent",
        Download = "download";   // edits that were not saved, until NeedsUntil (KeptEditNotice)

    private static readonly string[] All = [Reply, Sign, Rsvp, Ack, Task, Call, Urgent, Download];
    public static bool IsKnown(string? needs) => needs is not null && All.Contains(needs);
}

/// Tags as stored (NotificationRequest.TagMask) and as sent to clients ("urgent", "sign", "kpi", "info").
public static class NotificationTags
{
    private static readonly NotificationTag[] Strongest = [NotificationTag.Urgent, NotificationTag.Sign, NotificationTag.Kpi, NotificationTag.Info];

    public static string NameOf(NotificationTag tag) => tag switch
    {
        NotificationTag.Urgent => "urgent",
        NotificationTag.Sign => "sign",
        NotificationTag.Kpi => "kpi",
        _ => "info",
    };

    public static short BitOf(NotificationTag tag) => (short)(1 << (int)tag);   // 1 URGENT, 2 SIGN, 4 KPI, 8 INFO
    public static bool Has(short mask, NotificationTag tag) => (mask & BitOf(tag)) != 0;

    public static short MaskOf(IEnumerable<NotificationTag>? tags) =>
        (short)(tags ?? []).Where(t => Strongest.Contains(t)).Aggregate(0, (m, t) => m | (ushort)BitOf(t));

    /// Strongest first; null when there is none, so an untagged notification says nothing about tags.
    public static IReadOnlyList<string>? NamesOf(short mask) =>
        mask == 0 ? null : Strongest.Where(t => Has(mask, t)).Select(NameOf).ToList();

    /// Several tags count as the strongest one.
    public static string? LevelOf(short mask) => NamesOf(mask) is { Count: > 0 } names ? names[0] : null;
}
