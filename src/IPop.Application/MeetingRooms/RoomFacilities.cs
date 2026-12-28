namespace IPop.Application.MeetingRooms;

/// Calls clarity §4: what is in a meeting room, filled in by an admin (Admin → Meeting rooms) and shown on the Meeting
/// Rooms tab. Stored on HallRoom.Facilities as comma-separated codes; the order below is the display order.
public static class RoomFacilities
{
    public const string Tv = "tv", Whiteboard = "whiteboard", VideoConf = "video_conf", ConfMic = "conf_mic", Speakerphone = "speakerphone";

    /// Every known code with its English label, in display order.
    public static readonly IReadOnlyList<(string Code, string Label)> All =
    [
        (Tv, "TV screen"), (Whiteboard, "Whiteboard"), (VideoConf, "Video conferencing"),
        (ConfMic, "Conference mic"), (Speakerphone, "Speakerphone"),
    ];

    public static string? Label(string code) => All.FirstOrDefault(f => f.Code == code).Label;

    /// Known codes only, de-duplicated, in display order (unknown or blank entries are dropped).
    public static IReadOnlyList<string> Normalize(IEnumerable<string?>? codes)
    {
        var wanted = (codes ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim().ToLowerInvariant()).ToHashSet();
        return All.Where(f => wanted.Contains(f.Code)).Select(f => f.Code).ToList();
    }

    /// The stored column value for <paramref name="codes"/>; null when there are none.
    public static string? Store(IEnumerable<string?>? codes) => Normalize(codes) is { Count: > 0 } list ? string.Join(',', list) : null;

    /// The codes saved in the column (null/empty = none).
    public static IReadOnlyList<string> Parse(string? stored) => Normalize(stored?.Split(','));

    /// True when every entry is a known code (the admin API refuses anything else).
    public static bool AllKnown(IEnumerable<string?>? codes) =>
        (codes ?? []).All(c => c is not null && All.Any(f => f.Code == c.Trim().ToLowerInvariant()));
}

/// Admin → Meeting rooms: one room's seats and facilities. Seats null = not filled in.
public record RoomDetailsDto(string Key, string Name, int? Seats, IReadOnlyList<string> Facilities);
