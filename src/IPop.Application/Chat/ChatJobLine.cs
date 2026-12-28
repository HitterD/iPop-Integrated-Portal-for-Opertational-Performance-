namespace IPop.Application.Chat;

/// The small line under a person's name in Chat (bubble head, DM header, Group info > Members), approved mockup c-job-title.
/// "Position · Department" when both exist, whichever exists when only one does, null when neither (no row, no empty space).
/// Office policy: Position only reaches an Admin (the server leaves MemberDto.Position null for everyone else), so for a
/// normal user this is the Department alone. NIK is never shown here.
public static class ChatJobLine
{
    public const string Separator = " · ";

    /// Position the admin typed, else what HRIS said at insert time (User.HrisPosition). Blank counts as missing.
    public static string? PickPosition(string? position, string? hrisPosition)
        => Clean(position) ?? Clean(hrisPosition);

    public static string? Compose(string? position, string? department)
    {
        var p = Clean(position);
        var d = Clean(department);
        return p is not null && d is not null ? p + Separator + d : p ?? d;
    }

    public static string? Of(MemberDto? member) => member is null ? null : Compose(member.Position, member.Department);

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
