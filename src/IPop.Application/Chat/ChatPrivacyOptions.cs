namespace IPop.Application.Chat;

/// Chat privacy switches (configuration section "Chat"). Office rule (hide-nik-position): the NIK of a colleague is admin-only data.
public sealed class ChatPrivacyOptions
{
    /// On (the default): an ordinary user never receives anybody else's NIK from Chat (REST and realtime) and cannot look a person up by NIK.
    /// An admin is never affected. Off (Chat__HideNik=false) is the emergency way back for an older client that still reads NIKs.
    public bool HideNik { get; set; } = true;

    /// For tests and CI ONLY (never set it in a deployment): a realtime payload whose type reaches a NIK field without a redaction rule makes the
    /// notifier THROW, so a new DTO with a NIK fails the build. Off (the default, production): the event is logged and dropped, never sent half
    /// redacted, and the request that caused it still succeeds (its change is already saved).
    public bool StrictRedaction { get; set; }
}
