using System.Text.RegularExpressions;
using IPop.Api.Endpoints;
using IPop.Api.MeetingRooms;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static IPop.Api.Endpoints.CalendarEndpoints;
using static IPop.Tests.MeetingRoomServiceTests;

namespace IPop.Tests;

/// Meeting rooms 10, PR B: the invitation text and link, who may have it, the booker's time zone and the ICS feed.
public class MeetingInvitationTests
{
    private const string Base = "https://ipop.santos.co.id/";

    private static MeetingInvitationDto Sample(int offset = 420, string title = "Weekly ops sync", DateTime? end = null) =>
        new(Guid.NewGuid(), "482193706", "083920", title, "kalosi", "Kalosi", new DateTime(2026, 12, 22, 3, 0, 0, DateTimeKind.Utc),
            end ?? new DateTime(2026, 12, 22, 4, 0, 0, DateTimeKind.Utc), Guid.NewGuid(), "Rina Kusuma", offset);

    // ---------------------------------------------------------------- text

    [Fact]
    public void Full_text_has_the_link_the_ID_the_passcode_the_zone_and_the_network_note() =>
        Assert.Equal("""
            Rina Kusuma invited you to a meeting on iPop.

            Topic: Weekly ops sync
            Time: Tue 22 Dec 2026, 10:00–11:00 (WIB)
            Room: Kalosi

            Join from this link:
            https://ipop.santos.co.id/calls/j/482193706#p=083920

            Or in iPop: Calls & Meetings > Join a meeting
            Meeting ID: 482 193 706
            Passcode: 083 920

            You can join from 10 minutes before the start.
            Requires office network or VPN. An iPop account is needed.
            """.ReplaceLineEndings("\n"), MeetingInvitationText.Full(Sample(), Base));

    [Theory]
    [InlineData(420, "10:00–11:00", "WIB")]
    [InlineData(480, "11:00–12:00", "WITA")]
    [InlineData(540, "12:00–13:00", "WIT")]
    [InlineData(330, "08:30–09:30", "UTC+5:30")]
    [InlineData(-300, "22:00–23:00", "UTC-5")]
    public void Times_are_the_bookers_clock(int offset, string time, string zone) =>
        Assert.Contains($"{time} ({zone})", MeetingInvitationText.Full(Sample(offset), Base));

    [Fact]
    public void An_end_on_another_day_carries_its_date() =>
        Assert.Contains("Tue 22 Dec 2026, 10:00–Wed 23 Dec 2026, 01:00 (WIB)",
            MeetingInvitationText.Full(Sample(end: new DateTime(2026, 12, 22, 18, 0, 0, DateTimeKind.Utc)), Base));

    [Fact]
    public void WhatsApp_opens_the_app_with_the_whole_text_and_never_a_web_address()
    {
        var m = Sample();
        var uri = MeetingInvitationText.WhatsAppUri(m, Base);
        Assert.StartsWith("whatsapp://send?text=", uri);
        Assert.DoesNotContain("http", uri[..20]);
        Assert.Equal(MeetingInvitationText.WhatsApp(m, Base), Uri.UnescapeDataString(uri["whatsapp://send?text=".Length..]));
        var text = MeetingInvitationText.WhatsApp(m, Base);
        foreach (var part in new[] { "*Weekly ops sync*", "10:00–11:00 WIB", "#p=083920", "482 193 706", "083 920", "Requires office network or VPN." })
            Assert.Contains(part, text);
    }

    [Fact]
    public void The_passcode_is_in_the_fragment_never_in_a_path_or_query()
    {
        var link = new Uri(MeetingInvitationText.Link(Sample(), Base));
        Assert.Equal("/calls/j/482193706", link.PathAndQuery);
        Assert.Equal("#p=083920", link.Fragment);
        Assert.Equal("https://ipop.santos.co.id/calls/j/482193706", MeetingInvitationText.LinkWithoutPasscode("482193706", Base));
    }

    [Fact]
    public void Mail_body_is_encoded_and_keeps_a_clickable_link()
    {
        var html = MeetingInvitationText.Html(Sample(title: "<img src=x onerror=alert(1)>\r\nPasscode: 000 000"), Base);
        Assert.DoesNotContain("<img", html);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt; Passcode: 000 000</p>", html);   // one line: a title cannot fake a line
        Assert.Contains("<a href=\"https://ipop.santos.co.id/calls/j/482193706#p=083920\">", html);
        Assert.Equal("Invitation: Weekly ops sync, Tue 22 Dec 10:00", MeetingInvitationText.Subject(Sample()));
    }

    // ---------------------------------------------------------------- who may have it

    private static MeetingLinkService Links(TestDb t)
    {
        var lk = new FakeRoomAdmin();
        var limiter = new RoomPasswordLimiter();
        var occupancy = new RoomOccupancyTracker(DateTime.MinValue, TimeSpan.MaxValue);
        return new(t.Db, new MeetingRoomService(t.Db, lk, new FakeTokens(), new DbSettings(t.Db), limiter, new RoomMeetingCreator(t.Db), occupancy), lk, limiter, occupancy);
    }

    private static Meeting Book(TestDb t, Guid organizer, string? zone = null, string location = "SJA Hall · Kalosi", params (Guid Id, string Rsvp)[] people)
    {
        using var db = t.Verify();
        var start = DateTime.UtcNow.Date.AddDays(3).AddHours(3);
        var m = new Meeting
        {
            Id = Guid.NewGuid(), Title = "Weekly ops sync", StartAt = start, EndAt = start.AddHours(1), Location = location, Kind = MeetingKind.Room,
            OrganizerId = organizer, Status = MeetingStatus.Active, CreatedAt = DateTime.UtcNow, TimeZone = zone,
        };
        MeetingEndpoints.SyncRoomPassword(m);
        foreach (var (id, rsvp) in people) m.Attendees.Add(new MeetingAttendee { Id = Guid.NewGuid(), UserId = id, RsvpStatus = rsvp });
        db.Meetings.Add(m);
        db.SaveChanges();
        return m;
    }

    [Fact]
    public async Task Organizer_and_invitees_get_it_nobody_else()
    {
        using var t = new TestDb();
        var (org, going, pending, no, other) = (t.AddUser("O1"), t.AddUser("A1"), t.AddUser("A2"), t.AddUser("A3"), t.AddUser("X1"));
        var m = Book(t, org.Id, people: [(going.Id, "accept"), (pending.Id, "pending"), (no.Id, "decline")]);
        var links = Links(t);

        foreach (var who in new[] { org.Id, going.Id, pending.Id })
        {
            var inv = await links.InvitationAsync(who, m.Id, default);
            Assert.NotNull(inv);
            Assert.Equal((m.MeetingCode, m.RoomPassword, "Kalosi", org.Id), (inv.MeetingCode, inv.Passcode, inv.RoomName, inv.OrganizerId));
        }
        Assert.Null(await links.InvitationAsync(no.Id, m.Id, default));
        Assert.Null(await links.InvitationAsync(other.Id, m.Id, default));
        Assert.Null(await links.InvitationAsync(org.Id, Guid.NewGuid(), default));
        // No NIK anywhere in it.
        Assert.DoesNotContain(typeof(MeetingInvitationDto).GetProperties(), p => p.Name.Contains("Nik", StringComparison.OrdinalIgnoreCase));

        await t.Db.Meetings.Where(x => x.Id == m.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, MeetingStatus.Cancelled));
        Assert.Null(await links.InvitationAsync(org.Id, m.Id, default));
        var elsewhere = Book(t, org.Id, location: "Lobby");
        Assert.Null(await links.InvitationAsync(org.Id, elsewhere.Id, default));
    }

    [Theory]
    [InlineData("Asia/Makassar", null, 480)]
    [InlineData(null, "Asia/Jayapura", 540)]
    [InlineData("Asia/Makassar", "Asia/Jayapura", 480)]
    [InlineData(null, null, 420)]
    public async Task Zone_is_the_booking_then_the_organizer_then_the_office(string? booking, string? saved, int offset)
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var guest = t.AddUser("A1");
        await t.Db.Users.Where(u => u.Id == org.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.TimeZoneId, saved));
        await t.Db.Users.Where(u => u.Id == guest.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.TimeZoneId, "Tokyo Standard Time"));
        var m = Book(t, org.Id, booking, people: [(guest.Id, "accept")]);
        Assert.Equal(offset, (await Links(t).InvitationAsync(guest.Id, m.Id, default))!.UtcOffsetMinutes);
    }

    // ---------------------------------------------------------------- time zone on save

    [Theory]
    [InlineData("Asia/Makassar", "Asia/Makassar")]
    [InlineData("Mars/Phobos", null)]
    [InlineData("../../etc/passwd", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Unknown_zones_are_ignored(string? sent, string? kept) => Assert.Equal(kept, RoomBookingRules.KnownZone(sent));

    [Fact]
    public void A_too_long_zone_is_ignored() => Assert.Null(RoomBookingRules.KnownZone(new string('A', 65)));

    [Fact]
    public async Task Saving_keeps_the_zone_and_never_moves_the_times()
    {
        using var t = new TestDb(); var org = t.AddUser("O1");
        var start = DateTime.UtcNow.Date.AddDays(3).AddHours(3);
        var req = new SaveEventRequest("Review", start, start.AddHours(1), Location: "SJA Hall · Kalosi", Kind: MeetingKind.Room);
        var (r, ev, _) = await CreateEventAsync(t.Db, org.Id, req with { TimeZone = "Asia/Makassar" }, default);
        Assert.Equal(SaveResult.Ok, r);
        async Task<Meeting> Row() => await t.Verify().Meetings.SingleAsync(m => m.Id == ev!.MeetingId);
        Assert.Equal(("Asia/Makassar", start), ((await Row()).TimeZone, (await Row()).StartAt));

        // An update without a zone, or with an unknown one, keeps it; a delegate's zone is not the organizer's.
        await UpdateEventAsync(t.Verify(), ev!.Id, org.Id, req, default);
        await UpdateEventAsync(t.Verify(), ev.Id, org.Id, req with { TimeZone = "Nope/Zone" }, default);
        await UpdateEventAsync(t.Verify(), ev.Id, org.Id, req with { TimeZone = "Asia/Jayapura" }, default, actedBy: t.AddUser("D1").Id);
        Assert.Equal(("Asia/Makassar", start), ((await Row()).TimeZone, (await Row()).StartAt));
        await UpdateEventAsync(t.Verify(), ev.Id, org.Id, req with { TimeZone = "Asia/Jayapura" }, default);
        Assert.Equal(("Asia/Jayapura", start), ((await Row()).TimeZone, (await Row()).StartAt));
    }

    [Fact]
    public async Task A_series_has_the_same_dates_whatever_zone_is_sent()
    {
        var start = DateTime.UtcNow.Date.AddDays(3).AddHours(1);
        async Task<List<(DateTime, DateTime)>> Dates(string? zone)
        {
            using var t = new TestDb(); var org = t.AddUser("O1");
            var (r, _, _) = await CalendarEndpoints.CreateSeriesAsync(t.Db, org.Id, new SaveEventRequest("Sync", start, start.AddHours(1),
                Location: "SJA Hall · Kalosi", Kind: MeetingKind.Room, Recurrence: "D;C:4", TimeZone: zone), default);
            Assert.Equal(SaveResult.Ok, r);
            return (await t.Verify().Meetings.OrderBy(m => m.StartAt).Select(m => new { m.StartAt, m.EndAt }).ToListAsync()).Select(m => (m.StartAt, m.EndAt)).ToList();
        }
        var plain = await Dates(null);
        Assert.Equal(4, plain.Count);
        Assert.Equal(plain, await Dates("Asia/Jayapura"));
    }

    // ---------------------------------------------------------------- ICS feed (calendars outside iPop)

    [Fact]
    public async Task Ics_feed_has_the_ID_and_a_link_without_the_passcode_only_with_details()
    {
        using var t = new TestDb(); var org = t.AddUser("O1");
        var open = Book(t, org.Id);
        var hidden = Book(t, org.Id, location: "SJA Hall · Toraja");
        await t.Db.Meetings.Where(m => m.Id == hidden.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Visibility, CalendarVisibility.Private));
        // Digits that cannot appear by chance in a date or an id of this feed.
        await t.Db.Meetings.Where(m => m.Id == open.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.RoomPassword, "987789").SetProperty(m => m.RoomPasswordPrevious, "876678"));
        var (raw, _) = await CalendarIcsEndpoints.CreateAsync(t.Db, org.Id, default);
        async Task<string> Feed() => Regex.Replace((await CalendarIcsEndpoints.RenderAsync(t.Verify(), raw, "ipop.santos.co.id", DateTime.UtcNow, default,
            "https://ipop.santos.co.id"))!, "\r\n ", "");

        var busy = await Feed();
        Assert.Contains("SUMMARY:Busy", busy);
        Assert.DoesNotContain("calls/j", busy);
        Assert.DoesNotContain(open.MeetingCode!, busy);
        Assert.DoesNotContain(MeetingCodes.Format(open.MeetingCode!), busy);

        await t.Db.CalendarIcsFeeds.ExecuteUpdateAsync(s => s.SetProperty(f => f.IncludeDetails, true));
        var details = await Feed();
        Assert.Contains($"URL:https://ipop.santos.co.id/calls/j/{open.MeetingCode}\r\n", details);
        Assert.Contains($"DESCRIPTION:Meeting ID: {MeetingCodes.Format(open.MeetingCode!)}\\nJoin: https://ipop.santos.co.id/calls/j/{open.MeetingCode}\\nRequires office network or VPN.", details);
        Assert.DoesNotContain(hidden.MeetingCode!, details);
        foreach (var secret in new[] { "987789", "987 789", "876678", "#p=", "?p=", "pwd=" })
        {
            Assert.DoesNotContain(secret, details);
            Assert.DoesNotContain(secret, busy);
        }
    }
}
