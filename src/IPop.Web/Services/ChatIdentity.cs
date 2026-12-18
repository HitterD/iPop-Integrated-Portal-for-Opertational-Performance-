using IPop.Application.Chat;

namespace IPop.Web.Services;

/// Who is "me" in Chat: by user id (item 237). A NIK of somebody else is admin-only data the server stops sending, so no
/// "is this mine?" or "does it mention me?" check may depend on one. The NIK is only a fallback for a payload an older server
/// built without the id twin (MentionedUserIds, TypingDto.UserId).
public static class ChatIdentity
{
    public static bool IsOwn(MessageDto m, DirectoryEmployeeDto? me)
        => me?.UserId is { } id && id != Guid.Empty && m.SenderId == id;

    public static bool IsOwn(MessageDto m, Guid? myId)
        => myId is { } id && id != Guid.Empty && m.SenderId == id;

    /// @all, or me named directly. An older server sends only NIKs, so MentionedUserIds == null falls back to them.
    public static bool MentionsMe(MessageDto m, DirectoryEmployeeDto? me)
    {
        if (m.MentionsAll) return true;
        if (me is null) return false;
        if (m.MentionedUserIds is { } ids) return me.UserId is { } id && ids.Contains(id);
        return !string.IsNullOrEmpty(me.Nik) && m.MentionedNiks.Contains(me.Nik, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsMe(TypingDto t, DirectoryEmployeeDto? me)
        => t.UserId != Guid.Empty ? me?.UserId == t.UserId
            : !string.IsNullOrEmpty(me?.Nik) && string.Equals(t.UserNik, me!.Nik, StringComparison.OrdinalIgnoreCase);
}
