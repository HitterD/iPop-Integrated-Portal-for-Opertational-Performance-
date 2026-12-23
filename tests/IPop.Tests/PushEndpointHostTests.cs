using System.Net;
using System.Net.Sockets;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications.Push;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Audit 2026-12-23, S8: the server only posts to browsers' push services, and a person has a bounded number of devices.
public class PushEndpointHostTests
{
    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/x")]
    [InlineData("https://jmt17.google.com/fcm/send/x")]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/x")]
    [InlineData("https://wns2-par02p.notify.windows.com/w/?token=x")]
    [InlineData("https://web.push.apple.com/x")]
    public void Real_push_services_are_accepted(string endpoint) => Assert.True(PushEndpoints.IsValidEndpoint(endpoint));

    [Theory]
    [InlineData("https://192.168.2.17:30001/x")]
    [InlineData("https://127.0.0.1/x")]
    [InlineData("https://grafana.internal/x")]
    [InlineData("https://fcm.googleapis.com.evil.test/x")]
    [InlineData("https://evilnotify.windows.com/x")]
    [InlineData("https://fcm.googleapis.com@10.0.0.1/x")]
    [InlineData("https://fcm.googleapis.com:8443/x")]
    [InlineData("https://user@fcm.googleapis.com/x")]
    [InlineData("http://fcm.googleapis.com/x")]
    public void Any_other_address_is_refused(string endpoint) => Assert.False(PushEndpoints.IsValidEndpoint(endpoint));

    [Fact]
    public async Task A_row_stored_before_the_rule_is_never_posted_to()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var ecdsa = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var k = ecdsa.ExportParameters(true);
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var transport = new WebPushTransport(new PushOptions { VapidPublicKey = B64([4, .. k.Q.X!, .. k.Q.Y!]), VapidPrivateKey = B64(k.D!) }, NullLogger<WebPushTransport>.Instance);
        var sub = new PushSubscription { Endpoint = $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/x", P256dh = B64([4, .. k.Q.X!, .. k.Q.Y!]), Auth = B64(new byte[16]) };

        var outcome = await transport.SendAsync(sub, "{}", TimeSpan.FromMinutes(1), false, null, default);

        Assert.Equal(new PushSendOutcome(PushSendResult.Rejected, "host-not-allowed"), outcome);   // not Gone: the row stays
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task The_twenty_first_device_only_replaces_one_unseen_for_a_month()
    {
        using var t = new TestDb();
        var user = t.AddUser("U1");
        var now = DateTime.UtcNow;
        for (var i = 0; i < PushEndpoints.MaxDevices - 1; i++) Add(t, user.Id, i, now.AddDays(-i));
        Assert.True(await PushEndpoints.MakeRoomAsync(t.Db, user.Id, now, default));          // 19: room left

        Add(t, user.Id, 90, now.AddDays(-20));                                                // 20, all used this month
        Assert.False(await PushEndpoints.MakeRoomAsync(t.Db, user.Id, now, default));

        var idle = t.Db.PushSubscriptions.Single(s => s.Endpoint.EndsWith("/90"));
        idle.LastSeenAt = now.AddDays(-31);
        t.Db.SaveChanges();
        Assert.True(await PushEndpoints.MakeRoomAsync(t.Db, user.Id, now, default));
        t.Db.SaveChanges();
        Assert.Equal(PushEndpoints.MaxDevices - 1, t.Verify().PushSubscriptions.Count());
        Assert.DoesNotContain(t.Verify().PushSubscriptions, s => s.Endpoint.EndsWith("/90"));
    }

    private static void Add(TestDb t, Guid user, int n, DateTime seen)
    {
        t.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = user, Endpoint = $"https://fcm.googleapis.com/fcm/send/{n}", P256dh = "k", Auth = "a", CreatedAt = seen, LastSeenAt = seen });
        t.Db.SaveChanges();
    }
}
