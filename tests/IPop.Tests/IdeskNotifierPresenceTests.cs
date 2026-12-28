using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Tickets;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace IPop.Tests;

/// BIGIS 71 contract: POST /api/idesk/notifier-presence {"email"} → {"online"}, signed like the iDesk webhook.
public class IdeskNotifierPresenceTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    private static readonly IdeskOptions Options = new() { ClientId = "ipop", ClientSecret = Secret };

    private static HeaderDictionary Signed(string body, string client = "ipop", string secret = Secret, DateTimeOffset? at = null)
    {
        var ts = (at ?? Now).ToUnixTimeMilliseconds().ToString();
        return new HeaderDictionary
        {
            [IdeskSignature.ClientIdHeader] = client,
            [IdeskSignature.TimestampHeader] = ts,
            [IdeskSignature.SignatureHeader] = IdeskSignature.Sign(secret, ts, body),
        };
    }

    private static string Body(string email) => JsonSerializer.Serialize(new { email });

    private static async Task<(int Status, JsonElement Json)> Ask(TestDb t, string body, HeaderDictionary h, IdeskOptions? o = null)
    {
        var (status, result) = await IdeskPresenceEndpoint.EvaluateAsync(t.Db, o ?? Options, h, body, Now, default);
        return (status, JsonSerializer.SerializeToElement(result));
    }

    private static void Notifier(TestDb t, Guid userId, DateTime lastSeen) { t.Db.NotifierDevices.Add(new NotifierDevice
        { Id = Guid.NewGuid(), UserId = userId, DeviceKey = "pc-" + Guid.NewGuid().ToString("N")[..12], MachineName = "PC1", FirstSeenAt = lastSeen, LastSeenAt = lastSeen }); t.Db.SaveChanges(); }

    [Fact]
    public async Task Online_when_the_notifier_reported_within_the_online_window_email_any_case()
    {
        using var t = new TestDb();
        var u = t.AddUser("0001");
        Notifier(t, u.Id, Now.UtcDateTime.AddSeconds(-90));
        var body = Body("  0001@T.co ");
        var (status, json) = await Ask(t, body, Signed(body));
        Assert.Equal(200, status);
        Assert.True(json.GetProperty("online").GetBoolean());
    }

    [Fact]
    public async Task Offline_when_stale_unknown_inactive_or_never_installed()
    {
        using var t = new TestDb();
        var stale = t.AddUser("0002"); Notifier(t, stale.Id, Now.UtcDateTime - NotifierDevice.OnlineWindow - TimeSpan.FromSeconds(1));
        var gone = t.AddUser("0003", active: false); Notifier(t, gone.Id, Now.UtcDateTime);
        t.AddUser("0004");
        foreach (var email in new[] { "0002@t.co", "0003@t.co", "0004@t.co", "nobody@t.co" })
        {
            var body = Body(email);
            var (status, json) = await Ask(t, body, Signed(body));
            Assert.Equal(200, status);
            Assert.False(json.GetProperty("online").GetBoolean());
        }
    }

    [Fact]
    public async Task Wrong_secret_client_stale_timestamp_or_tampered_body_is_unauthorized()
    {
        using var t = new TestDb();
        var u = t.AddUser("0001"); Notifier(t, u.Id, Now.UtcDateTime);
        var body = Body("0001@t.co");
        Assert.Equal(401, (await Ask(t, body, Signed(body, secret: "another-secret-another-secret-12345"))).Status);
        Assert.Equal(401, (await Ask(t, body, Signed(body, client: "other"))).Status);
        Assert.Equal(401, (await Ask(t, body, Signed(body, at: Now.AddMinutes(-6)))).Status);
        Assert.Equal(401, (await Ask(t, Body("someone@t.co"), Signed(body))).Status); // signed for another email
        Assert.Equal(401, (await Ask(t, body, new HeaderDictionary())).Status);
    }

    [Fact]
    public async Task Unreadable_or_oversized_bodies_and_unconfigured_integration_are_refused()
    {
        using var t = new TestDb();
        Assert.Equal(400, (await Ask(t, "{}", Signed("{}"))).Status);
        Assert.Equal(400, (await Ask(t, "not json", Signed("not json"))).Status);
        Assert.Equal(413, (await IdeskPresenceEndpoint.EvaluateAsync(t.Db, Options, new HeaderDictionary(), null, Now, default)).Status);
        var body = Body("0001@t.co");
        Assert.Equal(503, (await Ask(t, body, Signed(body), new IdeskOptions { ClientSecret = "short" })).Status);
    }
}
