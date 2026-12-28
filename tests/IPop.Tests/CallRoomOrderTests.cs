using System.Reflection;
using Bunit;
using IPop.Application.Calls;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// The POST /api/calls response (Ringing) read after the hub already said the other side answered (Active): the late
/// Ringing copy must not put a connected call back on "Calling…" (which also hid the camera controls and broke the
/// "Video call" auto-camera when someone answered within a moment). A real ring of a new room still lands.
[Collection("AvatarPhotos")]
public class CallRoomOrderTests
{
    private static Task Apply(CallState calls, CallRoomDto room) =>
        (Task)typeof(CallState).GetMethod("HandleCallRoomChangedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(calls, [room])!;

    [Fact]
    public async Task A_late_ringing_copy_of_the_active_call_is_ignored()
    {
        using var ctx = CallVideoUiTests.Context(false, out var calls);
        var active = CallVideoUiTests.ActiveCall();
        CallVideoUiTests.SetCurrent(calls, active);

        await Apply(calls, active with { Status = CallStatus.Ringing });

        Assert.Equal(CallStatus.Active, calls.Current!.Status);
        Assert.True(calls.IsActiveCall);
        Assert.Empty(ctx.JSInterop.Invocations["ipopAudio.playDialTone"]);
    }

    [Fact]
    public void Only_a_ringing_copy_of_the_same_active_room_counts_as_stale()
    {
        using var ctx = CallVideoUiTests.Context(false, out var calls);
        var active = CallVideoUiTests.ActiveCall();
        var stale = typeof(CallState).GetMethod("IsStaleRinging", BindingFlags.Instance | BindingFlags.NonPublic)!;
        bool Stale(CallRoomDto r) => (bool)stale.Invoke(calls, [r])!;

        Assert.False(Stale(active with { Status = CallStatus.Ringing }));   // nothing on screen yet: a real ring
        CallVideoUiTests.SetCurrent(calls, active);
        Assert.True(Stale(active with { Status = CallStatus.Ringing }));
        Assert.False(Stale(active with { Status = CallStatus.Ended }));     // hang-up still lands
        Assert.False(Stale(active with { Id = Guid.NewGuid(), Status = CallStatus.Ringing }));   // another call (call waiting)
        CallVideoUiTests.SetCurrent(calls, active with { Status = CallStatus.Ringing });
        Assert.False(Stale(active with { Status = CallStatus.Ringing }));   // still ringing here: the same news again
    }
}
