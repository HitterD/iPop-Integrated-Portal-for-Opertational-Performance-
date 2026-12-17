namespace IPop.Application.Search;

/// People hits only: what the Ctrl+K preview of a person shows. Office rule (owner, 2026-12-17): Position and Nik are
/// filled by the server for an admin caller only and are null for everyone else, so an ordinary user never receives them.
/// Presence is the chat dot ("on" | "away" | "busy" | "off").
public sealed record SearchPerson(
    string? Email,
    string? Department,
    string? Division,
    string? PhotoId,
    string Presence,
    string? Position = null,
    string? Nik = null);

/// One "Frequently contacted" person on the empty search screen. ChatKey opens the DM (/chat?p=): the NIK for an admin,
/// the user id for everyone else (no NIK in a non-admin payload).
public sealed record FrequentContactDto(
    Guid Id,
    string Name,
    string Initials,
    string AvatarColor,
    string? PhotoId,
    string Presence,
    string ChatKey);
