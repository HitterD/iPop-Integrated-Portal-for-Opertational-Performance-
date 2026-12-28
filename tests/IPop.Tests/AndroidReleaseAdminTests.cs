using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications.Push;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// /api/admin/app-releases/android: pilot list (add / remove with audit) and the release status.
public class AndroidReleaseAdminTests
{
    private const string Base = "/api/admin/app-releases/android";
    private static readonly string Admin = AndroidReleaseHost.Token("A1", admin: true);

    private static async Task<JsonElement> Json(HttpResponseMessage res) => JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();

    [Theory]
    [InlineData("GET", "")]
    [InlineData("GET", "/pilots")]
    [InlineData("POST", "/pilots")]
    [InlineData("DELETE", "/pilots/U1")]
    public async Task Only_admins_may_use_it(string method, string path)
    {
        using var t = new TestDb();
        t.AddUser("U1");
        await using var h = await AndroidReleaseHost.StartAsync(t);
        var m = new HttpMethod(method);
        object? body = method == "POST" ? new { nik = "U1" } : null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Send(m, Base + path, null, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(m, Base + path, AndroidReleaseHost.Token("U1"), body)).StatusCode);
        Assert.Empty(await t.Verify().AppReleasePilots.ToListAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Send(m, Base + path, "garbage", body)).StatusCode);
    }

    [Fact]
    public async Task Add_list_remove_with_audit()
    {
        using var t = new TestDb();
        t.AddUser("U2");
        await using var h = await AndroidReleaseHost.StartAsync(t);

        var add = await h.Send(HttpMethod.Post, Base + "/pilots", Admin, new { nik = " U2 " });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var row = await Json(add);
        Assert.Equal("U2", row.GetProperty("nik").GetString());
        Assert.Equal("User U2", row.GetProperty("name").GetString());
        Assert.Equal("A1", row.GetProperty("addedBy").GetString());

        // Adding again is a no-op that returns the same row.
        var again = await h.Send(HttpMethod.Post, Base + "/pilots", Admin, new { nik = "U2" });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(row.GetProperty("addedAt").GetDateTime(), (await Json(again)).GetProperty("addedAt").GetDateTime());
        Assert.Single(await t.Verify().AppReleasePilots.ToListAsync());

        var list = await Json(await h.Send(HttpMethod.Get, Base + "/pilots", Admin));
        Assert.Equal(["U2"], list.EnumerateArray().Select(p => p.GetProperty("nik").GetString()).ToArray());

        Assert.Equal(HttpStatusCode.NoContent, (await h.Send(HttpMethod.Delete, Base + "/pilots/U2", Admin)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(HttpMethod.Delete, Base + "/pilots/U2", Admin)).StatusCode);
        Assert.Empty(await t.Verify().AppReleasePilots.ToListAsync());

        var audit = await t.Verify().AuditLogs.OrderBy(a => a.CreatedAt).ToListAsync();
        Assert.Equal(["app-release.pilot.add", "app-release.pilot.remove"], audit.Select(a => a.Action).ToArray());
        Assert.All(audit, a => { Assert.Equal("A1", a.ActorNik); Assert.Equal("U2", a.EntityId); Assert.Equal("AppReleasePilot", a.Entity); });
    }

    [Theory]
    [InlineData("NOBODY", HttpStatusCode.NotFound)]
    [InlineData("", HttpStatusCode.BadRequest)]
    [InlineData("   ", HttpStatusCode.BadRequest)]
    [InlineData("123456789012345678901234567890123", HttpStatusCode.BadRequest)]
    public async Task Unknown_or_malformed_nik_is_rejected_and_not_stored(string nik, HttpStatusCode expected)
    {
        using var t = new TestDb();
        await using var h = await AndroidReleaseHost.StartAsync(t);
        Assert.Equal(expected, (await h.Send(HttpMethod.Post, Base + "/pilots", Admin, new { nik })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Send(HttpMethod.Post, Base + "/pilots", Admin, new { })).StatusCode);
        Assert.Empty(await t.Verify().AppReleasePilots.ToListAsync());
        Assert.Empty(await t.Verify().AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task A_notifier_pilot_row_is_not_listed_or_removed_here()
    {
        using var t = new TestDb();
        t.AddUser("U3");
        t.Db.AppReleasePilots.Add(new AppReleasePilot { Id = Guid.NewGuid(), Nik = "U3", App = "notifier", AddedAt = DateTime.UtcNow });
        t.Db.SaveChanges();
        await using var h = await AndroidReleaseHost.StartAsync(t);
        Assert.Empty((await Json(await h.Send(HttpMethod.Get, Base + "/pilots", Admin))).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(HttpMethod.Delete, Base + "/pilots/U3", Admin)).StatusCode);
        // The same person can be an Android pilot too: unique per (App, Nik).
        Assert.Equal(HttpStatusCode.Created, (await h.Send(HttpMethod.Post, Base + "/pilots", Admin, new { nik = "U3" })).StatusCode);
        Assert.Equal(2, await t.Verify().AppReleasePilots.CountAsync());
    }

    [Fact]
    public async Task A_pilot_added_by_the_admin_gets_the_pilot_manifest_and_loses_it_when_removed()
    {
        using var t = new TestDb();
        t.AddUser("U4");
        await using var h = await AndroidReleaseHost.StartAsync(t);
        var (stable, pilot) = (AndroidReleaseHost.Payload("stable", 5, "2.2.0"), AndroidReleaseHost.Payload("pilot", 6, "2.3.0"));
        h.WriteRelease(stable, "s", pilot, "p");
        async Task<string> Seen() => (await Json(await h.Send(HttpMethod.Get, "/api/app/android/release", AndroidReleaseHost.Token("U4")))).GetProperty("payload").GetString()!;
        Assert.Equal(stable, await Seen());
        await h.Send(HttpMethod.Post, Base + "/pilots", Admin, new { nik = "U4" });
        Assert.Equal(pilot, await Seen());
        await h.Send(HttpMethod.Delete, Base + "/pilots/U4", Admin);
        Assert.Equal(stable, await Seen());
    }

    [Fact]
    public async Task Status_without_a_release_file()
    {
        using var t = new TestDb();
        await using var h = await AndroidReleaseHost.StartAsync(t);
        var s = await Json(await h.Send(HttpMethod.Get, Base, Admin));
        Assert.False(s.GetProperty("releaseFileFound").GetBoolean());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("stable").ValueKind);
        Assert.Equal(JsonValueKind.Null, s.GetProperty("pilot").ValueKind);
        Assert.Equal(0, s.GetProperty("devices").GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Status_shows_versions_apk_presence_pilots_and_installed_version_spread()
    {
        using var t = new TestDb();
        t.AddUser("U5");
        t.Db.AppReleasePilots.Add(new AppReleasePilot { Id = Guid.NewGuid(), Nik = "U5", App = "android", AddedBy = "A1", AddedAt = DateTime.UtcNow });
        t.Db.SaveChanges();
        var now = DateTime.UtcNow;
        await Phone(t, "tok-a", now, "2.1.0");
        await Phone(t, "tok-b", now, "2.0.1", "2.1.0");   // updated since: the latest report wins
        await Phone(t, "tok-c", now, "2.1.0");
        await Phone(t, "tok-d", now);                      // never reported
        await Phone(t, "tok-old", now.AddDays(-40), "1.0.0");   // not seen for 40 days: left out
        t.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = t.AddUser("U6").Id, Endpoint = "https://push.example/web", P256dh = "x", Auth = "y", CreatedAt = now, LastSeenAt = now });
        t.Db.SaveChanges();

        await using var h = await AndroidReleaseHost.StartAsync(t);
        File.WriteAllBytes(Path.Combine(h.Dir, "ipop-5.apk"), [1, 2, 3]);
        h.WriteRelease(AndroidReleaseHost.Payload("stable", 5, "2.2.0", mandatory: true), "s", AndroidReleaseHost.Payload("pilot", 6, "2.3.0"), "p");
        var s = await Json(await h.Send(HttpMethod.Get, Base, Admin));
        Assert.True(s.GetProperty("releaseFileFound").GetBoolean());
        var stable = s.GetProperty("stable");
        Assert.Equal(5, stable.GetProperty("versionCode").GetInt32());
        Assert.Equal("2.2.0", stable.GetProperty("versionName").GetString());
        Assert.True(stable.GetProperty("mandatory").GetBoolean());
        Assert.Equal(4, stable.GetProperty("minSupported").GetInt32());
        Assert.True(stable.GetProperty("apkPresent").GetBoolean());
        var pilot = s.GetProperty("pilot");
        Assert.Equal(6, pilot.GetProperty("versionCode").GetInt32());
        Assert.False(pilot.GetProperty("apkPresent").GetBoolean());
        Assert.DoesNotContain("payload", s.ToString());   // the signed payload/sig are not echoed here
        Assert.Equal(["U5"], s.GetProperty("pilots").EnumerateArray().Select(p => p.GetProperty("nik").GetString()).ToArray());
        var devices = s.GetProperty("devices");
        Assert.Equal(4, devices.GetProperty("total").GetInt32());
        Assert.Equal(["2.1.0=3", "unknown=1"],
            devices.GetProperty("versions").EnumerateArray().Select(v => $"{v.GetProperty("appVersion").GetString()}={v.GetProperty("devices").GetInt32()}").ToArray());
    }

    /// A native phone (PushSubscription) that reported the given app versions one after another.
    private static async Task Phone(TestDb t, string token, DateTime seen, params string[] reportedVersions)
    {
        var u = t.AddUser("D" + Guid.NewGuid().ToString("N")[..8]);
        var sub = new PushSubscription { Id = Guid.NewGuid(), UserId = u.Id, Endpoint = NativePush.EndpointOf(token), P256dh = "-", Auth = "-", CreatedAt = seen, LastSeenAt = seen };
        t.Db.PushSubscriptions.Add(sub);
        var at = DateTime.UtcNow.AddHours(-reportedVersions.Length);
        foreach (var version in reportedVersions)
        {
            at = at.AddHours(1);
            var job = new PushJob { Id = Guid.NewGuid(), Kind = "chat", CreatedAt = at, NextAttemptAt = at };
            var d = new PushDelivery
            {
                Id = Guid.NewGuid(), JobId = job.Id, SubscriptionId = sub.Id, UserId = u.Id, Kind = "chat", Provider = "fcm-app",
                Status = "accepted", NextAttemptAt = at, ExpiresAt = at.AddHours(12), CreatedAt = at, UpdatedAt = at,
            };
            t.Db.PushJobs.Add(job); t.Db.PushDeliveries.Add(d); t.Db.SaveChanges();
            Assert.Equal(PushEndpoints.ReceiptResult.Recorded, await PushEndpoints.RecordReceiptAsync(t.Verify(),
                new PushEndpoints.NativeReceiptRequest(d.Id.ToString("N"), "chat", "shown", "imp=4", version, "TC22", 34), at, default));
        }
        t.Db.SaveChanges();
    }
}
