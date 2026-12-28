using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace IPop.Tests;

/// GET /api/app/android/release: anonymous, channel by NIK, the signed manifest returned exactly as the operator wrote it.
public class AndroidReleaseTests
{
    private static readonly string Stable = AndroidReleaseHost.Payload("stable", 5, "2.2.0");
    private static readonly string Pilot = AndroidReleaseHost.Payload("pilot", 6, "2.3.0-rc1");
    private static string StableSig => AndroidReleaseHost.Sig("stable");
    private static string PilotSig => AndroidReleaseHost.Sig("pilot");

    private static async Task<(string Payload, string Sig)> Get(AndroidReleaseHost h, string? bearer = null)
    {
        var res = await h.Send(HttpMethod.Get, "/api/app/android/release", bearer);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("no-store", res.Headers.CacheControl!.ToString());
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(["payload", "sig"], doc.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray());
        return (doc.RootElement.GetProperty("payload").GetString()!, doc.RootElement.GetProperty("sig").GetString()!);
    }

    private static void AddPilot(TestDb t, string nik, string app = "android")
    {
        t.AddUser(nik);
        t.Db.AppReleasePilots.Add(new IPop.Core.Entities.AppReleasePilot { Id = Guid.NewGuid(), Nik = nik, App = app, AddedAt = DateTime.UtcNow });
        t.Db.SaveChanges();
    }

    [Fact]
    public async Task No_token_gets_stable()
    {
        using var t = new TestDb();
        await using var h = await AndroidReleaseHost.StartAsync(t);
        h.WriteRelease(Stable, StableSig, Pilot, PilotSig);
        Assert.Equal((Stable, StableSig), await Get(h));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("wrong-key")]
    [InlineData("expired")]
    public async Task Invalid_token_gets_stable_not_401(string kind)
    {
        using var t = new TestDb();
        AddPilot(t, "P100");
        await using var h = await AndroidReleaseHost.StartAsync(t);
        h.WriteRelease(Stable, StableSig, Pilot, PilotSig);
        var token = kind switch
        {
            "garbage" => "not.a.jwt",
            "wrong-key" => AndroidReleaseHost.Token("P100", key: "another-signing-key-0123456789-0123456789-xx"),
            _ => AndroidReleaseHost.Token("P100", expires: DateTime.UtcNow.AddMinutes(-1)),
        };
        // Even a pilot's NIK in a token that does not validate is just an anonymous caller.
        Assert.Equal((Stable, StableSig), await Get(h, token));
    }

    [Fact]
    public async Task Pilot_nik_gets_the_newer_pilot_manifest_others_get_stable()
    {
        using var t = new TestDb();
        AddPilot(t, "P101");
        t.AddUser("N102");
        await using var h = await AndroidReleaseHost.StartAsync(t);
        h.WriteRelease(Stable, StableSig, Pilot, PilotSig);
        Assert.Equal((Pilot, PilotSig), await Get(h, AndroidReleaseHost.Token("P101")));
        Assert.Equal((Stable, StableSig), await Get(h, AndroidReleaseHost.Token("N102")));
        Assert.Equal((Stable, StableSig), await Get(h, AndroidReleaseHost.Token("NOBODY")));
    }

    [Fact]
    public async Task A_pilot_listed_for_another_app_is_not_an_android_pilot()
    {
        using var t = new TestDb();
        AddPilot(t, "P103", app: "notifier");
        await using var h = await AndroidReleaseHost.StartAsync(t);
        h.WriteRelease(Stable, StableSig, Pilot, PilotSig);
        Assert.Equal((Stable, StableSig), await Get(h, AndroidReleaseHost.Token("P103")));
    }

    [Theory]
    [InlineData(5)]   // pilot equals stable
    [InlineData(4)]   // pilot older than stable
    public async Task Pilot_that_is_not_newer_than_stable_gets_stable(int pilotCode)
    {
        using var t = new TestDb();
        AddPilot(t, "P104");
        await using var h = await AndroidReleaseHost.StartAsync(t);
        h.WriteRelease(Stable, StableSig, AndroidReleaseHost.Payload("pilot", pilotCode, "x"), PilotSig);
        Assert.Equal((Stable, StableSig), await Get(h, AndroidReleaseHost.Token("P104")));
    }

    [Fact]
    public async Task Pilot_without_a_pilot_manifest_gets_stable()
    {
        using var t = new TestDb();
        AddPilot(t, "P105");
        await using var h = await AndroidReleaseHost.StartAsync(t);
        h.WriteRelease(Stable, StableSig);
        Assert.Equal((Stable, StableSig), await Get(h, AndroidReleaseHost.Token("P105")));
    }

    [Fact]
    public async Task Payload_and_sig_are_returned_byte_for_byte_as_in_the_file()
    {
        using var t = new TestDb();
        AddPilot(t, "P106");
        await using var h = await AndroidReleaseHost.StartAsync(t);
        h.WriteRelease(Stable, StableSig, Pilot, PilotSig);
        // Read the string back out of the file independently of the server and compare the UTF-8 bytes.
        using var file = JsonDocument.Parse(await File.ReadAllBytesAsync(h.ReleasePath));
        foreach (var (who, channel) in new[] { (null as string, "stable"), ("P106", "pilot") })
        {
            var (payload, sig) = await Get(h, who is null ? null : AndroidReleaseHost.Token(who));
            Assert.Equal(Encoding.UTF8.GetBytes(file.RootElement.GetProperty(channel).GetProperty("payload").GetString()!), Encoding.UTF8.GetBytes(payload));
            Assert.Equal(file.RootElement.GetProperty(channel).GetProperty("sig").GetString(), sig);
        }
        // The awkward characters and spacing survived: no parse + serialize happened on the way.
        Assert.Contains("\"notes\":[\"Caf\u00e9 \\\"fix\\\" <b>+1</b>\",\"two\\nlines\"]", (await Get(h)).Payload);
        Assert.StartsWith("{ \"package\"", (await Get(h)).Payload);
        Assert.EndsWith("\" }", (await Get(h)).Payload);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("not-json")]
    [InlineData("empty-object")]
    [InlineData("no-sig")]
    [InlineData("no-version")]
    [InlineData("payload-not-json")]
    public async Task Missing_or_broken_file_is_404_without_details(string kind)
    {
        using var t = new TestDb();
        await using var h = await AndroidReleaseHost.StartAsync(t);
        switch (kind)
        {
            case "not-json": File.WriteAllText(h.ReleasePath, "{ this is not json"); break;
            case "empty-object": File.WriteAllText(h.ReleasePath, "{}"); break;
            case "no-sig": File.WriteAllText(h.ReleasePath, JsonSerializer.Serialize(new { stable = new { payload = Stable } })); break;
            case "no-version": h.WriteRelease("{\"channel\":\"stable\"}", StableSig); break;
            case "payload-not-json": h.WriteRelease("nope", StableSig); break;
        }
        var res = await h.Send(HttpMethod.Get, "/api/app/android/release");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_broken_pilot_entry_never_breaks_stable()
    {
        using var t = new TestDb();
        AddPilot(t, "P107");
        await using var h = await AndroidReleaseHost.StartAsync(t);
        h.WriteRelease(Stable, StableSig, "garbage", PilotSig);
        Assert.Equal((Stable, StableSig), await Get(h, AndroidReleaseHost.Token("P107")));
    }

    [Fact]
    public async Task The_old_latest_endpoint_is_unchanged()
    {
        using var t = new TestDb();
        await using var h = await AndroidReleaseHost.StartAsync(t);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(HttpMethod.Get, "/api/app/android/latest")).StatusCode);
        File.WriteAllText(Path.Combine(h.Dir, "latest.json"),
            """{"versionCode":4,"versionName":"2.1.0","sizeBytes":99,"url":"/download/ipop.apk","notes":["a"],"minSupported":2}""");
        var res = await h.Send(HttpMethod.Get, "/api/app/android/latest");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(4, doc.RootElement.GetProperty("versionCode").GetInt32());
        Assert.Equal("/download/ipop.apk", doc.RootElement.GetProperty("url").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("minSupported").GetInt32());
    }
}
