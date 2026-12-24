// The chat on screen is the one picked last: a room still loading is left (phone Back or "‹", Escape, another page) or
// replaced, and nothing that belongs to the previous chat is carried into the next one.
using Microsoft.JSInterop;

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

    /// A chat the server has to find or create first (a person from Ctrl+K or a link, New chat, a new group,
    /// "Forwarded · from") opens only if nothing else was chosen, and the URL did not move, while it was on its way.
    private int pickTicket;
    private (int Ticket, string Url) NewPick() => (++pickTicket, Nav.Uri);
    private bool StillWanted((int Ticket, string Url) pick) => !_disposed && pick.Ticket == pickTicket && Nav.Uri == pick.Url;

    /// What belongs to the chat on screen. Left in place, a dialog would act on the next chat and the rest would show the
    /// previous chat's data until (or after) the next one's arrived.
    private void ResetPerChatState()
    {
        pinnedMessages = [];
        pinCursor = 0;
        searchOpen = false;
        searchQuery = "";
        searchResults = [];
        ctxMsgId = mToolsMsgId = phoneActsMsgId = phoneInfoMsgId = null;
        forwardOpen = false;
        forwardMsgId = null;
        pollModalOpen = false;
        emergencyConfirmOpen = false;
        emergencyContent = "";
        leaveConfirmOpen = false;
        addMemberOpen = false;
        addMemberQuery = "";
        addMemberResults = [];
        roomEventModalOpen = false;
        roomEventDetail = null;
        roomEvents = [];
        roomEventsLoading = false;
        dmPerson = null;
        dmUserBlocked = false;
        mentionAllQuota = null;
        mentionAllQuotaRoom = null;
        activeMention = null;
        CloseMentionPopup(true);
        threadTotal = 0;
        threadPage = 1;
        anchorFromBottom = null;
        DropRecording();
    }

    /// A recording not sent yet goes with its chat, as picked but unsent files do.
    private void DropRecording()
    {
        if (!isRecordingVoice) return;
        isRecordingVoice = false;
        MicroVoiceStopped();
        _ = JS.InvokeVoidAsync("ipop.cancelAudioRecord");
    }

    /// "Try again" on a chat that failed to load: the bell is read once it has really been shown.
    private async Task RetryRoom()
    {
        var room = ChatSvc.ActiveRoomId;
        await ChatSvc.RetryActiveRoomAsync();
        if (room is { } id && ChatSvc.ActiveRoomId == id && ChatSvc.RoomError == IPop.Web.Services.ChatLoadError.None)
            _ = Notifs.MarkReadByTargetAsync("chat", id);
    }
}
