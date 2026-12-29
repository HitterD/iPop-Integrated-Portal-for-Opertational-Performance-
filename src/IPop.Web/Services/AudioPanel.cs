using System.Text.RegularExpressions;

namespace IPop.Web.Services;

/// <summary>One place call sound can go in the native Android app (earpiece / speaker / bluetooth / headset).</summary>
public record AudioRoute(string Id, string Type, string Label, bool Active);

/// <summary>
/// What the Audio button shows, read from js/call-devices.js (<c>describe()</c>): the microphones and speakers,
/// which ones the call uses right now, and what this browser can do. The call code owns the selection;
/// this is only a snapshot of it.
/// </summary>
public record AudioPanel(
    List<AudioDevice> Inputs, List<AudioDevice> Outputs, string? InputId = null, string? OutputId = null,
    bool OutputSupported = true, string Platform = "web", List<AudioRoute>? Routes = null)
{
    /// One row of the Speaker or Microphone list. Value is what goes back to the device module.
    public sealed record Row(string Value, string Icon, string Title, string? Sub, bool On);

    public bool HasRoutes => Routes is { Count: > 0 };

    /// iPhone / iPad Safari: no output choice in the web, the user changes it from Control Center.
    public bool IsIos => Platform == "ios";

    /// The Speaker rows. Empty on iOS and on a browser with no setSinkId (the panel shows a note instead).
    public List<Row> SpeakerRows()
    {
        if (HasRoutes)
            return Routes!.Select(r => new Row(r.Id, RouteIcon(r.Type), RouteTitle(r), RouteSub(r.Type), r.Active)).ToList();
        if (IsIos || !OutputSupported) return [];
        if (Outputs.Count == 0) return [new Row("", "volume-2", "System default", null, true)];
        if (Unnamed(Outputs)) return [new Row("", "volume-2", "Default speaker", null, true)];
        return Outputs.Select(o => DeviceRow(o, "volume-2", (OutputId ?? "") == o.Id)).ToList();
    }

    /// Before the microphone is allowed the browser lists one device without a name: not something to pick, only "the default".
    public static bool Unnamed(List<AudioDevice> list) => list.Count > 0 && list.All(d => d.Id == "" && NamelessRx.IsMatch(d.Label));
    private static readonly Regex NamelessRx = new(@"^(Microphone|Speaker) \d+$", RegexOptions.CultureInvariant);

    public List<Row> MicrophoneRows() =>
        Unnamed(Inputs) ? [new Row("", "mic", "Default microphone", "Not allowed yet", true)] : Inputs.Select(i => DeviceRow(i, "mic", (InputId ?? "") == i.Id)).ToList();

    /// The Audio button's icon: where sound goes now.
    public string Icon
    {
        get
        {
            if (HasRoutes) return RouteIcon(Routes!.FirstOrDefault(r => r.Active)?.Type ?? "speaker");
            if (IsIos || !OutputSupported) return "volume-2";
            var on = Outputs.FirstOrDefault(o => o.Id == (OutputId ?? ""));
            return on is null ? "volume-2" : KindIcon(Kind(on.Label), "volume-2");
        }
    }

    /// Spoken name of the active output, for the button's aria-label.
    public string Summary
    {
        get
        {
            if (HasRoutes) return Routes!.FirstOrDefault(r => r.Active) is { } r ? RouteTitle(r) : "speaker";
            if (IsIos || !OutputSupported) return "system default";
            return Outputs.FirstOrDefault(o => o.Id == (OutputId ?? "")) is { } o ? Plain(o.Label) : "system default";
        }
    }

    private static Row DeviceRow(AudioDevice d, string fallbackIcon, bool on)
    {
        var kind = Kind(d.Label);
        var sub = kind ?? (d.Id == "" ? "Default" : null);
        return new Row(d.Id, KindIcon(kind, fallbackIcon), Plain(d.Label), sub, on);
    }

    private static string RouteIcon(string type) => type switch
    {
        "earpiece" => "phone",
        "bluetooth" => "bluetooth",
        "headset" => "headphones",
        _ => "volume-2",
    };

    private static string RouteTitle(AudioRoute r) => r.Type switch
    {
        "earpiece" => "Earpiece",
        "speaker" => "Speaker",
        _ => string.IsNullOrWhiteSpace(r.Label) ? (r.Type == "bluetooth" ? "Bluetooth" : "Headset") : r.Label,
    };

    private static string? RouteSub(string type) => type switch { "bluetooth" => "Bluetooth", "headset" => "Headset", _ => null };

    private static readonly Regex BluetoothRx = new(@"bluetooth|airpods|buds|hands-?free|\bbt\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HeadsetRx = new(@"head(set|phone)|earphone|earbud|jabra|plantronics|poly\b|wired", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// "Bluetooth" / "Headset" when the device name says so; null for a plain speaker or microphone.
    public static string? Kind(string label) =>
        BluetoothRx.IsMatch(label) ? "Bluetooth" : HeadsetRx.IsMatch(label) ? "Headset" : null;

    /// The icon on a "Switched to X" toast: where the sound went.
    public static string ToastIcon(string message) =>
        Kind(message) is { } kind ? KindIcon(kind, "volume-2")
        : message.Contains("earpiece", StringComparison.OrdinalIgnoreCase) ? "phone" : "volume-2";

    private static string KindIcon(string? kind, string fallback) => kind switch { "Bluetooth" => "bluetooth", "Headset" => "headphones", _ => fallback };

    /// Chrome's "Default - X" entry, shown as X (the row says "Default" next to it).
    public static string Plain(string label) => Regex.Replace(label, @"^default\s*-\s*", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
