using System.Runtime.CompilerServices;
using Bunit;

namespace IPop.Tests;

/// bUnit's WaitFor* helpers give up after 1 second by default. On a busy CI runner (4000+ tests in
/// parallel, sometimes under libfaketime) a component that debounces and then awaits a fake HTTP
/// handler can need longer, and the test fails although the component is right
/// (e.g. PhoneSearchTests on main 0f19367, passed on re-run). A waiter returns as soon as its
/// assertion passes, so a longer ceiling only slows tests that would fail anyway.
/// Calls that pass their own timeout are unchanged.
internal static class BunitWaitTimeout
{
    [ModuleInitializer]
    internal static void Init() => BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(5);
}
