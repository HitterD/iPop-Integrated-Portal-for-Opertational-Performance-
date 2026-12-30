using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.MeetingRooms;
using IPop.Application.Notifier;
using IPop.Core.Entities;
using IPop.Web.Services;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IPop.Tests;

/// One PC, one ringtone: the Notifier's while it says it is sounding, else the tab's. Any doubt = the tab sounds.
public sealed class MeetingRingSoundTests
{
    private static readonly Guid Ring = Guid.NewGuid(), Here = Guid.NewGuid(), OtherPc = Guid.NewGuid();

    private sealed class Kit
    {
        public FakeTimeProvider Clock { get; } = new();
        public TaskCompletionSource<IReadOnlyCollection<Guid>> Answer { get; } = new();
        public List<string> Did { get; } = [];
        public MeetingRingSound Sound { get; }
        public bool Sounds => Did.LastOrDefault() == "play";
        public Kit(params Guid[]? here) : this(null, here) { }
        public Kit(Func<FakeTimeProvider, TimeProvider>? wrap, Guid[]? here)
        {
            if (here is not null) Answer.SetResult(here);
            Sound = new(() => Answer.Task, () => { Did.Add("play"); return Task.CompletedTask; }, () => { Did.Add("stop"); return Task.CompletedTask; }, wrap?.Invoke(Clock) ?? Clock);
            Sound.Start(Ring);
        }
        public void After(double seconds) => Clock.Advance(TimeSpan.FromSeconds(seconds));
        public void Says(bool sounding, string? reason = null, Guid? device = null, Guid? ring = null) => Sound.Heard(new(ring ?? Ring, device ?? Here, sounding, reason));
    }

    [Fact]
    public void No_Notifier_on_this_PC_sounds_at_once()
    {
        var k = new Kit([]);
        Assert.Equal(["play"], k.Did);
    }

    [Fact]
    public void A_silent_Notifier_or_no_answer_sounds_after_the_wait()
    {
        foreach (var k in new[] { new Kit(Here), new Kit(null) })
        {
            k.After(1.4);
            Assert.Empty(k.Did);
            k.After(0.2);
            Assert.True(k.Sounds);
        }
    }

    [Fact]
    public void A_question_that_fails_sounds()
    {
        var k = new Kit(null);
        k.Answer.SetException(new HttpRequestException("offline"));
        Assert.True(SpinWait.SpinUntil(() => k.Sounds, 2000));
    }

    [Fact]
    public void Silent_while_the_Notifier_keeps_saying_it_and_sounding_soon_after_it_stops_saying_it()
    {
        var k = new Kit(Here);
        for (var i = 0; i < 5; i++) { k.Says(true); k.After(2); }
        Assert.Empty(k.Did);
        k.After(2.9);
        Assert.Empty(k.Did);
        k.After(0.2);      // 5 s after the last word: crashed, or the network went
        Assert.Equal(["play"], k.Did);
    }

    [Fact]
    public void A_late_word_stops_the_tab_and_a_late_answer_about_this_PC_still_counts()
    {
        var late = new Kit(Here);
        late.After(2);
        late.Says(true);
        Assert.Equal(["play", "stop"], late.Did);

        var unknown = new Kit(null);
        unknown.Says(true);
        unknown.After(1.6);
        Assert.Equal(["play"], unknown.Did);
        unknown.Answer.SetResult([Here]);
        Assert.True(SpinWait.SpinUntil(() => !unknown.Sounds, 2000));
    }

    /// The PC's clock can be set back (time sync) and a timer can fire early; both once left the tab silent until the ring was over.
    private sealed class OddClock(FakeTimeProvider real, TimeSpan early) : TimeProvider
    {
        public TimeSpan Back { get; set; }
        public override DateTimeOffset GetUtcNow() => real.GetUtcNow() - Back;
        public override long GetTimestamp() => real.GetTimestamp();
        public override long TimestampFrequency => real.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period) =>
            real.CreateTimer(callback, state, due > early * 2 ? due - early : due, period);
    }

    [Theory]
    [InlineData(0.05, 0)]
    [InlineData(3600, 0)]
    [InlineData(0, 0.15)]
    public void A_clock_set_back_or_an_early_timer_never_leaves_it_silent(double back, double early)
    {
        OddClock? odd = null;
        var k = new Kit(real => odd = new OddClock(real, TimeSpan.FromSeconds(early)), [Here]);
        void Steps(int tenths) { for (var i = 0; i < tenths; i++) k.After(0.1); }
        odd!.Back = TimeSpan.FromSeconds(back);
        Steps(17);
        Assert.Equal(["play"], k.Did);                     // no word from the Notifier
        k.Says(true);
        odd.Back *= 2;
        Steps(48);
        Assert.Equal(["play", "stop"], k.Did);
        Steps(4);
        Assert.Equal(["play", "stop", "play"], k.Did);     // its last word ran out
    }

    [Theory]
    [InlineData("other pc")]
    [InlineData("other ring")]
    public void Another_PC_or_another_ring_does_not_silence_this_one(string which)
    {
        var k = new Kit(Here);
        if (which == "other pc") k.Says(true, device: OtherPc); else k.Says(true, ring: Guid.NewGuid());
        k.After(1.6);
        Assert.True(k.Sounds);
    }

    [Fact]
    public void Closed_with_X_stays_silent_for_that_ring_and_the_next_ring_sounds()
    {
        var k = new Kit(Here);
        k.Says(true);
        k.Says(false, "dismissed");
        k.After(25);
        Assert.Empty(k.Did);
        k.Sound.Start(Guid.NewGuid());
        k.After(1.6);
        Assert.Equal(["play"], k.Did);
    }

    [Fact]
    public void A_sound_that_fails_there_sounds_here_and_an_answered_card_gives_no_blip()
    {
        var failed = new Kit(Here);
        failed.After(1);
        failed.Says(true);
        failed.After(1);
        failed.Says(false, "failed");
        Assert.True(failed.Sounds);

        var answered = new Kit(Here);
        answered.Says(true);
        answered.After(3);
        answered.Says(false, "ended");
        answered.After(0.5);
        answered.Sound.End();
        answered.After(10);
        Assert.Empty(answered.Did);

        var over = new Kit(Here);
        over.Says(true);
        over.After(3);
        over.Says(false, "ended");
        over.After(1.1);
        Assert.True(over.Sounds);
    }

    // ── which PC ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Edge · Windows", "192.168.1.5", 0)]
    [InlineData("Edge · Windows", "10.0.0.7", null)]       // the PC's own, but its Notifier is seen from elsewhere
    [InlineData("Edge · Windows", "192.168.127.1", null)]  // a gateway: the server sees it, no PC has it
    [InlineData("Chrome · Android", "192.168.1.5", null)]
    [InlineData("Edge · Windows", "192.168.1.99", null)]
    [InlineData("Edge · Windows", "203.0.113.9", null)]    // public: several PCs can share it
    [InlineData("Edge · Windows", null, null)]
    [InlineData("Edge · Windows", "172.32.0.1", null)]
    public void Only_a_certain_PC_counts(string label, string? ip, int? pc) => Assert.Equal(pc,
        NotifierPresence.CertainPc(label, ip, [new("192.168.1.5", "172.20.0.1,192.168.1.5"), new("203.0.113.9", "10.0.0.7"), new("192.168.127.1", "192.168.0.20"), new(null, null)]));

    [Fact]
    public void Two_PCs_that_fit_are_a_doubt() =>
        Assert.Null(NotifierPresence.CertainPc("Edge · Windows", "192.168.1.5", [new("192.168.1.5", "192.168.1.5"), new("192.168.1.5", "192.168.1.5")]));

    [Theory]
    [InlineData("1.10.3", "192.168.1.5", true)]
    [InlineData("1.11.0", "192.168.1.5", true)]
    [InlineData("1.10.2", "192.168.1.5", false)]
    [InlineData(null, "192.168.1.5", false)]
    [InlineData("1.10.3", "192.168.1.6", false)]
    [InlineData("1.10.3", null, false)]                    // only our own proxy's address
    public async Task Me_names_the_ringing_Notifier_of_this_PC(string? version, string? from, bool named)
    {
        using var t = new TestDb();
        await using var h = await RemoteAuthHost.StartAsync(t);
        var me = t.AddUser("N1");
        var pc = new NotifierDevice { Id = Guid.NewGuid(), UserId = me.Id, DeviceKey = "pc-12345678", MachineName = "PC", AppVersion = version, RemoteIp = "192.168.1.5",
            LocalIps = "192.168.1.5", FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow };
        t.Db.NotifierDevices.Add(pc);
        t.Db.SaveChanges();
        var (ids, body) = await RingDevices(h, me, from);
        Assert.Equal(named ? [pc.Id] : [], ids);
        Assert.DoesNotContain(pc.DeviceKey, body);
    }

    [Theory]
    [InlineData("nobody", true)]
    [InlineData("my own browser and sign-in", true)]
    [InlineData("my reinstalled Notifier", true)]
    [InlineData("someone's sign-in long ago", true)]
    [InlineData("someone's sign-in", false)]
    [InlineData("someone's browser", false)]
    [InlineData("someone's Notifier, now off", false)]
    [InlineData("my other PC, now off", false)]
    public async Task A_shared_address_names_no_Notifier(string alsoThere, bool named)
    {
        using var t = new TestDb();
        await using var h = await RemoteAuthHost.StartAsync(t);
        var (me, other) = (t.AddUser("N1"), t.AddUser("N2"));
        var now = DateTime.UtcNow;
        NotifierDevice Pc(User who, string machine, DateTime seen) => new() { Id = Guid.NewGuid(), UserId = who.Id, DeviceKey = "pc-" + Guid.NewGuid().ToString("N"),
            MachineName = machine, AppVersion = "1.10.3", RemoteIp = "192.168.1.5", LocalIps = "192.168.1.5", FirstSeenAt = seen, LastSeenAt = seen };
        AuthSession SignIn(User who, DateTime at) => new() { Id = Guid.NewGuid(), UserId = who.Id, RefreshTokenHash = Guid.NewGuid().ToString(),
            IpAddress = "192.168.1.5", CreatedAt = at, ExpiresAt = at.AddDays(90) };
        PushSubscription Browser(User who) => new() { Id = Guid.NewGuid(), UserId = who.Id, Endpoint = "https://push.test/" + Guid.NewGuid(),
            P256dh = "k", Auth = "a", ClientIp = "192.168.1.5", CreatedAt = now, LastSeenAt = now };
        var mine = Pc(me, "PC", now);
        t.Db.NotifierDevices.Add(mine);
        var hourAgo = now.AddHours(-1);
        switch (alsoThere)
        {
            case "my own browser and sign-in": t.Db.AddRange(Browser(me), SignIn(me, now)); break;
            case "my reinstalled Notifier": t.Db.Add(Pc(me, "PC", hourAgo)); break;
            case "someone's sign-in long ago": t.Db.Add(SignIn(other, now.AddDays(-8))); break;
            case "someone's sign-in": t.Db.Add(SignIn(other, hourAgo)); break;
            case "someone's browser": t.Db.Add(Browser(other)); break;
            case "someone's Notifier, now off": t.Db.Add(Pc(other, "PC", hourAgo)); break;
            case "my other PC, now off": t.Db.Add(Pc(me, "LAPTOP", hourAgo)); break;
        }
        t.Db.SaveChanges();

        var (ids, _) = await RingDevices(h, me, "192.168.1.5");
        Assert.Equal(named ? [mine.Id] : [], ids);
    }

    [Fact]
    public async Task Behind_a_gateway_the_one_Notifier_online_is_not_named()
    {
        using var t = new TestDb();
        await using var h = await RemoteAuthHost.StartAsync(t);
        var me = t.AddUser("N1");
        t.Db.NotifierDevices.Add(new NotifierDevice { Id = Guid.NewGuid(), UserId = me.Id, DeviceKey = "pc-12345678", MachineName = "PC", AppVersion = "1.10.3",
            RemoteIp = "192.168.127.1", LocalIps = "192.168.0.20", FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        t.Db.SaveChanges();

        var (ids, _) = await RingDevices(h, me, "192.168.127.1");
        Assert.Empty(ids);
    }

    private static async Task<(List<Guid> Ids, string Body)> RingDevices(RemoteAuthHost h, User me, string? from)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/notifier/me");
        req.Headers.Add("X-Test-Nik", me.Nik);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/151.0.0.0 Safari/537.36");
        if (from is not null) req.Headers.Add("X-Forwarded-For", from);
        using var res = await h.Client.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        return (JsonDocument.Parse(body).RootElement.GetProperty("thisPcRingDevices").EnumerateArray().Select(x => x.GetGuid()).ToList(), body);
    }
}

public sealed partial class MeetingInviteRingTests
{
    [Fact]
    public async Task The_Notifiers_word_reaches_only_my_own_tabs_and_only_for_my_live_ring_from_my_PC()
    {
        await using var h = await Host.StartAsync();
        var m = h.Book(-5);
        await h.OkAsync(h.Org, $"meetings/{m.Id}/invite", new { userIds = new[] { h.Andi.Id, h.Budi.Id } });
        var pc = Guid.NewGuid();
        Guid ring, andis;
        h.Edit(db => db.NotifierDevices.Add(new NotifierDevice { Id = pc, UserId = h.Budi.Id, DeviceKey = "pc-secretkey", MachineName = "PC", FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow }));
        using (var db = h.T.Verify()) (ring, andis) = (db.MeetingRings.Single(r => r.UserId == h.Budi.Id).Id, db.MeetingRings.Single(r => r.UserId == h.Andi.Id).Id);
        Task<string> Say(User who, Guid id, object body) => h.SendAsync(who, $"rings/{id}/sounding", body);

        Assert.StartsWith("204", await Say(h.Budi, ring, new { deviceKey = "pc-secretkey", sounding = true }));
        Assert.StartsWith("204", await Say(h.Budi, ring, new { deviceKey = "pc-secretkey", sounding = false, reason = "dismissed" }));
        Assert.StartsWith("204", await Say(h.Budi, ring, new { deviceKey = "pc-secretkey", sounding = false, reason = "<b>x</b>" }));
        var sent = h.Hub.Sent.Where(s => s.Method == MeetingRingEvents.Sounding).ToList();
        Assert.All(sent, s => Assert.Equal($"user:{h.Budi.Id}", s.Group));
        Assert.All(sent, s => Assert.DoesNotContain("secretkey", s.Json));
        Assert.All(sent, s => Assert.Contains(pc.ToString(), s.Json));
        Assert.Contains("dismissed", sent[1].Json);
        Assert.Contains("ended", sent[2].Json);

        Assert.StartsWith("404", await Say(h.Budi, andis, new { deviceKey = "pc-secretkey", sounding = true }));   // someone else's ring
        Assert.StartsWith("404", await Say(h.Andi, andis, new { deviceKey = "pc-secretkey", sounding = true }));   // someone else's PC
        Assert.StartsWith("400", await Say(h.Budi, ring, new { sounding = true }));
        Assert.StartsWith("204", await h.SendAsync(h.Budi, $"meetings/{m.Id}/ring/answer", new { action = "decline" }));
        Assert.StartsWith("404", await Say(h.Budi, ring, new { deviceKey = "pc-secretkey", sounding = true }));    // over
        Assert.Equal(3, h.Hub.Sent.Count(s => s.Method == MeetingRingEvents.Sounding));
    }
}
