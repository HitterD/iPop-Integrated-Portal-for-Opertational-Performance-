using Bunit;
using IPop.Web.Components.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// On phones an open sheet hides the popup (notif-toast.css): its 8 s wait while nobody can see it.
public partial class NotificationChatPopupTests
{
    [Fact]
    public async Task Emergency_popup_hidden_under_a_sheet_waits_until_it_can_be_seen()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.emergency", "EMERGENCY in IT Operations", "Server down"));
        await h.Notifs.PendingChatPopup;
        Assert.True(h.Notifs.ActiveChatPopup?.IsEmergency);

        h.Notifs.SetChatPopupCovered(true);
        h.Time.Advance(TimeSpan.FromMinutes(5));
        await Task.Yield();
        Assert.NotEmpty(h.Notifs.ChatPopups);
        Assert.True(h.Notifs.ChatPopupRemainingMs >= 7900);

        h.Notifs.SetChatPopupCovered(false);
        h.Time.Advance(TimeSpan.FromSeconds(8.2));
        await Task.Yield();
        Assert.Empty(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task Hidden_popup_is_not_redrawn_by_its_timer()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        h.Notifs.ShowChatMessage(new IPop.Web.Services.IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId), false, false, false), "/mail");
        h.Notifs.SetChatPopupCovered(true);

        var ticks = 0;
        h.Notifs.ChatPopupTimerTick += () => ticks++;
        async Task RunTimer()
        {
            for (var i = 0; i < 20; i++)
            {
                h.Time.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Delay(5);
            }
        }

        await RunTimer();
        Assert.Equal(0, ticks);

        h.Notifs.SetChatPopupCovered(false);
        await RunTimer();
        Assert.True(ticks > 5, $"the visible card's countdown keeps drawing, got {ticks}");
    }

    [Fact]
    public async Task Popup_card_is_watched_for_being_hidden_and_pauses_while_it_is()
    {
        await using var h = await Harness.CreateAsync();
        h.Ctx.Services.AddSingleton(h.Auth);
        h.Ctx.Services.AddSingleton(h.Chat);
        h.Ctx.Services.AddSingleton(h.Notifs);
        h.Ctx.Services.AddSingleton(h.Toasts);
        var module = h.Ctx.JSInterop.SetupModule(ChatPopupStack.JsModulePath);
        module.Mode = JSRuntimeMode.Loose;
        var roomId = Guid.NewGuid();
        h.Notifs.ShowChatMessage(new IPop.Web.Services.IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId), false, false, false), "/mail");

        var cut = h.Ctx.Render<ChatPopupStack>();
        cut.WaitForAssertion(() => Assert.Single(module.Invocations["watchCovered"]));

        await cut.InvokeAsync(() => cut.Instance.OnPopupCovered(true));
        Assert.True(h.Notifs.IsChatPopupPaused);

        // The card goes away: nothing is covered any more, and the next card is watched again.
        await cut.InvokeAsync(() => h.Notifs.DismissChatPopup(roomId));
        cut.WaitForAssertion(() => Assert.False(h.Notifs.IsChatPopupPaused));
        var next = Guid.NewGuid();
        await cut.InvokeAsync(() => h.Notifs.ShowChatMessage(new IPop.Web.Services.IncomingChatMessage(MakeMsg(next), MakeRoom(next), false, false, false), "/mail"));
        cut.WaitForAssertion(() => Assert.Equal(2, module.Invocations["watchCovered"].Count));
    }
}
