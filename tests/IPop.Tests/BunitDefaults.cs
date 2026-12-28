using System.Runtime.CompilerServices;
using Bunit;
using Xunit;

namespace IPop.Tests;

/// bUnit's WaitForAssertion/WaitForElement/WaitForState give up after 1 second by default. On a loaded CI
/// runner a first render (JIT, DI, SQLite) can take longer, and ~500 waits across the suite fail on that
/// alone (BIGIS 64). A wait returns the moment its condition holds, so a higher ceiling costs nothing
/// when the component is healthy; it only bounds how long a genuinely broken one hangs. Waits that pass
/// their own timeout keep it.
internal static class BunitDefaults
{
    [ModuleInitializer]
    internal static void Init() => BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(30);
}

public class BunitDefaultsTests
{
    [Fact]
    public void Waits_default_to_the_ci_safe_ceiling() =>
        Assert.Equal(TimeSpan.FromSeconds(30), BunitContext.DefaultWaitTimeout);
}
