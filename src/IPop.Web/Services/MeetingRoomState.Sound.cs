using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// What the sound tab of Meeting settings shows (js/meeting-audio.js decides and remembers it per browser).
/// Quality is "standard" (24 kbps) or "high" (48 kbps); QualityAuto = nobody picked it, the connection did (mobile data / Data Saver).
public record SoundSettings(bool Ns, bool Ec, bool Agc, bool Hint, string Quality, bool QualityAuto, bool Metered, int Bitrate);

/// One camera in Meeting settings. Facing is "user", "environment" or "" (unknown); Label is empty until the browser allows camera labels.
public record CameraChoice(string Id, string Label, string Facing, bool On);

/// Meeting settings: camera choice, sound switches, and the "You're muted" prompt. The media work is in js/meeting-rooms.js
/// and js/meeting-audio.js; this part only asks for it and keeps what the overlay draws.
public sealed partial class MeetingRoomState
{
    private bool mutedTalking;
    private IPop.Application.MeetingRooms.MeetingRoomJoinDto? micTogglingIn;   // per visit: a question left open in one meeting never blocks Unmute in the next

    /// Why others can't hear me: a code of js/meeting-audio.js micProblem, "asking" (the browser's question is open) or
    /// "silent" (the microphone is on but gives no sound). Null = nothing to say. The person stays in as a listener.
    public string? MicProblem { get; private set; }

    /// The browser blocks the others' sound until the person clicks (a link opened in a new tab).
    public bool SoundBlocked { get; private set; }

    [JSInvokable]
    public void OnMicProblem(string? code)
    {
        if (Room is null || MicProblem == code) return;
        MicProblem = code;
        Raise();
    }

    [JSInvokable]
    public void OnSoundBlocked(bool blocked)
    {
        if (Room is null || SoundBlocked == blocked) return;
        SoundBlocked = blocked;
        Raise();
    }

    public Task ResumeSoundAsync() => Quietly(() => js.InvokeAsync<bool>("ipopRooms.resumeSound").AsTask());

    public async Task DismissMicProblemAsync()
    {
        MicProblem = null;
        Raise();
        await Quietly(() => js.InvokeVoidAsync("ipopRooms.dismissMicProblem").AsTask());
    }

    /// Mute / Unmute, and "Try again" after a problem. One at a time: the browser's question can stay open for a while.
    public async Task ToggleMicAsync()
    {
        if (Room is not { } room || ReferenceEquals(micTogglingIn, room)) return;
        micTogglingIn = room;
        try
        {
            if (!MicOn && MicProblem != "asking") MicProblem = null;
            var on = await js.InvokeAsync<bool>("ipopRooms.setMic", !MicOn);
            if (!ReferenceEquals(Room, room)) return;
            MicOn = on;
            Raise();
        }
        finally { if (ReferenceEquals(micTogglingIn, room)) micTogglingIn = null; }
    }

    /// The local check heard a voice while the mic is muted. Cleared by unmuting, so it can never stay up on an open mic.
    public bool MutedPrompt => Room is not null && mutedTalking && !MicOn;

    [JSInvokable]
    public void OnMutedSpeech(bool talking)
    {
        if (mutedTalking == talking) return;
        mutedTalking = talking;
        Raise();
    }

    /// The prompt's close button: quiet for a minute (the check itself keeps its own timing).
    public async Task DismissMutedPromptAsync()
    {
        mutedTalking = false;
        Raise();
        await Quietly(() => js.InvokeVoidAsync("ipopRooms.dismissMuted").AsTask());
    }

    public async Task<SoundSettings?> GetSoundAsync() => await Quietly(() => js.InvokeAsync<SoundSettings?>("ipopMeetingAudio.get").AsTask());

    /// Applies to the live mic right away (no reconnect). Patch keys: ns, ec, agc, hint, quality.
    public async Task<SoundSettings?> SetSoundAsync(object patch) => await Quietly(() => js.InvokeAsync<SoundSettings?>("ipopRooms.setSound", patch).AsTask());

    public async Task<SoundSettings?> ResetSoundAsync() => await Quietly(() => js.InvokeAsync<SoundSettings?>("ipopRooms.resetSound").AsTask());

    public async Task<IReadOnlyList<CameraChoice>> ListCameraDevicesAsync() =>
        await Quietly(() => js.InvokeAsync<List<CameraChoice>?>("ipopRooms.listCameraDevices").AsTask()) ?? [];

    /// True when the camera moved (or, with the camera off, will be used when it turns on).
    public async Task<bool> SetCameraDeviceAsync(string id) => await Quietly(() => js.InvokeAsync<bool>("ipopRooms.setCameraDevice", id).AsTask());

    /// Puts the live camera in the preview video; false = the camera is off.
    public async Task<bool> PreviewCameraAsync(string elementId) => await Quietly(() => js.InvokeAsync<bool>("ipopRooms.previewCamera", elementId).AsTask());

    private static async Task<T?> Quietly<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (Exception e) when (e is JSException or JSDisconnectedException or TaskCanceledException or InvalidOperationException) { return default; }
    }

    private static async Task Quietly(Func<Task> call)
    {
        try { await call(); }
        catch (Exception e) when (e is JSException or JSDisconnectedException or TaskCanceledException or InvalidOperationException) { }
    }
}
