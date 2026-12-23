using IPop.Application.Notifier;
using Xunit;

namespace IPop.Tests;

/// The server's "sound" of a notification as the Windows Notifier reads it: only "none" (a KPI mail) is silent. A
/// missing or unknown value sounds as before, so an older server changes nothing. The wiring into the app is checked by
/// tests/notifier-silent-sound.test.cjs.
public class NotifierSilentSoundTests
{
    [Theory]
    [InlineData("none", true)]
    [InlineData("normal", false)]
    [InlineData("long", false)]
    [InlineData("", false)]
    [InlineData("something-new", false)]
    [InlineData(null, false)]
    public void Only_sound_none_is_silent(string? sound, bool silent) => Assert.Equal(silent, NotifierSettings.IsSilent(sound));
}
