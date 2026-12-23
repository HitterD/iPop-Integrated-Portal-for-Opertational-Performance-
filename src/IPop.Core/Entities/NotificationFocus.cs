namespace IPop.Core.Entities;

/// "Don't treat as urgent from this sender": one person's rule about one sender.
public class NotificationSenderRule
{
    public const string NotUrgent = "not_urgent";

    public Guid UserId { get; set; }
    public Guid SenderId { get; set; }
    public string Rule { get; set; } = NotUrgent;
    public DateTime CreatedAt { get; set; }
}

/// An admin's correction of who gets Important only by default. Wins over what the job title says; the person's own choice
/// (NotificationPreference.ImportantOnly) wins over both. Never sent to anyone but admins.
public class ImportantOnlyOverride
{
    public Guid UserId { get; set; }
    public bool Auto { get; set; }
    public Guid? SetById { get; set; }
    public DateTime SetAt { get; set; }
}
