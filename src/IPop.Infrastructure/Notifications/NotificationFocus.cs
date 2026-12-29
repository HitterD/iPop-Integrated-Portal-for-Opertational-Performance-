using IPop.Application.Notifications;
using IPop.Core.Entities;

namespace IPop.Infrastructure.Notifications;

/// Fills in what a notification is about, how strong it is and what it waits for. Every place that writes a delivery uses it.
public static class NotificationFocus
{
    /// <paramref name="notUrgent"/>: this person does not take URGENT from this sender; the next tag counts, or none. The chip stays.
    public static void Stamp(NotificationRequest request, NotificationDelivery delivery, DateTime now, NotificationMeta? meta = null, bool notUrgent = false)
    {
        delivery.TargetKey = meta?.TargetKey is { Length: > 0 and <= NotificationTargetKey.MaxLength } key ? key : NotificationTargetKey.Of(request.TargetUrl);
        var tags = notUrgent ? (short)(request.TagMask & ~NotificationTags.BitOf(NotificationTag.Urgent)) : request.TagMask;
        delivery.Level = NotificationTags.LevelOf(tags) ?? NotificationRules.LevelOf(request.EventType);
        (delivery.Needs, delivery.NeedsUntil) = NeedsOf(request, tags, delivery.TargetKey, now, meta);
    }

    private static (string?, DateTime?) NeedsOf(NotificationRequest request, short tags, string? targetKey, DateTime now, NotificationMeta? meta)
    {
        // A signature is asked for until the person says Done, also when the mail is URGENT or an invitation as well.
        if (NotificationTags.Has(tags, NotificationTag.Sign)) return (NotificationNeed.Sign, null);
        if (NotificationNeed.IsKnown(meta?.Needs)) return (meta!.Needs, meta.NeedsUntil);
        var (needs, until) = NotificationRules.NeedsOf(request.EventType, request.TargetUrl, now);
        until = meta?.NeedsUntil ?? until;
        // Without a key no module could ever resolve it (a delegate's copy of an invitation links to "/calendar"): then only
        // something that expires by itself may wait.
        if (needs is not null) return targetKey is null && until is null ? (null, null) : (needs, until);
        return NotificationTags.Has(tags, NotificationTag.Urgent) ? (NotificationNeed.Urgent, null) : (null, null);
    }

    /// The same facts on the state a client gets.
    public static NotificationDeliveryState WithFocus(this NotificationDeliveryState state, NotificationDelivery d, NotificationRequest? request) => state with
    {
        Tags = NotificationTags.NamesOf(request?.TagMask ?? 0), Level = d.Level, TargetKey = d.TargetKey,
        Needs = d.Needs, NeedsUntil = d.NeedsUntil, NeedsResolvedAt = d.NeedsResolvedAt, DoneAt = d.DoneAt, QuietReason = NotificationQuiet.ForClients(d.QuietReason),
        Priority = state.Priority is { } p ? NotificationEffects.PriorityOf(p, request?.TagMask ?? 0, d.Level) : null, Sound = NotificationEffects.SoundOf(request?.TagMask ?? 0, d.Level),
    };
}
