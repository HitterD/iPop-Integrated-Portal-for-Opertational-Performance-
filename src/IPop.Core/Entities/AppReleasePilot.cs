namespace IPop.Core.Entities;

/// One person who gets an app's pilot (early) release channel. Unique per (App, Nik).
/// App is "android" (the native app, used now) or "notifier" (reserved; the Windows Notifier still
/// decides its pilots by ICT/Admin until its owner chooses to share this table).
public class AppReleasePilot
{
    public Guid Id { get; set; }
    public required string Nik { get; set; }
    /// "android" | "notifier".
    public required string App { get; set; }
    /// NIK of the admin who added this person.
    public string? AddedBy { get; set; }
    public DateTime AddedAt { get; set; }

    public const string Android = "android";
    public const string Notifier = "notifier";
}
