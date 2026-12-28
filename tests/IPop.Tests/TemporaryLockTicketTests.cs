using IPop.Api.Endpoints;
using IPop.Application.Attachments;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// PR #142 review: file tickets, media streams and recording tickets run without the JWT and checked LockedUntil
/// themselves, so a 15-minute wrong-password lock still broke downloads, video and recordings of a signed-in person.
/// Same rule as AccessTokenGuard now: only an admin lock (far future) refuses.
public class TemporaryLockTicketTests
{
    private static readonly DateTime AdminLock = new(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static async Task Lock(TestDb t, DateTime until) =>
        await t.Verify().Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.LockedUntil, until));

    [Fact]
    public async Task File_ticket_user_check()
    {
        using var t = new TestDb();
        var u = t.AddUser("20140312", mustChange: false);
        await Lock(t, DateTime.UtcNow.AddMinutes(15));
        Assert.True(await FileTicketEndpoints.TicketUserAllowedAsync(t.Verify(), u.Id, default));
        await Lock(t, AdminLock);
        Assert.False(await FileTicketEndpoints.TicketUserAllowedAsync(t.Verify(), u.Id, default));
    }

    [Fact]
    public async Task Media_stream_check()
    {
        using var t = new TestDb();
        var u = t.AddUser("20140312", mustChange: false);
        var m = new MediaStreamEndpoints.MediaRef("files", "k", u.Id, "a.mp4", "video/mp4");
        await Lock(t, DateTime.UtcNow.AddMinutes(15));
        Assert.True(await MediaStreamEndpoints.StillAllowedAsync(m, t.Verify(), Array.Empty<IAttachmentAccessPolicy>(), default));
        await Lock(t, AdminLock);
        Assert.False(await MediaStreamEndpoints.StillAllowedAsync(m, t.Verify(), Array.Empty<IAttachmentAccessPolicy>(), default));
    }
}
