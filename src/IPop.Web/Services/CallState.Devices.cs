using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// <summary>
/// Microphone / speaker for every kind of call (1:1, group, meeting). The choice lives in
/// js/call-devices.js only: the picker reads it from there and writes it back there, so the screen
/// and the audio cannot disagree. A headset plugged in or pulled out mid-call is handled there too and
/// reported here through <see cref="OnDeviceSwitched"/>.
/// </summary>
public partial class CallState
{
    /// A call moved to another device by itself ("Switched to X"); canUndo = the old device is still there.
    public event Action<string, bool>? DeviceSwitched;

    /// Bumped on every automatic switch, so an open picker knows to read the devices again.
    public int DevicesVersion { get; private set; }

    /// Devices for the picker, plus the ones in use right now.
    public Task<AudioDevices> ListDevicesAsync() => _js.InvokeAsync<AudioDevices>("ipopCallDevices.describe").AsTask();

    /// The Audio button's snapshot: devices, the ones in use, and what this browser / the native app can do.
    public Task<AudioPanel> ListAudioPanelAsync() => _js.InvokeAsync<AudioPanel>("ipopCallDevices.describe").AsTask();

    /// Native Android app: move call sound to a route id (or bare type) from <see cref="AudioPanel.Routes"/>.
    public Task<bool> SetAudioRouteAsync(string routeId) => DeviceCallAsync("ipopCallDevices.setRoute", routeId);

    /// False = the device could not be used; the call keeps the one it had.
    public Task<bool> SetInputDeviceAsync(string? deviceId) => DeviceCallAsync("ipopCallDevices.setInput", deviceId ?? "");

    public Task<bool> SetOutputDeviceAsync(string? deviceId) => DeviceCallAsync("ipopCallDevices.setOutput", deviceId ?? "");

    /// Undo on the "Switched to X" toast. An open picker re-reads the devices afterwards.
    public async Task<bool> UndoDeviceSwitchAsync()
    {
        var ok = await DeviceCallAsync("ipopCallDevices.undo");
        DevicesVersion++;
        StateChanged?.Invoke();
        return ok;
    }

    private async Task<bool> DeviceCallAsync(string method, params object[] args)
    {
        try { return await _js.InvokeAsync<bool>(method, args); }
        catch (JSException) { return false; }
    }

    /// Once per page: tell the device module where to report automatic switches.
    public async Task WatchDeviceSwitchesAsync()
    {
        _selfRef ??= DotNetObjectReference.Create(this);
        try { await _js.InvokeVoidAsync("ipopCallDevices.setNotifier", _selfRef); }
        catch (JSException) { }
    }

    /// The phone moved the call's audio route by itself (a device was plugged in or pulled out): an open sheet re-reads.
    [JSInvokable]
    public void OnDevicesChanged()
    {
        DevicesVersion++;
        StateChanged?.Invoke();
    }

    [JSInvokable]
    public void OnDeviceSwitched(string message, bool canUndo)
    {
        DevicesVersion++;
        DeviceSwitched?.Invoke(message, canUndo);
        StateChanged?.Invoke();
    }
}
