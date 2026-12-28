using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.Chat;
using IPop.Application.Notifications;
using IPop.Web.Components.Notifications;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IPop.Tests;

public partial class NotificationChatPopupTests
{
    private static readonly Guid MeUserId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private const string MeNik = "U1";

    private sealed class FakeApiHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _probeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool ThisPcOnline { get; set; }
        public bool GateProbe { get; set; }
        public bool FailWrites { get; set; }
        public bool? MuteApplied { get; set; }
        public List<(string Method, string Path, string Body)> Requests { get; } = [];
        public Dictionary<Guid, List<MessageDto>> RoomMessages { get; } = [];
        public List<RoomListDto> DirectRooms { get; } = [];
        public List<RoomListDto> GroupRooms { get; } = [];
        public List<object> InboxItems { get; } = [];
        public Func<HttpRequestMessage, string, HttpResponseMessage?>? ReplyOverride { get; set; }

        public void ReleaseProbe() => _probeGate.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            var bodyText = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method.Method, path + query, bodyText));

            if (path == "/api/auth/login")
            {
                return JsonOk(new
                {
                    accessToken = "test-token",
                    refreshToken = "test-refresh",
                    accessTokenExpiresAt = DateTime.UtcNow.AddHours(1),
                    mustChangePassword = false
                });
            }
            if (FailWrites && request.Method == HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (path == "/api/directory/me")
            {
                return JsonOk(new
                {
                    nik = MeNik,
                    name = "Me User",
                    position = "Engineer",
                    department = "IT",
                    departmentCode = "IT",
                    site = "HQ",
                    siteCode = "HQ",
                    email = "me@test.local",
                    status = "on",
                    roles = Array.Empty<string>(),
                    userId = MeUserId
                });
            }
            if (path == "/api/me/permissions")
            {
                return JsonOk(Array.Empty<string>());
            }
            if (path == "/api/notifier/me")
            {
                if (GateProbe) await _probeGate.Task.WaitAsync(cancellationToken);
                return JsonOk(new { ictTools = false, onlinePcs = ThisPcOnline ? new[] { "PC-1" } : Array.Empty<string>(), thisPcOnline = ThisPcOnline });
            }
            if (path == "/api/chat/rooms" && request.Method == HttpMethod.Get)
            {
                var items = query.Contains("ids=") ? DirectRooms.Concat(GroupRooms).Where(r => query.Contains(r.Id.ToString())).ToList()
                    : query.Contains("tab=groups", StringComparison.OrdinalIgnoreCase) ? GroupRooms : DirectRooms;
                return JsonOk(new PagedResult<RoomListDto>(items, items.Count, 1, 50));
            }
            if (path.StartsWith("/api/chat/rooms/", StringComparison.Ordinal) && path.EndsWith("/messages", StringComparison.Ordinal))
            {
                var idPart = path["/api/chat/rooms/".Length..^"/messages".Length];
                if (request.Method == HttpMethod.Get && Guid.TryParse(idPart, out var rid))
                {
                    var msgs = RoomMessages.GetValueOrDefault(rid) ?? [];
                    return JsonOk(new PagedResult<MessageDto>(msgs, msgs.Count, 1, 15));
                }
                if (request.Method == HttpMethod.Post)
                {
                    if (ReplyOverride?.Invoke(request, bodyText) is { } custom) return custom;
                    return JsonOk(new { success = true });
                }
            }
            if (path.StartsWith("/api/chat/rooms/", StringComparison.Ordinal) && path.EndsWith("/read", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (path.StartsWith("/api/chat/rooms/", StringComparison.Ordinal) && path.EndsWith("/mute", StringComparison.Ordinal))
            {
                // An older server answers without "applied".
                return MuteApplied is { } applied ? JsonOk(new { success = true, applied }) : JsonOk(new { success = true });
            }
            if (path == "/api/notifications/v1/read-by-target")
            {
                return JsonOk(new { updated = 1 });
            }
            if (path.StartsWith("/api/notifications/v1/notifications/", StringComparison.Ordinal) && path.EndsWith("/snooze", StringComparison.Ordinal))
            {
                return JsonOk(new { snoozedUntil = DateTime.UtcNow.AddHours(1) });
            }
            if (path == "/api/notifications/v1/inbox")
            {
                return JsonOk(new
                {
                    items = InboxItems,
                    totalCount = InboxItems.Count,
                    unreadCount = 0,
                    page = 1,
                    pageSize = 30
                });
            }

            return Other?.Invoke(request, path + query) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        public Func<HttpRequestMessage, string, HttpResponseMessage?>? Other { get; set; }

        private static HttpResponseMessage JsonOk(object value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }

    private sealed class Harness : IAsyncDisposable
    {
        public BunitContext Ctx { get; } = new();
        public FakeApiHandler Api { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public AuthState Auth { get; }
        public ChatState Chat { get; }
        public ToastService Toasts { get; } = new();
        public NotificationState Notifs { get; }

        private Harness()
        {
            Ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            // 127.0.0.1, not localhost: the app hub dials the real address and localhost stalls on ::1.
            var http = new HttpClient(Api) { BaseAddress = new Uri("http://127.0.0.1:1/") };
            Auth = new AuthState(http, Ctx.JSInterop.JSRuntime);
            Chat = new ChatState(Auth, http, null, Ctx.JSInterop.JSRuntime);
            Notifs = new NotificationState(Auth, http, Toasts, Ctx.JSInterop.JSRuntime, Time);
        }

        public static async Task<Harness> CreateAsync(bool thisPcOnline = false, bool gateProbe = false, bool authenticate = true)
        {
            var h = new Harness();
            h.Api.ThisPcOnline = thisPcOnline;
            h.Api.GateProbe = gateProbe;
            if (authenticate)
            {
                await h.Auth.LoginAsync(MeNik, "pw", null);
                await h.Auth.LoadMeAsync();
            }
            if (!gateProbe)
            {
                await h.Notifs.RefreshNotifierPresenceAsync();
            }
            return h;
        }

        public ValueTask DisposeAsync()
        {
            Notifs.Dispose();
            Ctx.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    // Non-admin clients must not depend on NIK: own messages are told apart by user id only.
    private static MessageDto MakeMsg(Guid roomId, Guid? senderId = null, string senderName = "Rina",
        string content = "Hello", string type = "text", bool isDeleted = false, Guid? threadParentId = null, DateTime? createdAt = null)
        => new(Guid.NewGuid(), roomId, senderId ?? Guid.NewGuid(), senderName, "", type, content,
            createdAt ?? DateTime.UtcNow, null, isDeleted, null, null, null, threadParentId, 0, null, [], [], [], false, Guid.NewGuid());

    private static RoomListDto MakeRoom(Guid roomId, string name = "IT Operations", string type = "group", int unread = 1)
        => new(roomId, type, type == "group" ? name : null, type == "dm" ? "U2" : null, type == "dm" ? name : null,
            null, DateTime.UtcNow, unread, false, false, false, null, false, false, null);

    private static NotificationDeliveryState MakeChatDelivery(Guid roomId, string eventType = "chat.mention",
        string title = "Mention in IT Operations", string body = "Rina: Check deploy", Guid? actorId = null, Guid? requestId = null)
        => new(requestId ?? Guid.NewGuid(), MeUserId, "delivered", "signalr", 1, DateTime.UtcNow,
            null, null, title, body, eventType, "high", $"/chat/{roomId:D}", actorId ?? Guid.NewGuid());

    [Fact]
    public async Task Open_focused_chat_room_suppresses_message_mention_and_emergency()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var room = MakeRoom(roomId);
        h.Notifs.BindChatContext(() => roomId, () => $"/chat/{roomId:D}", _ => room);
        h.Notifs.SetTabFocused(true);

        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), room, IsActiveRoom: true, MentionsMe: false, RoomMuted: false), $"/chat/{roomId:D}");
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.mention"));
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.emergency", "EMERGENCY in IT Operations", "Server down"));

        Assert.Empty(h.Notifs.ChatPopups);
        Assert.Empty(h.Notifs.ActiveBanners);
        Assert.Equal(1, h.Notifs.UnreadCount); // the bell still counts them: one conversation, so one
        Assert.Empty(h.Ctx.JSInterop.Invocations["ipopSound.playFor"]);
        Assert.Equal(3, h.Ctx.JSInterop.Invocations["ipopSound.play"].Count(i => (string?)i.Arguments[0] == "tick"));
    }

    [Fact]
    public async Task Open_room_shows_popup_when_tab_hidden_or_blurred_or_on_other_route_or_other_room()
    {
        await using var h = await Harness.CreateAsync();
        var roomA = Guid.NewGuid();
        var roomB = Guid.NewGuid();
        Guid? activeRoom = roomA;
        var path = $"/chat/{roomA:D}";
        h.Notifs.BindChatContext(() => activeRoom, () => path, id => MakeRoom(id));

        // Tab blurred / backgrounded -> popup shows even for active room
        h.Notifs.SetTabFocused(false);
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomA, content: "While blurred"), MakeRoom(roomA), false, false, false), path);
        Assert.Single(h.Notifs.ChatPopups);

        // Focused back on /mail -> still shows for roomA
        h.Notifs.DismissAllChatPopups();
        path = "/mail";
        h.Notifs.SetTabFocused(true);
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomA, "chat.mention"));
        Assert.Single(h.Notifs.ChatPopups);

        // Focused on /chat/{roomA}, incoming for roomB -> shows for roomB
        path = $"/chat/{roomA:D}";
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomB, "chat.emergency", "EMERGENCY in Finance", "Check wire"));
        Assert.Equal(2, h.Notifs.ChatPopups.Count);
        Assert.Equal(roomB, h.Notifs.ActiveChatPopup?.RoomId);
    }

    [Fact]
    public async Task Focusing_tab_or_navigating_to_room_dismisses_its_popup()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var path = $"/chat/{roomId:D}";
        h.Notifs.BindChatContext(() => roomId, () => path, _ => MakeRoom(roomId));
        h.Notifs.SetTabFocused(false);

        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId), false, false, false), path);
        Assert.Single(h.Notifs.ChatPopups);

        h.Notifs.SetTabFocused(true);
        Assert.Empty(h.Notifs.ChatPopups);

        // Navigating to /chat/{roomId} while already focused dismisses popup
        path = "/mail";
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId), false, false, false), path);
        Assert.Single(h.Notifs.ChatPopups);
        path = $"/chat/{roomId:D}";
        h.Notifs.OnLocationChanged(path);
        Assert.Empty(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task Reconcile_auto_dismisses_on_chatRoomsChanged_even_when_read_receipts_disabled()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        h.Api.GroupRooms.Add(MakeRoom(roomId, unread: 2));
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId, unread: 2), false, false, false), "/mail");
        Assert.Single(h.Notifs.ChatPopups);

        // Read in another tab or mobile with ReadReceiptsEnabled = false (UnreadCount drops to 0)
        h.Api.GroupRooms[0] = MakeRoom(roomId, unread: 0) with { ReadReceiptsEnabled = false };
        await h.Notifs.ReconcileChatPopupsReadStateAsync(checkInbox: false);

        Assert.Empty(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task Reconcile_auto_dismisses_on_notificationsChanged_when_notifier_marks_read_by_target()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var reqId = Guid.NewGuid();
        h.Api.GroupRooms.Add(MakeRoom(roomId, unread: 1));
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.mention", requestId: reqId));
        Assert.Single(h.Notifs.ChatPopups);

        // Notifier called read-by-target (delivery row marked read; room unread may still be 1 or 0)
        h.Api.InboxItems.Add(new
        {
            id = reqId,
            type = "chat",
            title = "Mention in IT Operations",
            body = "Rina: Check deploy",
            source = "signalr",
            at = DateTime.UtcNow,
            isRead = true,
            priority = "high",
            targetUrl = $"/chat/{roomId:D}"
        });

        await h.Notifs.ReconcileChatPopupsReadStateAsync(checkInbox: true);
        Assert.Empty(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task Reconcile_does_not_false_dismiss_normal_chat_popup_on_unrelated_inbox_sync()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        h.Api.GroupRooms.Add(MakeRoom(roomId, unread: 2));
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId, unread: 2), false, false, false), "/mail");

        await h.Notifs.ReconcileChatPopupsReadStateAsync(checkInbox: true);
        Assert.Single(h.Notifs.ChatPopups);
    }

    [Fact]
    public void SelectUnreadOtherMessages_filters_self_read_deleted_system_and_thread_messages()
    {
        var roomId = Guid.NewGuid();
        var t0 = DateTime.UtcNow.AddMinutes(-30);
        var list = new List<MessageDto>
        {
            MakeMsg(roomId, null, "Budi", "Already read history", createdAt: t0),
            MakeMsg(roomId, MeUserId, "Me", "My own reply", createdAt: t0.AddMinutes(2)),
            MakeMsg(roomId, null, "Rina", "Unread 1", createdAt: t0.AddMinutes(5)),
            MakeMsg(roomId, null, "System", "User joined", type: "system", createdAt: t0.AddMinutes(6)),
            MakeMsg(roomId, null, "Rina", "Deleted msg", isDeleted: true, createdAt: t0.AddMinutes(7)),
            MakeMsg(roomId, null, "Rina", "Thread reply", threadParentId: Guid.NewGuid(), createdAt: t0.AddMinutes(8)),
            MakeMsg(roomId, MeUserId, "Me", "Own unread-time msg", createdAt: t0.AddMinutes(9)),
            MakeMsg(roomId, null, "Dimas", "Unread 2", createdAt: t0.AddMinutes(10)),
            MakeMsg(roomId, null, "Rina", "Unread 3", createdAt: t0.AddMinutes(11)),
            MakeMsg(roomId, null, "Dimas", "Unread 4", createdAt: t0.AddMinutes(12)),
        };

        var filtered = NotificationState.SelectUnreadOtherMessages(list, MeUserId, unreadCount: 4);
        Assert.Equal(4, filtered.Count);
        Assert.Equal(["Unread 1", "Unread 2", "Unread 3", "Unread 4"], filtered.Select(x => x.Text).ToArray());
    }

    [Fact]
    public async Task Hydration_caps_visible_messages_to_three_and_tracks_overflow()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var room = MakeRoom(roomId, "IT Operations", unread: 5);
        var t0 = DateTime.UtcNow.AddMinutes(-20);
        h.Api.RoomMessages[roomId] =
        [
            MakeMsg(roomId, null, "Budi", "Old read message", createdAt: t0),
            MakeMsg(roomId, MeUserId, "Me", "Thanks Budi", createdAt: t0.AddMinutes(2)),
            MakeMsg(roomId, null, "Rina", "Unread A", createdAt: t0.AddMinutes(5)),
            MakeMsg(roomId, null, "Dimas", "Unread B", createdAt: t0.AddMinutes(6)),
            MakeMsg(roomId, null, "Rina", "Unread C", createdAt: t0.AddMinutes(7)),
            MakeMsg(roomId, null, "Dimas", "Unread D", createdAt: t0.AddMinutes(8)),
            MakeMsg(roomId, null, "Rina", "Unread E", createdAt: t0.AddMinutes(9)),
        ];

        h.Notifs.BindChatContext(() => null, () => "/mail", _ => room);
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.mention"));
        await h.Notifs.HydrateUnreadMessagesAsync(roomId, 5);

        var card = Assert.Single(h.Notifs.ChatPopups);
        Assert.Equal(5, card.TotalUnreadCount);
        Assert.Equal(3, card.VisibleMessages.Count);
        Assert.Equal(["Unread C", "Unread D", "Unread E"], card.VisibleMessages.Select(m => m.Text).ToArray());
        Assert.Equal(2, card.OverflowUnreadCount);
    }

    [Fact]
    public async Task Reply_MarkRead_OpenChat_and_Snooze_execute_real_apis()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var reqId = Guid.NewGuid();
        var room = MakeRoom(roomId);

        // Validation error does not send HTTP
        var emptyRes = await h.Notifs.ReplyToChatPopupAsync(roomId, "   ");
        Assert.False(emptyRes.Success);
        Assert.DoesNotContain(h.Api.Requests, r => r.Method == "POST" && r.Path.StartsWith("/api/chat/"));

        // Error path keeps popup open
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.mention", requestId: reqId));
        h.Api.ReplyOverride = (_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            { Content = JsonContent.Create(new { code = "rate_limited", message = "Too many messages." }) };
        var failRes = await h.Notifs.ReplyToChatPopupAsync(roomId, "Deploying");
        Assert.False(failRes.Success);
        Assert.Contains("fast", failRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(h.Notifs.ChatPopups);

        // Success path posts message, marks read, and dismisses popup
        h.Api.ReplyOverride = null;
        var okRes = await h.Notifs.ReplyToChatPopupAsync(roomId, "Deploying now");
        Assert.True(okRes.Success);
        Assert.Empty(h.Notifs.ChatPopups);
        Assert.Contains(h.Api.Requests, r => r.Method == "POST" && r.Path == $"/api/chat/rooms/{roomId:D}/messages" && r.Body.Contains("Deploying now"));

        // Mark as read
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), room, false, false, false), "/mail");
        await h.Notifs.MarkChatPopupReadAsync(roomId);
        Assert.Empty(h.Notifs.ChatPopups);
        Assert.Contains(h.Api.Requests, r => r.Method == "POST" && r.Path == $"/api/chat/rooms/{roomId:D}/read");
        Assert.Contains(h.Api.Requests, r => r.Method == "POST" && r.Path == "/api/notifications/v1/read-by-target");

        // Snooze suppresses normal chat for 1h while emergency still breaks through
        h.Api.GroupRooms.Add(MakeRoom(roomId));
        var req2 = Guid.NewGuid();
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.mention", requestId: req2));
        await h.Notifs.SnoozeChatPopupAsync(roomId, TimeSpan.FromHours(1));
        Assert.Empty(h.Notifs.ChatPopups);
        Assert.Contains(h.Api.Requests, r => r.Method == "POST" && r.Path == $"/api/notifications/v1/notifications/{req2:D}/snooze");
        Assert.Contains(h.Api.Requests, r => r.Method == "POST" && r.Path == $"/api/chat/rooms/{roomId:D}/mute");

        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId, content: "Still snoozed"), room, false, false, false), "/mail");
        Assert.Empty(h.Notifs.ChatPopups);

        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.emergency", "EMERGENCY in IT Operations", "Urgent"));
        Assert.Single(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task Multiple_rooms_collapse_to_single_active_card_and_autohide_pauses_on_hover_or_reply()
    {
        await using var h = await Harness.CreateAsync();
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var r3 = Guid.NewGuid();

        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(r1, content: "P1"), MakeRoom(r1, "Procurement"), false, false, false), "/mail");
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(r2, content: "P2"), MakeRoom(r2, "Logistics"), false, false, false), "/mail");
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(r3, content: "P3"), MakeRoom(r3, "IT Operations"), false, false, false), "/mail");

        Assert.Equal("IT Operations", h.Notifs.ActiveChatPopup?.RoomName);
        Assert.Equal(2, h.Notifs.OtherChatPopups.Count);
        Assert.Equal(2, h.Notifs.OtherChatUnreadTotal);

        h.Notifs.PromoteChatPopup(r1);
        Assert.Equal("Procurement", h.Notifs.ActiveChatPopup?.RoomName);

        // 8s timer + hover pause + reply pause
        h.Time.Advance(TimeSpan.FromSeconds(4));
        await Task.Yield();
        Assert.NotEmpty(h.Notifs.ChatPopups);
        Assert.True(h.Notifs.ChatPopupRemainingMs <= 4100);

        h.Notifs.SetChatPopupHovered(true);
        h.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Yield();
        Assert.NotEmpty(h.Notifs.ChatPopups);

        h.Notifs.SetChatPopupHovered(false);
        h.Notifs.SetChatPopupReplyActive(true);
        h.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Yield();
        Assert.NotEmpty(h.Notifs.ChatPopups);

        h.Notifs.SetChatPopupReplyActive(false);
        h.Time.Advance(TimeSpan.FromSeconds(4.2));
        await Task.Yield();
        Assert.Empty(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task Own_message_from_another_device_raises_no_popup()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();

        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId, MeUserId), MakeRoom(roomId), false, false, false), "/mail");

        Assert.Empty(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task New_message_while_replying_keeps_the_card_and_the_timer_paused()
    {
        await using var h = await Harness.CreateAsync();
        var replying = Guid.NewGuid();
        var other = Guid.NewGuid();
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(replying), MakeRoom(replying, "Procurement"), false, false, false), "/mail");
        h.Notifs.SetChatPopupReplyActive(true);

        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(other), MakeRoom(other, "Logistics"), false, false, false), "/mail");
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(replying), MakeRoom(replying, "Procurement"), false, false, false), "/mail");

        Assert.Equal(replying, h.Notifs.ActiveChatPopup?.RoomId);
        Assert.Single(h.Notifs.OtherChatPopups);
        Assert.True(h.Notifs.IsChatPopupReplyActive);

        h.Notifs.DismissChatPopup(replying);
        Assert.False(h.Notifs.IsChatPopupReplyActive);
    }

    [Fact]
    public async Task Thread_mention_is_not_cleared_by_a_room_list_without_unread()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        h.Notifs.BindChatContext(() => null, () => "/mail", id => MakeRoom(id, unread: 0));
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId));

        h.Notifs.SyncRoomsSnapshot([MakeRoom(roomId, unread: 0)]);

        Assert.Single(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task Old_read_mention_row_does_not_clear_a_newer_chat_popup()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        h.Api.GroupRooms.Add(MakeRoom(roomId, unread: 1));
        h.Api.InboxItems.Add(new
        {
            id = Guid.NewGuid(), type = "chat", title = "Mention in IT Operations", body = "Rina: yesterday", source = "chat",
            at = DateTime.UtcNow.AddDays(-1), isRead = true, priority = "high", targetUrl = $"/chat/{roomId:D}"
        });
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId), false, false, false), "/mail");

        await h.Notifs.ReconcileChatPopupsReadStateAsync(checkInbox: true);

        Assert.Single(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task Plain_chat_read_in_the_Notifier_closes_the_popup_via_its_history_row()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var msg = MakeMsg(roomId);
        h.Api.GroupRooms.Add(MakeRoom(roomId, unread: 1)); // the Notifier only marks the history row, not the room
        h.Notifs.ShowChatMessage(new IncomingChatMessage(msg, MakeRoom(roomId), false, false, false), "/mail");
        h.Api.InboxItems.Add(new
        {
            id = Guid.NewGuid(), type = "chat", title = "IT Operations", body = "Rina: Hello", source = "chat",
            at = msg.CreatedAt, isRead = true, priority = "normal", targetUrl = $"/chat/{roomId:D}"
        });

        await h.Notifs.ReconcileChatPopupsReadStateAsync(checkInbox: true);

        Assert.Empty(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task Failed_mute_or_read_is_reported()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        h.Api.GroupRooms.Add(MakeRoom(roomId));
        h.Api.FailWrites = true;

        Assert.Equal(ChatPopupSnooze.MuteFailed, await h.Notifs.SnoozeChatPopupAsync(roomId));
        Assert.False(await h.Notifs.MarkChatPopupReadAsync(roomId));
        // The server has no mute, so this tab keeps its own even when a later list says otherwise.
        h.Notifs.SyncRoomsSnapshot([MakeRoom(roomId) with { IsMuted = true }]);
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId), false, false, false), "/mail");
        Assert.Empty(h.Notifs.ChatPopups);
    }

    [Theory]
    [InlineData(null, ChatPopupSnooze.Muted)]
    [InlineData(true, ChatPopupSnooze.Muted)]
    [InlineData(false, ChatPopupSnooze.KeptLongerMute)]
    public async Task Snooze_asks_the_server_to_only_extend_the_mute(bool? applied, ChatPopupSnooze expected)
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        h.Api.GroupRooms.Add(MakeRoom(roomId));
        h.Api.MuteApplied = applied;

        Assert.Equal(expected, await h.Notifs.SnoozeChatPopupAsync(roomId));

        var body = Assert.Single(h.Api.Requests, r => r.Path == $"/api/chat/rooms/{roomId:D}/mute").Body;
        Assert.Equal("{\"duration\":\"1h\",\"extendOnly\":true}", body);
    }

    [Fact]
    public async Task Snooze_leaves_the_mute_alone_when_it_cannot_be_read()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();

        Assert.Equal(ChatPopupSnooze.MuteFailed, await h.Notifs.SnoozeChatPopupAsync(roomId));
        Assert.DoesNotContain(h.Api.Requests, r => r.Path.EndsWith("/mute", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)] // the room list shows the mute after the server answered
    [InlineData(true)]  // ... or already did
    public async Task Unmuting_in_Chat_after_a_Snooze_brings_popups_back(bool listAlreadyMuted)
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var room = MakeRoom(roomId);
        h.Api.GroupRooms.Add(room);
        var clientList = listAlreadyMuted ? room with { IsMuted = true, MuteExpiresAt = DateTime.UtcNow.AddMinutes(1) } : room;
        h.Notifs.BindChatContext(() => null, () => "/mail", _ => clientList);

        Assert.Equal(ChatPopupSnooze.Muted, await h.Notifs.SnoozeChatPopupAsync(roomId));
        h.Notifs.SyncRoomsSnapshot([room with { IsMuted = true }]);
        h.Notifs.SyncRoomsSnapshot([room]); // unmuted in Chat
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), room, false, false, false), "/mail");

        Assert.Single(h.Notifs.ChatPopups);
    }

    [Fact]
    public async Task Half_typed_reply_survives_a_read_on_another_device()
    {
        await using var h = await Harness.CreateAsync();
        h.Ctx.Services.AddSingleton(h.Auth);
        h.Ctx.Services.AddSingleton(h.Chat);
        h.Ctx.Services.AddSingleton(h.Notifs);
        h.Ctx.Services.AddSingleton(h.Toasts);
        var roomId = Guid.NewGuid();
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId), false, false, false), "/mail");
        var cut = h.Ctx.Render<ChatPopupStack>();
        Assert.Equal("true", cut.Find(".ncp-timer-row").GetAttribute("aria-hidden"));
        await cut.Find(".ncp-act-btn.ncp-primary").ClickAsync(new());
        await cut.Find(".ncp-reply-input").InputAsync(new ChangeEventArgs { Value = "Half typed" });

        await cut.InvokeAsync(() => h.Notifs.SyncRoomsSnapshot([MakeRoom(roomId, unread: 0)]));
        Assert.Equal("Half typed", cut.Find(".ncp-reply-input").GetAttribute("value"));

        // Enter that only confirms an input-method composition sends nothing
        await cut.Find(".ncp-reply-input").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter", IsComposing = true });
        Assert.DoesNotContain(h.Api.Requests, r => r.Method == "POST" && r.Path.EndsWith("/messages", StringComparison.Ordinal));

        // Cancelling closes the card: it was already read
        await cut.Find(".ncp-reply-cancel").ClickAsync(new());
        Assert.Empty(cut.FindAll(".ncp-card"));
    }

    [Fact]
    public async Task Stale_client_unread_count_never_shows_already_read_messages()
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var read = MakeMsg(roomId, content: "Read on my phone", createdAt: DateTime.UtcNow.AddMinutes(-5));
        var fresh = MakeMsg(roomId, content: "New one");
        h.Api.GroupRooms.Add(MakeRoom(roomId, unread: 1));
        h.Api.RoomMessages[roomId] = [read, fresh];
        var stale = MakeRoom(roomId, unread: 2); // ChatState did not hear about the read
        h.Notifs.BindChatContext(() => null, () => "/mail", _ => stale);

        h.Notifs.ShowChatMessage(new IncomingChatMessage(fresh, stale, false, false, false), "/mail");
        await h.Notifs.PendingChatHydrate;
        h.Notifs.SyncRoomsSnapshot([stale]);

        var card = Assert.Single(h.Notifs.ChatPopups);
        Assert.Equal(1, card.TotalUnreadCount);
        Assert.Equal("New one", Assert.Single(card.VisibleMessages).Text);
    }

    [Theory]
    [InlineData(null, false)] // muted forever
    [InlineData(480, false)]  // 8 h left
    [InlineData(10080, false)] // 1 week left
    [InlineData(30, true)]    // ends sooner than the Snooze would: extended to 1 h
    [InlineData(0, true)]     // not muted
    public async Task Snooze_never_shortens_a_longer_room_mute(int? muteMinutesLeft, bool mutes)
    {
        await using var h = await Harness.CreateAsync();
        var roomId = Guid.NewGuid();
        var reqId = Guid.NewGuid();
        DateTime? expires = muteMinutesLeft is { } min ? h.Time.GetUtcNow().UtcDateTime.AddMinutes(min) : null;
        h.Api.GroupRooms.Add(MakeRoom(roomId) with { IsMuted = muteMinutesLeft != 0, MuteExpiresAt = expires });
        h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.emergency", requestId: reqId));

        await h.Notifs.SnoozeChatPopupAsync(roomId);

        Assert.Empty(h.Notifs.ChatPopups);
        Assert.Contains(h.Api.Requests, r => r.Path == $"/api/notifications/v1/notifications/{reqId:D}/snooze");
        Assert.Equal(mutes, h.Api.Requests.Any(r => r.Method == "POST" && r.Path == $"/api/chat/rooms/{roomId:D}/mute"));
    }

    [Fact]
    public async Task ChatPopupStack_bUnit_renders_single_card_summary_drawer_reply_and_navigation()
    {
        await using var h = await Harness.CreateAsync();
        h.Ctx.Services.AddSingleton(h.Auth);
        h.Ctx.Services.AddSingleton(h.Chat);
        h.Ctx.Services.AddSingleton(h.Notifs);
        h.Ctx.Services.AddSingleton(h.Toasts);

        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var r3 = Guid.NewGuid();
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(r1, content: "Finance note"), MakeRoom(r1, "Finance Team"), false, false, false), "/mail");
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(r2, content: "Shipment cleared"), MakeRoom(r2, "Logistics Hub"), false, false, false), "/mail");
        for (var i = 1; i <= 5; i++)
            h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(r3, content: $"Msg {i}"), MakeRoom(r3, "IT Operations"), false, false, false), "/mail");

        var cut = h.Ctx.Render<ChatPopupStack>();

        // Strictly 1 active card, max 3 messages + overflow, and 1 summary bar
        Assert.Single(cut.FindAll(".ncp-card"));
        Assert.Equal(3, cut.FindAll(".ncp-msg-row").Count);
        Assert.Contains("+2 more unread messages", cut.Find(".ncp-more-line").TextContent);
        Assert.Contains("+2 other chats", cut.Find(".ncp-summary-bar").TextContent);
        Assert.Empty(cut.FindAll(".ncp-other-drawer"));

        // Expand "+2 other chats"
        await cut.Find(".ncp-summary-bar").ClickAsync(new());
        Assert.Single(cut.FindAll(".ncp-other-drawer"));
        Assert.Equal(2, cut.FindAll(".ncp-tray-row").Count);
        Assert.True(h.Notifs.IsChatPopupPaused);

        // Mark Logistics Hub read from drawer
        await cut.FindAll(".ncp-tray-row")[0].QuerySelectorAll("button")[2].ClickAsync(new());
        Assert.Single(cut.FindAll(".ncp-tray-row"));

        // Open Reply on active card and send real message
        await cut.Find(".ncp-act-btn.ncp-primary").ClickAsync(new());
        Assert.Single(cut.FindAll(".ncp-reply-input"));
        await cut.Find(".ncp-reply-input").InputAsync(new ChangeEventArgs { Value = "Hotfix ready" });
        await cut.Find(".ncp-reply-send").ClickAsync(new());
        Assert.Contains(h.Api.Requests, r => r.Method == "POST" && r.Path == $"/api/chat/rooms/{r3:D}/messages" && r.Body.Contains("Hotfix ready"));

        // Remaining room promotes to active; Open chat navigates and dismisses
        Assert.Single(cut.FindAll(".ncp-card"));
        await cut.FindAll(".ncp-act-btn")[1].ClickAsync(new());
        var nav = h.Ctx.Services.GetRequiredService<NavigationManager>();
        Assert.EndsWith($"/chat/{r1:D}", nav.Uri);
        Assert.Empty(cut.FindAll(".ncp-card"));
    }

    [Fact]
    public async Task Notifier_presence_suppresses_or_gates_first_chat_popup_on_page_load()
    {
        // Active Notifier on same PC -> suppress chat popup immediately
        await using (var h = await Harness.CreateAsync(thisPcOnline: true))
        {
            var roomId = Guid.NewGuid();
            h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId), false, false, false), "/mail");
            h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.mention"));
            h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.emergency"));
            Assert.Empty(h.Notifs.ChatPopups);
        }

        // Gated probe returning thisPcOnline: true -> waits and suppresses
        await using (var h = await Harness.CreateAsync(thisPcOnline: true, gateProbe: true))
        {
            var roomId = Guid.NewGuid();
            h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId), false, false, false), "/mail");
            Assert.Empty(h.Notifs.ChatPopups);
            h.Api.ReleaseProbe();
            await h.Notifs.PendingChatPopup;
            Assert.Empty(h.Notifs.ChatPopups);
        }

        // Gated probe returning thisPcOnline: false -> waits and shows
        await using (var h = await Harness.CreateAsync(thisPcOnline: false, gateProbe: true))
        {
            var roomId = Guid.NewGuid();
            h.Notifs.OnNotificationReceived(MakeChatDelivery(roomId, "chat.mention"));
            Assert.Empty(h.Notifs.ChatPopups);
            h.Api.ReleaseProbe();
            await h.Notifs.PendingChatPopup;
            Assert.Single(h.Notifs.ChatPopups);
        }

        // Gated probe timeout after 1s -> fail-open so alert is never lost
        await using (var h = await Harness.CreateAsync(thisPcOnline: true, gateProbe: true))
        {
            var roomId = Guid.NewGuid();
            h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(roomId), MakeRoom(roomId), false, false, false), "/mail");
            h.Time.Advance(TimeSpan.FromSeconds(1));
            await h.Notifs.PendingChatPopup;
            Assert.Single(h.Notifs.ChatPopups);
        }
    }
}
