namespace IPop.Application.Search;

/// Avatar tint for a person, computed on the server so a People payload does not have to carry the NIK the client
/// hashes for it. Must stay identical to IPop.Web.Models.AvatarPalette.For (a test compares the two).
public static class PeopleAvatar
{
    private static readonly string[] Colors = ["#2e7d5b", "#7d5ba6", "#8a6d3b", "#b3543f", "#4f6d8f", "#5b7d2e"];

    /// Item 230 step C: a person's tint is keyed by user id ("D" format), the same key IPop.Web.Models.AvatarPalette.For(Guid?)
    /// and PersonAvatar UserId= use, so a server-shaded hit and a client-shaded avatar of one person match.
    public static string ColorFor(Guid userId) => ColorFor(userId.ToString("D"));

    public static string ColorFor(string? key)
    {
        if (string.IsNullOrEmpty(key)) return Colors[0];
        unchecked
        {
            var h = 17;
            foreach (var ch in key) h = h * 31 + ch;
            return Colors[(h & 0x7FFFFFFF) % Colors.Length];
        }
    }
}
