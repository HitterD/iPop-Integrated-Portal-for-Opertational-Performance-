// Voice messages: recording, upload, "Try again", and every road by which the microphone is switched off.
using System.Net.Http.Json;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

public partial class Chat
{
    [Inject] private SessionLockState SessionLock { get; set; } = default!;

    /// The browser is still asking for the microphone (another tap must not ask again) / the recorder is finishing.
    private bool voiceStarting, voiceStopping;
    /// Moved by everything that drops a recording: a permission answered after that records nothing.
    private int voiceEpoch;
    /// The chat the recording was made in: that is where it goes, whatever is on screen when the upload ends.
    private Guid? voiceRoomId;
    private bool callWasRinging;

    // ---- Leaving: the page, the chat, a call, another tab, sign-out ----

    private void WatchForRecording()
    {
        CallStateSvc.MediaStarting += OnCallMediaStarting;
        CallStateSvc.StateChanged += OnCallStateForRecording;
        SessionLock.Changed += OnSessionLockForRecording;
        Auth.SignedOut += OnSignedOutForRecording;
    }

    private void UnwatchForRecording()
    {
        CallStateSvc.MediaStarting -= OnCallMediaStarting;
        CallStateSvc.StateChanged -= OnCallStateForRecording;
        SessionLock.Changed -= OnSessionLockForRecording;
        Auth.SignedOut -= OnSignedOutForRecording;
    }

    /// Placing, accepting or joining a call: the microphone is the call's now.
    private Task OnCallMediaStarting() => InvokeAsync(() => { DropRecording(); StateHasChanged(); });

    /// A call starting to ring here (only the change: an unanswered group call stays "ringing" for a long time).
    private void OnCallStateForRecording()
    {
        var ringing = CallStateSvc.IsIncomingRing;
        var started = ringing && !callWasRinging;
        callWasRinging = ringing;
        if (started) _ = OnCallMediaStarting();
    }

    /// Another tab took over: this one is locked but its page stays.
    private void OnSessionLockForRecording()
    {
        if (SessionLock.Mode != SessionLockMode.None) _ = OnCallMediaStarting();
    }

    private void OnSignedOutForRecording() => DropRecording(say: false);

    /// Switches the microphone off and throws away what was not sent, also while its permission is still being asked.
    /// <paramref name="say"/> is off only where nobody is left to tell (sign-out).
    private void DropRecording(bool say = true)
    {
        voiceEpoch++;
        if (!isRecordingVoice && !voiceStarting) return;
        var recording = isRecordingVoice;
        isRecordingVoice = false;
        if (recording) MicroVoiceStopped();
        _ = JS.InvokeVoidAsync("ipop.cancelAudioRecord");
        if (recording && say) Toasts.Show("Recording discarded", ToastKind.Info);
    }

    // ---- Recording ----

    private async Task StartVoiceRecord()
    {
        if (voiceStarting || voiceStopping || isRecordingVoice) return;   // a new start would take the finishing one's audio
        voiceStarting = true;
        selfRef ??= DotNetObjectReference.Create(this);
        var roomId = ChatSvc.ActiveRoomId;
        var epoch = voiceEpoch;
        bool ok;
        try { ok = await JS.InvokeAsync<bool>("ipop.startAudioRecord", selfRef); }
        finally { voiceStarting = false; }
        // The permission can be given after this page or chat was left, or a call came: nothing records then.
        if (_disposed || epoch != voiceEpoch || ChatSvc.ActiveRoomId != roomId)
        {
            if (ok) await JS.InvokeVoidAsync("ipop.cancelAudioRecord");
            return;
        }
        if (ok)
        {
            voiceRoomId = roomId;
            isRecordingVoice = true;
            MicroVoiceStarted();
            StateHasChanged();
        }
        else
        {
            Toasts.Show("Microphone permission is required to record audio.", ToastKind.Warning);
        }
    }

    private async Task StopAndSendVoiceRecord()
    {
        selfRef ??= DotNetObjectReference.Create(this);
        MicroVoiceStopped();
        // Sent from this moment: leaving while the recorder finishes must not throw it away.
        isRecordingVoice = false;
        voiceStopping = true;
        try { await JS.InvokeVoidAsync("ipop.stopAudioRecord", selfRef); }
        finally { voiceStopping = false; }
        StateHasChanged();
    }

    private async Task CancelVoiceRecord()
    {
        MicroVoiceStopped();
        await JS.InvokeVoidAsync("ipop.cancelAudioRecord");
        isRecordingVoice = false;
        StateHasChanged();
    }

    // ---- Sending ----

    [JSInvokable]
    public async Task OnVoiceRecorded(string base64Audio, long fileSize, long durationMs)
    {
        if (isRecordingVoice) MicroVoiceStopped(); // 2-minute limit stopped it from JS
        isRecordingVoice = false;
        await InvokeAsync(StateHasChanged);
        if (durationMs > 120000 || string.IsNullOrWhiteSpace(base64Audio) || voiceRoomId is not { } room) return;
        await SendVoiceAsync(new VoiceRecording(room, Guid.NewGuid(), Convert.FromBase64String(base64Audio)));
    }

    /// Uploads and sends. A recording the server does not take is kept and offered again. Its key is the message's
    /// idempotency key, so however often it is tried it becomes one message.
    private async Task SendVoiceAsync(VoiceRecording voice)
    {
        if (!ChatSvc.BeginVoiceSend(voice.Key)) return;   // "Try again" tapped twice
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(voice.RoomId.ToString()), "roomId");
            var bytes = new ByteArrayContent(voice.Audio);
            bytes.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/webm");
            form.Add(bytes, "file", $"voice_{DateTime.UtcNow:yyyyMMdd_HHmmss}.webm");

            using var res = await Auth.SendMultipartAsync($"/api/chat/attachments/upload?roomId={voice.RoomId}", form);
            var attachments = res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<List<IPop.Application.Chat.AttachmentDto>>() : null;
            if (attachments?.FirstOrDefault() is not { } att) { KeepVoice(voice); return; }

            ChatSvc.ForgetVoice(voice.Key);
            // From here the outbox holds it: a send that fails shows "Not sent · Retry" on the message.
            await ChatSvc.SendMessageAsync("(voice)", null, "text", [att.Id], [att], idempotencyKey: voice.Key, toRoom: voice.RoomId);
            if (ChatSvc.ActiveRoomId == voice.RoomId) scrollToBottom = true;
        }
        catch (Exception) { KeepVoice(voice); }
        finally
        {
            ChatSvc.EndVoiceSend(voice.Key);
            if (!_disposed) await InvokeAsync(StateHasChanged);
        }
    }

    private void KeepVoice(VoiceRecording voice)
    {
        ChatSvc.KeepFailedVoice(voice);
        // With its chat on screen the bar above the composer says it; elsewhere a toast does.
        if (_disposed || ChatSvc.ActiveRoomId != voice.RoomId)
            Toasts.Show("Voice message not sent. Open the chat to try again.", ToastKind.Error);
    }
}
