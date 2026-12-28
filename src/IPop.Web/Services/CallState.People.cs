using IPop.Application.Calls;

namespace IPop.Web.Services;

/// Who is who in a call. Office rule: a NIK is admin-only, so the server sends other people's NIK as "" and
/// clients key people by user id (split out of CallState.cs, which is over the size limit).
public partial class CallState
{
    public CallParticipantDto? ActiveMe =>
        Current?.Participants.FirstOrDefault(IsMe);

    public CallParticipantDto? RemotePeer =>
        Current?.Participants.FirstOrDefault(p => !IsMe(p));

    /// Is this participant me? By user id: a NIK is admin-only, so the server sends other people's as "".
    /// The NIK is only the fallback for rows without an id (a scheduled meeting whose LiveKit identity is a NIK).
    public bool IsMe(CallParticipantDto p)
    {
        if (_auth.Me is not { } me) return false;
        if (p.UserId != Guid.Empty && me.UserId is { } myId) return p.UserId == myId;
        return !string.IsNullOrEmpty(p.Nik) && p.Nik == me.Nik;
    }

    /// The key of a participant in <see cref="GroupMedia"/>: the LiveKit identity, which is the user id
    /// (a NIK only for a scheduled meeting row that has no user id).
    public static string MediaKey(CallParticipantDto p) => p.UserId != Guid.Empty ? p.UserId.ToString() : p.Nik ?? "";

    /// The user id to hand an avatar (photo, colour and full-size viewer by id); null for a row without one
    /// (a scheduled meeting whose LiveKit identity is still a NIK), which then falls back to <see cref="AvatarNik"/>.
    public static Guid? AvatarId(CallParticipantDto? p) => p is null || p.UserId == Guid.Empty ? null : p.UserId;

    /// The NIK to hand an avatar: null when the server left it empty, so the avatar colour falls back to the name
    /// instead of every hidden person getting the colour of "".
    public static string? AvatarNik(string? nik) => string.IsNullOrEmpty(nik) ? null : nik;
}
