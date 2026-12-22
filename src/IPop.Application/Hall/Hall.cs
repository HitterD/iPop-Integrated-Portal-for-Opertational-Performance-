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
    public static readonly (string Key, string Name)[] Rooms =
        [("robusta", "Robusta"), ("arabika", "Arabika"), ("kalosi", "Kalosi"), ("kapal-api", "Kapal Api"), ("toraja", "Toraja")];

    public static string Location(string roomName) => Prefix + roomName;

    /// The hall room key for a meeting location, or null when it is not a hall room. Case and spacing are forgiven.
    public static string? RoomKey(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        var l = string.Join(' ', location.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (!l.StartsWith("SJA Hall", StringComparison.OrdinalIgnoreCase)) return null;
        var name = l["SJA Hall".Length..].TrimStart(' ', '·', '-', ':', '•').Trim();
        return Rooms.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)).Key;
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
