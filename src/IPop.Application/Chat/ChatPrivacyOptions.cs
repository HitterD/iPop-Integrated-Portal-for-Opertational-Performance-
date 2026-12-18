namespace IPop.Application.Chat;

/// Chat privacy switches (configuration section "Chat"). Office rule (hide-nik-position): the NIK of a colleague is admin-only data.
public sealed class ChatPrivacyOptions
{
    /// On (the default): an ordinary user never receives anybody else's NIK from Chat (REST and realtime) and cannot look a person up by NIK.
    /// An admin is never affected. Off (Chat__HideNik=false) is the emergency way back for an older client that still reads NIKs.
    public bool HideNik { get; set; } = true;
}
