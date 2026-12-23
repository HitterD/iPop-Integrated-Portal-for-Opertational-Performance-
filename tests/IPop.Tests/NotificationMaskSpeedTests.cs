using IPop.Application.Notifications;
using IPop.Web.Pages;
using Xunit;

namespace IPop.Tests;

/// The list masks every row it shows, in the browser: text that cannot hold a passcode skips the patterns, and a row is
/// worked out once. The skip must not let a single value through.
public class NotificationMaskSpeedTests
{
    [Theory]
    [InlineData("passcode")]
    [InlineData("Password")]
    [InlineData("PASSWD")]
    [InlineData("pwd")]
    [InlineData("kata sandi")]
    [InlineData("Sandi")]
    [InlineData("kode otp")]
    [InlineData("Kode PIN")]
    [InlineData("kode akses")]
    [InlineData("access code")]
    [InlineData("security code")]
    [InlineData("verification code")]
    [InlineData("one-time code")]
    [InlineData("OTP")]
    [InlineData("PIN")]
    [InlineData("pass")]
    [InlineData("\u212Aode otp")]   // the Kelvin sign reads as k for the patterns, so it must for the skip too
    public void Every_name_a_value_can_have_is_still_hidden(string name)
    {
        var text = $"Line 3. {name}: 482913 for the room.";
        Assert.DoesNotContain("482913", PasscodeMask.Body(text));
        Assert.DoesNotContain("482913", PasscodeMask.Title(text));
    }

    [Fact]
    public void A_value_in_an_address_and_a_meeting_link_are_still_hidden()
    {
        Assert.DoesNotContain("s3cr3t", PasscodeMask.Body("Join https://zoom.example/j/1?pwd=s3cr3t now"));
        Assert.DoesNotContain("482913", PasscodeMask.Body("Join https://ipop.example/calls/j/abc#p=482913 now"));
    }

    [Fact]
    public void Text_without_such_a_word_is_returned_as_it_is()
    {
        const string text = "Boiler 2 pressure alarm, line stopped at 10:24. Ticket #231226-ICT-0107, room 482913.";
        Assert.Same(text, PasscodeMask.Body(text));
        Assert.Same(text, PasscodeMask.Title(text));
        Assert.Equal("", PasscodeMask.Body(null));
    }

    [Fact]
    public void A_row_is_worked_out_once_and_again_when_it_changes()
    {
        var row = Notifications.ToItem(new("chat:1", "chat", DateTime.UtcNow, 1, 1, false, [], null, false, null,
            new(Guid.NewGuid(), "chat", "Yoga", "Meeting passcode: 482913", DateTime.UtcNow, false, "/chat/1", null, "Yoga", "chat.message", "dm")));
        var first = Notifications.RowShown(row);
        Assert.DoesNotContain("482913", first.Text);
        Assert.Same(first, Notifications.RowShown(row));
        Assert.Equal("Meeting at ten", Notifications.RowShown(row with { Body = "Meeting at ten" }).Text);
    }
}
