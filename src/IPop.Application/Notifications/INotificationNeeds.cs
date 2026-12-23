namespace IPop.Application.Notifications;

/// Needs action, from the module's side. Call it after your own change is saved and committed (not inside an open transaction).
/// Pass CancellationToken.None: with the request's token, a browser that closes right after your save leaves the action open.
/// Both calls may be repeated, and never throw: a failure is logged and the person can still press Done.
public interface INotificationNeeds
{
    /// These people did what was asked (answered, confirmed, replied…): their notifications about it no longer need action.
    /// Read/unread does not change. <paramref name="targetKey"/>: NotificationTargetKey.For("task", id) and so on.
    Task ResolveAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, CancellationToken ct);

    /// Same, but only notifications created up to <paramref name="createdUpTo"/> (UTC, inclusive). For a module that looks first
    /// and closes afterwards: take DateTime.UtcNow before looking, and news that arrives in between keeps needing action.
    /// The default implementation drops the limit (test fakes); NotificationNeeds applies it.
    Task ResolveAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime createdUpTo, CancellationToken ct) =>
        ResolveAsync(userIds, targetKey, needs, ct);

    /// Notifications already sent turn out to need an action (a mail that became a meeting invitation). Never reopens one that
    /// was resolved, and keeps an action the notification already waits for, except "urgent", which gives way.
    Task RequireAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime? until, CancellationToken ct);
}
