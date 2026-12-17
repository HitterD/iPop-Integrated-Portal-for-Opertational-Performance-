using IPop.Web.Services;
using Xunit;
using WebMail = IPop.Web.Services;

namespace IPop.Tests;

/// The Mail client compares and addresses people by user id, so it keeps working when the server stops sending NIKs
/// to normal users (every Nik below is "", as the redacted API sends it).
public sealed class MailUserIdClientTests
{
    private static readonly Guid Me = Guid.NewGuid(), Sender = Guid.NewGuid(), A = Guid.NewGuid(), B = Guid.NewGuid();

    private static WebMail.MailRecipient R(Guid id, string name, string type) => new(id, name, "", "", type);

    private static MailDetail Mail(Guid sender, params WebMail.MailRecipient[] r) => new(
        Guid.NewGuid(), sender, "Sally", "", "Budget", "<p>x</p>", true, null,
        DateTime.UtcNow, null, null, 0, false, true, "inbox", null, null, r, [], []);

    [Fact]
    public void Reply_and_reply_all_work_with_blank_niks()
    {
        var d = Mail(Sender, R(Me, "Me", "to"), R(A, "Ann", "to"), R(B, "Bob", "cc"), R(Me, "Me", "cc"));

        var one = MailAddressing.ForReply(d, Me, all: false);
        Assert.Equal([Sender], one.To.Select(r => r.UserId!.Value));
        Assert.Empty(one.Cc);

        var all = MailAddressing.ForReply(d, Me, all: true);
        Assert.Equal([Sender], all.To.Select(r => r.UserId!.Value));
        Assert.Equal([A, B], all.Cc.Select(r => r.UserId!.Value));   // never me, once each

        var req = MailAddressing.QuickReply(d, "ok", Me, all: true);
        Assert.Equal([Sender.ToString()], req.To);
        Assert.Equal([A.ToString(), B.ToString()], req.Cc);
    }

    [Fact]
    public void Replying_to_my_own_mail_goes_to_its_recipients_and_never_to_me()
    {
        var d = Mail(Me, R(A, "Ann", "to"), R(B, "Bob", "cc"), R(Me, "Me", "from"));
        var all = MailAddressing.ForReply(d, Me, all: true);
        Assert.Equal([A], all.To.Select(r => r.UserId!.Value));
        Assert.Equal([B], all.Cc.Select(r => r.UserId!.Value));
        Assert.False(MailSeen.Applies(d with { Folder = "inbox" }, Me));   // my own mail never records a receipt
        Assert.True(MailSeen.Applies(d with { Folder = "inbox" }, A));
    }

    [Fact]
    public void The_recipient_line_says_you_by_user_id_even_without_a_nik()
    {
        var d = Mail(Sender, R(Me, "Me", "to"), R(A, "Ann", "to"));
        var line = MailRecipientLine.ThreadTo(d, Me);
        Assert.Equal("you, Ann", line.Names);
        Assert.Equal("you, Me", MailRecipientLine.ThreadTo(d, A).Names);                   // for Ann it is Ann who is "you"
    }

    [Fact]
    public void A_picked_row_is_addressed_by_user_id_and_matches_the_same_person_either_way()
    {
        var byId = new MemberSearchRow("", "Ann", null, null, A);
        Assert.Equal(A.ToString(), byId.Key);
        Assert.True(byId.Is(new MemberSearchRow("1001", "Ann", null, null, A)));       // same user id, NIK shown or not
        Assert.False(byId.Is(new MemberSearchRow("", "Bob", null, null, B)));
        var legacy = new MemberSearchRow("1001", "Ann", null, null);
        Assert.Equal("1001", legacy.Key);                                              // no user id known: the NIK stays the key
        Assert.True(legacy.Is(new MemberSearchRow("1001", "Ann", null, null)));
        Assert.False(byId.Is(new MemberSearchRow("", "Someone", null, null)));         // a blank NIK never matches another blank NIK
    }

    [Fact]
    public void A_row_keyed_by_id_in_Nik_is_the_same_person_as_the_row_with_the_user_id()
    {
        var id = Guid.NewGuid();
        var viaNik = new MemberSearchRow(id.ToString(), "Ann", null, null);              // a link key / a row built for the composer
        var withId = new MemberSearchRow("", "Ann", null, null, id);                    // a normal user's lookup row (no NIK)
        Assert.True(MailRecipientKey.Same(viaNik, withId));
        Assert.True(MailRecipientKey.Same(withId, viaNik));
        Assert.Equal(MailRecipientKey.Identity(viaNik), MailRecipientKey.Identity(withId));
        Assert.Equal(id.ToString(), MailRecipientKey.ToRequest(viaNik));
        Assert.False(MailRecipientKey.Same(viaNik, new MemberSearchRow("", "Bob", null, null, Guid.NewGuid())));
        // Two normal users' rows with no NIK at all are told apart by id, never merged because both NIKs are empty.
        Assert.False(new MemberSearchRow("", "Ann", null, null, Guid.NewGuid()).Is(new MemberSearchRow("", "Ann", null, null, Guid.NewGuid())));
    }
}
