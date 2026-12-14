using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// Per-user opt-out for the 1-31 December WIB Christmas theme.
/// Saved to /api/me/ui-prefs/xmas ("on" | "off") and mirrored in ipopUserStore ("xmas") for instant startup.
public sealed class ChristmasPrefsState(AuthState auth, IJSRuntime js, ToastService toasts)
{
    private const string LocalKey = "xmas";
    private const string Url = "/api/me/ui-prefs/xmas";
    private int _version;
    private int _signOutGen;
    private int _flushId;
    private bool _committedEnabled = true;
    private bool _hasPending;
    private bool _pendingEnabled;
    private int _pendingVersion;
    private Task? _flushTask;
    private readonly List<TaskCompletionSource<bool>> _batchWaiters = [];

    public bool Enabled { get; private set; } = true;
    public event Action? Changed;

    private bool IsWriteBusy => _hasPending || _flushTask is { IsCompleted: false };

    public async Task LoadAsync()
    {
        if (IsWriteBusy) return;
        var loadVersion = _version;
        var signOutGen = _signOutGen;
        var local = await auth.GetUserSettingAsync(LocalKey);
        if (IsWriteBusy || _version != loadVersion || _signOutGen != signOutGen) return;
        if (local is "on" or "off")
        {
            var localEnabled = local != "off";
            _committedEnabled = localEnabled;
            Apply(localEnabled);
        }

        try
        {
            var server = await auth.GetAsync<string>(Url);
            if (IsWriteBusy || _version != loadVersion || _signOutGen != signOutGen) return;
            if (server is "on" or "off")
            {
                var serverEnabled = server != "off";
                _committedEnabled = serverEnabled;
                Apply(serverEnabled);
                await auth.SetUserSettingAsync(LocalKey, server);
            }
        }
        catch { /* older API build or non-JSON response: keep local preference */ }
    }

    public Task<bool> SetEnabledAsync(bool enabled)
    {
        var writeVersion = ++_version;
        Apply(enabled);
        _pendingEnabled = enabled;
        _pendingVersion = writeVersion;
        _hasPending = true;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _batchWaiters.Add(tcs);
        if (_flushTask is null || _flushTask.IsCompleted)
            _flushTask = FlushLoopAsync(++_flushId, _signOutGen);

        return tcs.Task;
    }

    public void ResetOnSignOut()
    {
        ++_version;
        ++_signOutGen;
        _hasPending = false;
        _flushTask = null;
        var waiters = _batchWaiters.ToList();
        _batchWaiters.Clear();
        foreach (var w in waiters) w.TrySetResult(false);
        _committedEnabled = true;
        Apply(true);
    }

    private async Task FlushLoopAsync(int myFlushId, int loopGen)
    {
        var coalescedWaiters = new List<TaskCompletionSource<bool>>();
        try
        {
            while (_hasPending && loopGen == _signOutGen)
            {
                var target = _pendingEnabled;
                var batchVersion = _pendingVersion;
                var value = target ? "on" : "off";
                var waiters = _batchWaiters.ToList();
                _batchWaiters.Clear();
                _hasPending = false;

                await auth.SetUserSettingAsync(LocalKey, value);
                if (loopGen != _signOutGen)
                {
                    foreach (var w in coalescedWaiters) w.TrySetResult(false);
                    foreach (var w in waiters) w.TrySetResult(false);
                    coalescedWaiters.Clear();
                    break;
                }
                if (_version != batchVersion)
                {
                    // Superseded locally while updating localStorage: carry waiters to the newer batch.
                    coalescedWaiters.AddRange(waiters);
                    continue;
                }

                var ok = false;
                try
                {
                    using var res = await auth.SendAsync(HttpMethod.Put, Url, value);
                    ok = res.IsSuccessStatusCode;
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { }

                if (loopGen != _signOutGen)
                {
                    foreach (var w in coalescedWaiters) w.TrySetResult(false);
                    foreach (var w in waiters) w.TrySetResult(false);
                    coalescedWaiters.Clear();
                    break;
                }

                if (ok)
                {
                    _committedEnabled = target;
                }
                else if (_version == batchVersion)
                {
                    var fallback = _committedEnabled;
                    Apply(fallback);
                    await auth.SetUserSettingAsync(LocalKey, fallback ? "on" : "off");
                    if (_version == batchVersion && loopGen == _signOutGen)
                        toasts.Show("Couldn't save Christmas theme preference.", ToastKind.Error);
                }

                foreach (var w in coalescedWaiters) w.TrySetResult(ok);
                coalescedWaiters.Clear();
                foreach (var w in waiters) w.TrySetResult(ok);
            }
            if (coalescedWaiters.Count > 0)
            {
                foreach (var w in coalescedWaiters) w.TrySetResult(false);
                coalescedWaiters.Clear();
            }
        }
        finally
        {
            if (_flushId == myFlushId)
                _flushTask = null;
        }
    }

    private void Apply(bool enabled)
    {
        var changed = Enabled != enabled;
        Enabled = enabled;
        try { _ = js.InvokeVoidAsync("ipopSeasonal.setOptOut", !enabled); } catch { }
        if (changed) Changed?.Invoke();
    }
}
