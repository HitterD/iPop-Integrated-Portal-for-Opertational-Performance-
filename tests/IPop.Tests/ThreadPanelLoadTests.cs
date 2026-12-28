using System.Net;
using System.Reflection;
using Bunit;
using IPop.Application.Chat;
using IPop.Web.Components.Chat;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The thread panel loads its replies once; what the hub delivers meanwhile must not be lost to that answer.
public class ThreadPanelLoadTests
{
    [Fact]
    public async Task A_reply_that_arrives_while_the_thread_is_loading_stays_after_the_answer()
    {
        var parentId = Guid.NewGuid();
        var server = new SlowThread(Reply(parentId, "from the server"));
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var client = new HttpClient(server) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(client, ctx.JSInterop.JSRuntime);
        var chat = new ChatState(auth, client);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<PeopleLinks>();
        ctx.Services.AddScoped<CalendarLinks>();

        var cut = ctx.Render<ThreadPanel>(p => p.Add(m => m.ParentId, parentId));
        var live = Reply(parentId, "arrived live");
        await cut.InvokeAsync(() => typeof(ChatState).GetMethod("OnThreadReply", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(chat, [live]));
        server.Answer();

        cut.WaitForAssertion(() => Assert.Contains("from the server", cut.Markup));
        Assert.Contains("arrived live", cut.Markup);
    }

    private static MessageDto Reply(Guid parentId, string text) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Ra", "", "text", text, DateTime.UtcNow,
            null, false, null, null, null, parentId, 0, null, [], [], [], false, Guid.NewGuid());

    /// Holds GET …/thread until Answer() is called.
    private sealed class SlowThread(MessageDto reply) : HttpMessageHandler
    {
        private readonly TaskCompletionSource answered = new();
        public void Answer() => answered.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await answered.Task;
            var body = System.Text.Json.JsonSerializer.Serialize(new PagedResult<MessageDto>([reply], 1, 1, 50), System.Text.Json.JsonSerializerOptions.Web);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"), RequestMessage = request };
        }
    }
}
