using IPop.Web.Services;

namespace IPop.Web.Components.Calls;

/// Recording from the in-room view: to this PC, or to the server while it has a free recorder.
public partial class MeetingRoomOverlay
{
    /// Other meetings use every server recorder: the menu says so before it is clicked, the alert after a click that lost the race.
    private bool serverFull, serverFullAlert;

    /// Your own PC recording: one click stops it. Anything else opens the menu, so a server recording someone
    /// else started is never stopped by a single click on Record.
    private async Task RecordClick()
    {
        if (Rooms.RecordingPc) { await Rooms.StopPcRecordingAsync(); return; }
        menuOpen = !menuOpen;
        if (!menuOpen) return;
        audioOpen = false;
        serverFull = false;
        if (Rooms.RecordingServer is null) serverFull = await Rooms.ServerRecordersFullAsync();
    }

    private int fullSeconds;

    /// Every second while the room is on screen. A menu left open on "full" asks again every 10 s, so it opens up by itself
    /// when another meeting stops recording.
    internal async Task TickAsync()
    {
        StateHasChanged();   // the clocks
        if (!menuOpen || !serverFull) { fullSeconds = 0; return; }
        if (++fullSeconds % 10 != 0) return;
        serverFull = await Rooms.ServerRecordersFullAsync();
        StateHasChanged();
    }

    private async Task StopServerAsync()
    {
        menuOpen = false;
        if (!await Confirm.AskAsync("Stop the server recording for everyone?",
                $"{Rooms.RecordingServer?.By ?? "Someone"} started it. Everyone in the room stops being recorded.", "Stop recording")) return;
        // The banner follows the room metadata; only a failed request needs telling.
        if (await Rooms.StopServerRecordingAsync() is not null) Toasts.Show("Could not stop the recording. Try again.", ToastKind.Error);
    }

    private async Task RecordPcAsync()
    {
        menuOpen = serverFullAlert = false;
        await Rooms.StartPcRecordingAsync();
        if (!Rooms.RecordingPc) Toasts.Show("Recording to this PC isn't available in this browser.", ToastKind.Error);
    }

    private async Task RecordServerAsync()
    {
        menuOpen = false;
        ShowToast("Starting the server recording…", "server");   // a busy server takes up to 10 s to say no
        var err = await Rooms.StartServerRecordingAsync();
        // Someone else took the last recorder after the menu opened. The meeting itself goes on.
        if (err == "recorders_full") { serverFullAlert = true; return; }
        if (err is not null)
            Toasts.Show(err switch
            {
                "already_recording" => "This room is already being recorded to the server.",
                "egress_unavailable" => "Server recording is not available right now. Try Record to this PC.",
                _ => "Could not start the recording.",
            }, ToastKind.Error);
    }
}
