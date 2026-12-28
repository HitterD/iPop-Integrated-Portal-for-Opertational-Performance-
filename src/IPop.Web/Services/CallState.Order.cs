using IPop.Application.Calls;

namespace IPop.Web.Services;

/// Out-of-order room updates. A room is only ever created Ringing (CallService), so once this tab has the call Active, a
/// Ringing copy of the same room is old news: typically the POST /api/calls response read after the hub's "accepted"
/// (the other side answered within a moment). Taking it would put the call back on "Calling…" with the media already
/// connected, and hide the camera controls of a live 1:1 call.
public partial class CallState
{
    private bool IsStaleRinging(CallRoomDto room) =>
        room.Status == CallStatus.Ringing && Current is { Status: CallStatus.Active } now && now.Id == room.Id;
}
