using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// Per-user opt-out for the 1-31 December WIB Christmas theme.
/// Saved to /api/me/ui-prefs/xmas ("on" | "off") and mirrored in ipopUserStore ("xmas") for instant startup.
public sealed class ChristmasPrefsState(AuthState auth, IJSRuntime js, ToastService toasts)
{
    private const string LocalKey = "xmas";
    private const string Url = "/api/me/ui-prefs/xmas";
    private int _version;

    public bool Enabled { get; private set; } = true;
    public event Action? Changed;

    public async Task LoadAsync()
    {
        var loadVersion = _version;
        var local = await auth.GetUserSettingAsync(LocalKey);
        if (_version != loadVersion) return;
        if (local is "on" or "off") Apply(local != "off");

        try
        {
            var server = await auth.GetAsync<string>(Url);
            if (_version != loadVersion) return;
            if (server is "on" or "off")
            {
                Apply(server != "off");
                await auth.SetUserSettingAsync(LocalKey, server);
            }
        }
        catch { /* older API build or non-JSON response: keep local preference */ }
    }

    public async Task<bool> SetEnabledAsync(bool enabled)
    {
        var previous = Enabled;
        var writeVersion = ++_version;
        var value = enabled ? "on" : "off";
        Apply(enabled);
        await auth.SetUserSettingAsync(LocalKey, value);
        try
        {
            using var res = await auth.SendAsync(HttpMethod.Put, Url, value);
            if (res.IsSuccessStatusCode) return true;
        }
        catch (HttpRequestException) { }
        catch (TaskCanceledException) { }

        if (_version == writeVersion)
        {
            Apply(previous);
            await auth.SetUserSettingAsync(LocalKey, previous ? "on" : "off");
            toasts.Show("Couldn't save Christmas theme preference.", ToastKind.Error);
        }
        return false;
    }

    public void ResetOnSignOut()
    {
        ++_version;
        Apply(true);
    }

    private void Apply(bool enabled)
    {
        var changed = Enabled != enabled;
        Enabled = enabled;
        try { _ = js.InvokeVoidAsync("ipopSeasonal.setOptOut", !enabled); } catch { }
        if (changed) Changed?.Invoke();
    }
}
