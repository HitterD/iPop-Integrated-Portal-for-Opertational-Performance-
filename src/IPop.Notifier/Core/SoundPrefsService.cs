using IPop.Application.Notifications;

namespace IPop.Notifier.Core;

/// The person's sound picks from their iPop account (ui-prefs "sounds"): read at sign-in and again when iPop says they
/// changed ("soundsChanged"). The last copy is kept locally so an offline start still plays the right sounds.
public sealed class SoundPrefsService(IPopClient api, LocalState state)
{
    /// Apply the cached copy straight away (before the first server answer).
    public void ApplyCached() => Sounds.Prefs = NotificationSoundPrefs.Parse(state.SoundsJson);

    public async Task LoadAsync(CancellationToken ct)
    {
        try
        {
            using var res = await api.SendAsync(HttpMethod.Get, "api/me/ui-prefs/sounds", null, ct);
            if (res.StatusCode == System.Net.HttpStatusCode.NoContent) { Set(null); return; }
            if (res.IsSuccessStatusCode) Set(await res.Content.ReadAsStringAsync(ct));
        }
        catch { /* offline: keep what this PC had */ }
    }

    private void Set(string? json)
    {
        Sounds.Prefs = NotificationSoundPrefs.Parse(json);
        state.SoundsJson = json;
        state.Save();
    }

    /// Signed out / another account: back to the defaults, nothing of the previous person kept.
    public void Reset()
    {
        Sounds.Prefs = NotificationSoundPrefs.Default;
        state.SoundsJson = null;
        state.Save();
    }
}
