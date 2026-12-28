using System.Text.Json;
using IPop.Application.Notifications;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// Notification sound picks live on the account (/api/me/ui-prefs/sounds) so the web app and the Notifier on every PC
/// play the same sound (BIGIS 71). js/sounds.js keeps playing from its per-account localStorage copy; this keeps that
/// copy and the account in step:
///  • signed in / the account says "soundsChanged": the account's picks replace the local copy;
///  • the account has nothing yet: what this browser had (the old localStorage-only picks) is saved to it, once;
///  • a change in Settings → Notifications → Sounds is saved to the account.
public sealed class SoundPrefsSync(AuthState auth, IJSRuntime js)
{
    private const string Url = "/api/me/ui-prefs/sounds";
    private int pulling;

    public async Task PullAsync()
    {
        if (Interlocked.Exchange(ref pulling, 1) == 1) return;
        try
        {
            var r = await auth.GetResultAsync<JsonElement>(Url);
            if (r.Status == GetStatus.Ok)
            {
                var p = NotificationSoundPrefs.Parse(r.Value.GetRawText());
                await js.InvokeVoidAsync("ipopSound.setPrefs", p.Volume, p.Map);
            }
            else if (r.Status == GetStatus.Empty)
            {
                // Nothing on the account yet: take over this browser's picks once, if it has any.
                var local = await js.InvokeAsync<JsonElement>("ipopSound.getPrefs");
                var mine = NotificationSoundPrefs.Parse(local.GetRawText());
                if (!mine.IsDefault) await PushAsync(mine.Volume, mine.Map);
            }
        }
        catch { /* sounds keep playing from the local copy */ }
        finally { Interlocked.Exchange(ref pulling, 0); }
    }

    public async Task PushAsync(int volume, IReadOnlyDictionary<string, string> map)
    {
        try { using var _ = await auth.SendAsync(HttpMethod.Put, Url, new { volume, map }); }
        catch { /* the local copy still plays; the next change or sign-in saves it */ }
    }
}
