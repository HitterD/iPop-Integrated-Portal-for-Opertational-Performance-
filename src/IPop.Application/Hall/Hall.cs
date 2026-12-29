namespace IPop.Application.Hall;

public static class HallLimits
{
    public const int RoomCapacity = 20;
}

/// Meeting rooms are booked through ordinary meetings whose Location is "SJA Hall · {Room name}". One helper
/// writes and reads that form so the meeting forms, the rooms tab and the conflict check agree.
public static class HallBooking
{
    public const string Prefix = "SJA Hall · ";
    /// Config key of the switch for rooms 6–10 (env MeetingRooms__TenRooms). Only the value "true" opens them.
    public const string TenRoomsKey = "MeetingRooms:TenRooms";

    /// Every room iPop knows, open or not: names, colours and drawings (a saved recording keeps its room's name). In hall order.
    public static readonly (string Key, string Name)[] All =
    [
        ("robusta", "Robusta"), ("arabika", "Arabika"), ("kalosi", "Kalosi"), ("kapal-api", "Kapal Api"), ("toraja", "Toraja"),
        ("gayo", "Gayo"), ("mandailing", "Mandailing"), ("kintamani", "Kintamani"), ("flores", "Flores"), ("liberika", "Liberika"),
    ];
    private static readonly (string Key, string Name)[] FirstFive = All[..5];

    /// Rooms 6–10 stay closed until the load test passes. The API sets it once at startup from <see cref="TenRoomsKey"/>; while
    /// false the new rooms do not exist for any endpoint, booking or worker. The web client sets it to recognise every room's
    /// location, and lists only the rooms the API answers.
    public static bool TenRoomsOpen { get; set; }

    /// The rooms that are open.
    public static (string Key, string Name)[] Rooms => TenRoomsOpen ? All : FirstFive;

    /// The room's name whether it is open or not; null for an unknown key.
    public static string? NameOf(string? key) => All.FirstOrDefault(r => r.Key == key).Name;

    public static string Location(string roomName) => Prefix + roomName;

    /// A room meeting's page in Calls &amp; Meetings, and the same address asking to join it. The join link names the MEETING, so it
    /// never lands in whatever else holds the room; an older client ignores join=1 and shows the page with its Join button.
    public static string DetailUrl(Guid meetingId) => $"/calls?tab=scheduled&meeting={meetingId}";
    public static string JoinUrl(Guid meetingId) => DetailUrl(meetingId) + "&join=1";

    /// The hall room key for a meeting location, or null when it is not a hall room. Case and spacing are forgiven.
    public static string? RoomKey(string? location) => KeyIn(Rooms, location);

    /// The same for every room iPop knows, also one that is closed now (<see cref="TenRoomsOpen"/>).
    public static string? KnownRoomKey(string? location) => KeyIn(All, location);

    /// A place that names a room which exists but is closed: nobody can book it, by any kind of event.
    public static bool IsClosedRoom(string? location) => KnownRoomKey(location) is not null && RoomKey(location) is null;

    private static string? KeyIn((string Key, string Name)[] rooms, string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        var l = string.Join(' ', location.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (!l.StartsWith("SJA Hall", StringComparison.OrdinalIgnoreCase)) return null;
        var name = l["SJA Hall".Length..].TrimStart(' ', '·', '-', ':', '•').Trim();
        return rooms.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)).Key;
    }

    /// Canonical location string for a hall room location typed in any of the forgiven forms; other text unchanged.
    public static string? Normalize(string? location) =>
        RoomKey(location) is { } key ? Location(Rooms.First(r => r.Key == key).Name) : location;
}

/// The booking holding a hall room right now. Allowed = the asking user is the organizer or an attendee.
public record HallRoomBooking(Guid MeetingId, string Title, DateTime EndAt, bool Allowed);

/// The next booking of a room (for the room card). Allowed = the asking user is the organizer or a non-declined attendee.
public record HallNextBooking(Guid MeetingId, string Title, DateTime StartAt, DateTime EndAt, string OrganizerName, bool Allowed);

/// The 6-digit password of a hall-room booking (meeting rooms v2 §1). Random per meeting; compared in constant time.
public static class RoomPasswords
{
    public const int Length = 6;

    public static string New() => System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    /// "123 456": how the password is shown in the invite, the reminder and Calendar (Matches ignores the space).
    public static string Format(string password) =>
        password is { Length: Length } ? $"{password[..3]} {password[3..]}" : password;

    /// True when <paramref name="typed"/> (spaces ignored, as the invite shows "123 456") equals <paramref name="stored"/>.
    public static bool Matches(string? stored, string? typed)
    {
        if (stored is not { Length: Length } || typed is null) return false;
        var clean = new string(typed.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (clean.Length != Length || !clean.All(char.IsAsciiDigit)) return false;
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(stored), System.Text.Encoding.ASCII.GetBytes(clean));
    }
}

/// The 9-digit Meeting ID of a hall-room booking (Meeting rooms 10). Not a secret on its own: the passcode is.
public static class MeetingCodes
{
    public const int Length = 9;

    /// 100 000 000 – 999 999 999 (no leading zero, so it never loses a digit in a spreadsheet or a phone keypad).
    public static string New() => System.Security.Cryptography.RandomNumberGenerator.GetInt32(100_000_000, 1_000_000_000).ToString();

    /// "482 193 706".
    public static string Format(string code) => code is { Length: Length } ? $"{code[..3]} {code[3..6]} {code[6..]}" : code;

    /// The 9 digits of a typed ID ("482 193 706", "482-193-706"), or null.
    public static string? Normalize(string? typed)
    {
        if (typed is null) return null;
        var clean = new string(typed.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        return clean.Length == Length && clean.All(char.IsAsciiDigit) && clean[0] != '0' ? clean : null;
    }

    /// The link path of a booking. The passcode goes only in the fragment (#p=…), which browsers never send to a server,
    /// put in a Referer, or keep in proxy logs; the page moves it to sessionStorage and strips it from the address bar.
    public static string LinkPath(string code) => $"/calls/j/{code}";
}
