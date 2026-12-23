using System.Net.Http.Json;

namespace IPop.Web.Services;

/// What interrupts me (/preferences/focus). The server keeps a quiet notification away from this tab by itself; the card
/// of an ordinary chat message comes from Chat, so it asks here.
public partial class NotificationState
{
    private const string FocusUrl = "/api/notifications/v1/preferences/focus";
    private static readonly TimeSpan PassTtl = TimeSpan.FromMinutes(5);

    public sealed record FocusSettings(bool ImportantOnly = false, bool HideContent = false, bool HideContentAvailable = false);
    private sealed record FocusPass(bool Pass);

    /// Who got through Important only, per sender; the question in flight is shared.
    private readonly Dictionary<Guid, (Task<bool?> Ask, DateTimeOffset At)> _passes = [];

    /// Null until it was read once.
    public FocusSettings? Focus { get; private set; }
    public event Action? FocusChanged;

    public async Task LoadFocusAsync()
    {
        if (!_auth.IsAuthenticated) return;
        var session = _chatSessionGen;
        try
        {
            if (await _auth.GetAsync<FocusSettings>(FocusUrl) is { } focus && session == _chatSessionGen) SetFocus(focus);
        }
        catch { }
    }

    public Task<bool> SaveImportantOnlyAsync(bool on) => SaveFocusAsync(new { importantOnly = on });
    public Task<bool> SaveHideContentAsync(bool on) => SaveFocusAsync(new { hideContent = on });

    private async Task<bool> SaveFocusAsync(object change)
    {
        var session = _chatSessionGen;
        try
        {
            using var res = await _auth.SendAsync(HttpMethod.Put, FocusUrl, change);
            if (!res.IsSuccessStatusCode || await res.Content.ReadFromJsonAsync<FocusSettings>() is not { } focus) return false;
            if (session == _chatSessionGen) SetFocus(focus);
            return true;
        }
        catch { return false; }
    }

    private void SetFocus(FocusSettings focus)
    {
        Focus = focus;
        FocusChanged?.Invoke();
    }

    /// Changed on another browser, a sender rule added, or an admin correction.
    internal void OnFocusChangedElsewhere()
    {
        _passes.Clear();
        _ = LoadFocusAsync();
    }

    private void ResetFocus()
    {
        _passes.Clear();
        Focus = null;
    }

    /// Important only lets a direct message through from a leader or VIP. When the server cannot say, the card shows:
    /// a missed message from a leader is worse than one card too many.
    private async Task<bool> PassesFocusAsync(Guid senderId)
    {
        var now = _time.GetUtcNow();
        if (!_passes.TryGetValue(senderId, out var kept) || now - kept.At >= PassTtl)
            _passes[senderId] = kept = (AskPassAsync(senderId), now);
        var answer = await kept.Ask;
        if (answer is null) _passes.Remove(senderId);
        return answer ?? true;
    }

    private async Task<bool?> AskPassAsync(Guid senderId)
    {
        try { return (await _auth.GetAsync<FocusPass>($"{FocusUrl}/pass?senderId={senderId}"))?.Pass; }
        catch { return null; }
    }
}
