using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// Per-user opt-out for the 1-31 December WIB Christmas theme.
/// Saved to /api/me/ui-prefs/xmas ("on" | "off") and mirrored in ipopUserStore ("xmas") for instant startup.
public sealed class ChristmasPrefsState(AuthState auth, IJSRuntime js)
{
    private const string LocalKey = "xmas";
    private const string Url = "/api/me/ui-prefs/xmas";

    public bool Enabled { get; private set; } = true;
    public event Action? Changed;

    public async Task LoadAsync()
    {
        var local = await auth.GetUserSettingAsync(LocalKey);
        if (local is "on" or "off") Apply(local != "off");

        try
        {
            var server = await auth.GetAsync<string>(Url);
            if (server is "on" or "off")
            {
                Apply(server != "off");
                await auth.SetUserSettingAsync(LocalKey, server);
            }
        }
        catch { /* older API build or non-JSON response: keep local preference */ }
    }

    public async Task SetEnabledAsync(bool enabled)
    {
        var value = enabled ? "on" : "off";
        Apply(enabled);
        await auth.SetUserSettingAsync(LocalKey, value);
        try { using var _ = await auth.SendAsync(HttpMethod.Put, Url, value); }
        catch (HttpRequestException) { }
    }

    public void ResetOnSignOut() => Apply(true);

    private void Apply(bool enabled)
    {
        var changed = Enabled != enabled;
        Enabled = enabled;
        try { _ = js.InvokeVoidAsync("ipopSeasonal.setOptOut", !enabled); } catch { }
        if (changed) Changed?.Invoke();
    }
}
