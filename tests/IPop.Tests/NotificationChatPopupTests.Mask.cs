using IPop.Application.Notifications;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// Banners and chat cards hide passcodes and passwords as the lists do, in their data (smoke 665).
public partial class NotificationChatPopupTests
{
    private const string Secret = "Banner88q";

    private static string All(Harness h) => string.Join(" | ", h.Notifs.ChatPopups.SelectMany(p => p.Messages.Select(m => $"{p.RoomName} {m.SenderName} {m.Text}"))
        .Concat(h.Notifs.ActiveBanners.Select(b => $"{b.Item.Title} {b.Item.Body}")));

    [Theory]
    [InlineData("password: Banner88q")]
    [InlineData("Passcode rapat: Banner88q")]
    public async Task A_chat_message_card_hides_the_value(string text)
    {
        await using var h = await Harness.CreateAsync();
        await Say(h, MakeRoom(Guid.NewGuid(), "Rina", "dm"), Guid.NewGuid(), text);
        Assert.Contains("hidden", All(h));
        Assert.DoesNotContain(Secret, All(h));
    }

    [Fact]
    public async Task A_value_at_the_cut_of_a_long_message_leaves_no_part_behind()
    {
        await using var h = await Harness.CreateAsync();
        // The card keeps 140 characters: the value would be cut in half there.
        await Say(h, MakeRoom(Guid.NewGuid(), "Rina", "dm"), Guid.NewGuid(), new string('a', 122) + " password: Banner88q and more");
        Assert.DoesNotContain("Bann", All(h));
    }

    [Theory]
    [InlineData("password: Banner88q")]          // no sender: splitting at ": " first would have left the value alone
    [InlineData("Rina: password: Banner88q")]
    public async Task A_card_made_from_a_notification_hides_the_value(string body)
    {
        await using var h = await Harness.CreateAsync();
        h.Notifs.OnNotificationReceived(MakeChatDelivery(Guid.NewGuid(), "chat.emergency", "EMERGENCY in Finance", body));
        Assert.Contains("hidden", All(h));
        Assert.DoesNotContain(Secret, All(h));
    }

    [Fact]
    public async Task A_group_name_that_holds_a_password_is_hidden_on_its_card()
    {
        await using var h = await Harness.CreateAsync();
        await Say(h, MakeRoom(Guid.NewGuid(), "password: kucinghitam"), Guid.NewGuid(), "Hello");
        Assert.Single(h.Notifs.ChatPopups);
        Assert.DoesNotContain("kucinghitam", All(h));
    }

    [Theory]
    [InlineData("Rina", "BN access — password: Banner88q", "mail.new", "/mail?mailId=1")]
    [InlineData("Printer password: Banner88q", "Rina · Requester\nTicket sent to ICT.\n#1", "ticket.sent", "/tickets/1")]
    [InlineData("Line 3", "Rina · PIC · ICT\nNadia: “OTP 482913 for Banner88q”\n#1", "ticket.message_created", "/tickets/1")]
    public async Task A_banner_hides_the_value_in_its_title_and_text(string title, string body, string eventType, string url)
    {
        await using var h = await Harness.CreateAsync();
        h.Notifs.OnNotificationReceived(new NotificationDeliveryState(Guid.NewGuid(), MeUserId, "delivered", "signalr", 1, DateTime.UtcNow,
            null, null, title, body, eventType, "normal", url));
        var banner = h.Notifs.ActiveBanners.Single().Item;
        Assert.Contains("hidden", banner.Title + " " + banner.Body);
        Assert.DoesNotContain("482913", All(h));
        if (!body.Contains("OTP")) Assert.DoesNotContain(Secret, All(h));
    }

    [Fact]
    public async Task Ordinary_text_stays_as_it_is()
    {
        await using var h = await Harness.CreateAsync();
        await Say(h, MakeRoom(Guid.NewGuid(), "Rina", "dm"), Guid.NewGuid(), "Ticket TKT-48213 is due 24/12/2026, Rp 1.500.000");
        Assert.Contains("Ticket TKT-48213 is due 24/12/2026, Rp 1.500.000", All(h));
    }
}
