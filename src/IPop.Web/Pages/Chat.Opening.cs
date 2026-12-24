// A room still loading is left (phone Back or "‹", Escape, another page) or replaced by another one.
namespace IPop.Web.Pages;

public partial class Chat
{
    /// Which open is current. Leaving the room or opening another makes an unfinished one stale: OpenRoomCore checks after
    /// each await and stops, so its late answers never touch whatever is on screen by then.
    private int openTicket;

    /// Room whose stored draft is not in the composer yet. Until it is, an empty composer does not mean "no draft"
    /// and must not be written back over it.
    private Guid? draftPendingRoom;

    private void AbandonOpen()
    {
        openTicket++;
        openingRoom = false;
        draftPendingRoom = null;
    }
}
