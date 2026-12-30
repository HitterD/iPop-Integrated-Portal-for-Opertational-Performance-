using Windows.Media.Core;
using Windows.Media.Playback;

using IPop.Application.Notifications;

namespace IPop.Notifier.Core;

/// iPop's own notification sounds (same files as the web app, wwwroot/sounds), one per module. Which file a module
/// plays is the person's pick from iPop's notification settings (ui-prefs "sounds", the same on every PC and in the
/// web app); the default is the module's own sound. Toasts stay silent, so there is exactly one sound per event.
public static class Sounds
{
    /// The person's picks (set at sign-in and whenever they change in iPop; defaults until then).
    public static NotificationSoundPrefs Prefs { get; set; } = NotificationSoundPrefs.Default;

    /// The sound file for a notification, or null when the server marked it silent or the person chose "No sound" for
    /// its module.
    public static string? For(Notice n)
    {
        if (n.Silent) return null;
        var (module, urgent) = NotificationSoundPrefs.ModuleFor(n.Module, n.EventType);
        return Prefs.FileFor(module, urgent);
    }

    /// The sound file for a module key ("dm", "group", "mail", …), e.g. for a chat toast or the Settings preview.
    public static string? ForModule(string module) => Prefs.FileFor(module, urgent: false);

    /// A notification's sound; twice for a "long" one (URGENT mail).
    public static void Play(Notice n, NotifierSettings s) => Play(For(n), s, n.Long ? 2 : 1);

    /// A ringtone: repeats until disposed. null = sounds off.
    public static Tone? Loop(string name, NotifierSettings s)
    {
        if (!s.Sound || s.Volume <= 0) return null;
        try
        {
            var player = new MediaPlayer
            {
                Source = MediaSource.CreateFromUri(new Uri(Path.Combine(AppInfo.AssetsDir, name + ".mp3"))),
                Volume = s.Volume / 100.0,
                AudioCategory = MediaPlayerAudioCategory.Alerts,
                IsLoopingEnabled = true,
            };
            var tone = new Tone(player);
            player.MediaFailed += (_, e) => { tone.Failed = true; Log.Warn("sound", $"{name} not played: {e.Error}"); };
            if (Environment.GetEnvironmentVariable("IPOP_NOTIFIER_QA_DIR") is { Length: > 0 })
            {
                Log.Info("sound", "loop " + name);
                player.PlaybackSession.PlaybackStateChanged += (p, _) => Log.Info("sound", $"{name} {p.PlaybackState} at {p.Position.TotalSeconds:0.0}s of {p.NaturalDuration.TotalSeconds:0.0}s");
            }
            player.Play();
            return tone;
        }
        catch (Exception ex) { Log.Warn("sound", $"not played: {ex.GetType().Name}"); return null; }
    }

    /// A ringtone on the player, and whether it is really sounding.
    public sealed class Tone(MediaPlayer player) : IDisposable
    {
        private bool disposed;
        public volatile bool Failed;
        public bool Playing => !disposed && !Failed && player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        public void Dispose() { if (disposed) return; disposed = true; player.Dispose(); }
    }

    public static void Play(string? name, NotifierSettings s, int times = 1)
    {
        if (name is null || !s.Sound || s.Volume <= 0) return;
        var file = Path.Combine(AppInfo.AssetsDir, name + ".mp3");
        if (!File.Exists(file)) file = Path.Combine(AppInfo.AssetsDir, "system.mp3");
        try
        {
            var player = new MediaPlayer
            {
                Source = MediaSource.CreateFromUri(new Uri(file)),
                Volume = s.Volume / 100.0,
                AudioCategory = MediaPlayerAudioCategory.Alerts,
            };
            var left = times;
            player.MediaEnded += (p, _) =>
            {
                if (--left <= 0) { p.Dispose(); return; }
                p.PlaybackSession.Position = TimeSpan.Zero;
                p.Play();
            };
            player.MediaFailed += (p, _) => p.Dispose();
            player.Play();
            if (Environment.GetEnvironmentVariable("IPOP_NOTIFIER_QA_DIR") is { Length: > 0 }) Log.Info("sound", $"play {name} x{times}");
        }
        catch (Exception ex) { Log.Warn("sound", $"not played: {ex.GetType().Name}"); }
    }
}
