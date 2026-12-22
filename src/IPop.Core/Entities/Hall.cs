namespace IPop.Core.Entities;

/// One of the SJA Hall meeting rooms (five; ten with MeetingRooms:TenRooms). The same rooms are used by Calls & Meetings → Meeting Rooms and
/// (on sja-hall) by the 3D hall; LiveKit room "hall-{Key}".
public class HallRoom
{
    public Guid Id { get; set; }
    public required string Key { get; set; }
    public required string Name { get; set; }
    public int Capacity { get; set; }
    public int SortOrder { get; set; }
    /// Chairs in the physical room, set by an admin (null = not filled in; never shown as 0). At most <see cref="Capacity"/>.
    public int? Seats { get; set; }
    /// Equipment in the room, set by an admin: comma-separated codes from RoomFacilities (tv, whiteboard, video_conf,
    /// conf_mic, speakerphone); null or empty = not filled in.
    public string? Facilities { get; set; }
}
