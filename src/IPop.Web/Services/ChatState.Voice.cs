namespace IPop.Web.Services;

/// A voice recording and the chat it belongs to. Key is the idempotency key of the message it becomes.
public sealed record VoiceRecording(Guid RoomId, Guid Key, byte[] Audio);

/// Recordings the server did not take. Kept here, not in the Chat page, so leaving the page does not lose them; they go
/// when "Try again" sends them, when discarded, with their chat, or at sign-out. Memory only: a reload drops them.
public partial class ChatState
{
    private readonly List<VoiceRecording> _failedVoices = [];
    private readonly HashSet<Guid> _voiceSending = [];

    public IReadOnlyList<VoiceRecording> FailedVoices(Guid roomId) => _failedVoices.Where(v => v.RoomId == roomId).ToList();

    public bool IsVoiceSending(Guid key) => _voiceSending.Contains(key);
    public bool BeginVoiceSend(Guid key) => _voiceSending.Add(key);
    public void EndVoiceSend(Guid key) { if (_voiceSending.Remove(key)) StateChanged?.Invoke(); }

    public void KeepFailedVoice(VoiceRecording voice)
    {
        if (_failedVoices.All(v => v.Key != voice.Key)) _failedVoices.Add(voice);
        StateChanged?.Invoke();
    }

    public void ForgetVoice(Guid key)
    {
        if (_failedVoices.RemoveAll(v => v.Key == key) > 0) StateChanged?.Invoke();
    }
}
