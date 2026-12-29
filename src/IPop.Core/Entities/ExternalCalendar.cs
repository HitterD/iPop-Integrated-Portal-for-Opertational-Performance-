namespace IPop.Core.Entities;

/// A calendar account a user connected to import events one way into iPop (#110): MDaemon over CalDAV with an
/// App Password, or Google Calendar over OAuth. Imported events are read-only <see cref="CalendarEvent"/> mirrors
/// (Source = provider, ExternalAccountId = this row) and are deleted when the account is disconnected or rejected.
public class ExternalCalendarAccount
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    /// <see cref="ExternalCalendarProviders"/>: "mdaemon" | "google".
    public required string Provider { get; set; }
    public required string AccountEmail { get; set; }
    /// The MDaemon App Password or the Google refresh token, encrypted with Data Protection
    /// (purpose "IPop.ExternalCalendar.v1"). Never logged, never returned by the API.
    public required string ProtectedSecret { get; set; }
    /// JSON array of the account's calendars: [{ "id", "name", "selected" }]. Id = CalDAV collection href or Google calendar id.
    public string CalendarsJson { get; set; } = "[]";
    /// New mirrored events are Private (Busy for everyone) unless the owner turns this off ("follow my sharing settings").
    public bool DefaultPrivate { get; set; } = true;
    /// Set when the server rejected the credential (401 / invalid_grant): sync stops until the user reconnects.
    public bool IsInvalid { get; set; }
    public string? LastError { get; set; }
    public DateTime? InvalidatedAt { get; set; }
    public DateTime? LastSyncedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public User User { get; set; } = default!;
}

public static class ExternalCalendarProviders
{
    public const string Mdaemon = "mdaemon";
    public const string Google = "google";

    public static bool IsKnown(string? provider) => provider is Mdaemon or Google;
    public static string Label(string? provider) => provider switch { Mdaemon => "Outlook Calendar", Google => "Google", _ => "Calendar" };
}

/// A user's tokenised read-only ICS feed of their own iPop calendar (LAN only). Only the SHA-256 of the token is
/// stored; the raw token is shown once when created. Revoked feeds keep the row (RevokedAt) and stop answering.
public class CalendarIcsFeed
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    /// Lower-case hex SHA-256 of the raw token (unique).
    public required string TokenHash { get; set; }
    /// False = "Busy only" (SUMMARY:Busy, no place or notes); true = titles, places and notes.
    public bool IncludeDetails { get; set; }
    public DateTime? LastFetchedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? RevokedAt { get; set; }

    public User User { get; set; } = default!;
}
