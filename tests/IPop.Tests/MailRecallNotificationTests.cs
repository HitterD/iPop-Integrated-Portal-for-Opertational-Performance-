using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Application.Attachments;
using IPop.Application.Files;
using IPop.Application.Mail;
using IPop.Application.Notifications;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Audit 2026-12-23, S2 for Mail: a recalled mail leaves "Message deleted" in its recipients' notifications, also when the
/// notification is written at the same moment. Deleting your own copy changes nobody's notifications.
public sealed class MailRecallNotificationTests
{
    private const string Secret = "gaji Sari 12.500.000";
    private const string Deleted = "Message deleted";

    private sealed class World : IDisposable
    {
        public readonly TestDb T = new();
        public readonly User Sam, Bea, Cal;
        public World() => (Sam, Bea, Cal) = (T.AddUser("SAM"), T.AddUser("BEA"), T.AddUser("CAL"));

        public INotificationGatewayService Gateway() =>
            new NotificationGatewayService(T.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet(), new PushQueue(), realtime: null);
        public MailService Mail => new(T.Verify());
        public Task<int> Notify(INotificationGatewayService? gateway = null) => new MailService(T.Verify(), gateway ?? Gateway()).ProcessNotifyJobsAsync(default);

        public async Task<Guid> Send(string subject = "Payroll", DateTime? at = null)
        {
            var sent = await Mail.SendAsync(Sam.Id, new ComposeMailRequest(subject, $"<p>{Secret}</p>", [Bea.Nik], [Cal.Nik], [], ScheduledAt: at), default);
            Assert.True(sent.Success);
            return sent.MailId!.Value;
        }

        public async Task<HttpStatusCode> Recall(Guid mailId, User by)
        {
            await using var host = await Host.StartAsync(T);
            return await host.Recall(mailId, by.Id);
        }

        /// The notification texts this person sees about a mail.
        public List<string> Inbox(User u, Guid mailId) => T.Verify().NotificationDeliveries
            .Where(d => d.UserId == u.Id && d.Request.TargetUrl == $"/mail?mailId={mailId}").Select(d => d.Request.Body).ToList();
        public int Closes => T.Verify().PushJobs.Count(j => j.Kind == "close");
        public void Dispose() => T.Dispose();
    }

    [Fact]
    public async Task A_recall_replaces_the_text_for_every_recipient_and_leaves_other_mail_alone()
    {
        using var w = new World();
        var (mail, other) = (await w.Send(), await w.Send("Another one"));
        await w.Notify();
        Assert.Contains(Secret, Assert.Single(w.Inbox(w.Bea, mail)));
        // Cal already threw their copy away for good; the notification still quotes the mail.
        await w.Mail.DeleteAsync(w.Cal.Id, mail, default);
        await w.Mail.DeleteAsync(w.Cal.Id, mail, default);

        Assert.Equal(HttpStatusCode.OK, await w.Recall(mail, w.Sam));

        Assert.Equal([Deleted], w.Inbox(w.Bea, mail));
        Assert.Equal([Deleted], w.Inbox(w.Cal, mail));
        Assert.Contains(Secret, Assert.Single(w.Inbox(w.Bea, other)));
        Assert.Contains(Secret, Assert.Single(w.Inbox(w.Cal, other)));
        Assert.Equal(1, w.Closes);
        await w.Notify();                                   // the follow-up check finds nothing left to do
        Assert.Equal(1, w.Closes);
        Assert.Equal([Deleted], w.Inbox(w.Bea, mail));
    }

    [Fact]
    public async Task A_refused_recall_changes_no_notification()
    {
        using var w = new World();
        var mail = await w.Send();
        await w.Notify();
        Assert.Equal(HttpStatusCode.NotFound, await w.Recall(mail, w.Bea));          // not the sender
        await w.T.Db.MailRecipients.Where(r => r.MailId == mail && r.UserId == w.Bea.Id).ExecuteUpdateAsync(u => u.SetProperty(r => r.SeenAt, DateTime.UtcNow));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await w.Recall(mail, w.Sam)); // already seen
        Assert.Contains(Secret, Assert.Single(w.Inbox(w.Bea, mail)));
        Assert.Contains(Secret, Assert.Single(w.Inbox(w.Cal, mail)));
    }

    [Fact]
    public async Task A_mail_recalled_before_the_worker_ran_is_never_announced()
    {
        using var w = new World();
        var mail = await w.Send();
        Assert.Equal(HttpStatusCode.OK, await w.Recall(mail, w.Sam));
        await w.Notify();
        Assert.Empty(w.Inbox(w.Bea, mail));
    }

    /// The worker read the mail as "sent"; the recall commits before the notification is written.
    [Fact]
    public async Task A_recall_while_the_worker_publishes_still_ends_as_deleted()
    {
        using var w = new World();
        var mail = await w.Send();
        var gateway = Before.Publish(w.Gateway(), async () => Assert.Equal(HttpStatusCode.OK, await w.Recall(mail, w.Sam)));
        await w.Notify(gateway);
        Assert.Equal([Deleted], w.Inbox(w.Bea, mail));
        Assert.Equal([Deleted], w.Inbox(w.Cal, mail));
    }

    /// The other window: written after the recall looked, checked by the worker before the recall was committed (or the
    /// publish failed half way). The job queued by the recall catches it.
    [Fact]
    public async Task A_notification_the_recall_could_not_see_is_cleaned_by_the_follow_up_job()
    {
        using var w = new World();
        var mail = await w.Send();
        await w.T.Db.MailNotifyJobs.ExecuteUpdateAsync(u => u.SetProperty(j => j.DoneAt, DateTime.UtcNow));
        Assert.Equal(HttpStatusCode.OK, await w.Recall(mail, w.Sam));
        await w.Gateway().PublishInternalAsync("mail", "mail.new", "New email from SAM", Secret, new NotificationTarget(UserIds: [w.Bea.Id, w.Cal.Id]),
            actorUserId: w.Sam.Id, idempotencyKey: $"new-{mail:N}", targetUrl: $"/mail?mailId={mail}");
        Assert.Equal([Secret], w.Inbox(w.Bea, mail));

        Assert.Equal(1, await w.Notify());
        Assert.Equal([Deleted], w.Inbox(w.Bea, mail));
        Assert.Equal([Deleted], w.Inbox(w.Cal, mail));
    }

    /// The recipients keep the mail when the sender only cleans up their own Sent folder, so the notification stays true.
    [Fact]
    public async Task The_sender_deleting_their_own_copy_takes_nothing_from_the_recipients()
    {
        using var w = new World();
        var (one, bulk) = (await w.Send("One"), await w.Send("Bulk"));
        await w.Notify();
        await w.Mail.DeleteAsync(w.Sam.Id, one, default);
        await w.Mail.EmptyTrashAsync(w.Sam.Id, default);
        await w.Mail.BulkDeleteAsync(w.Sam.Id, [bulk], default);
        await w.Mail.BulkDeleteAsync(w.Sam.Id, [bulk], default);
        foreach (var id in new[] { one, bulk })
            foreach (var u in new[] { w.Bea, w.Cal })
            {
                Assert.True(w.T.Verify().MailRecipients.Any(r => r.MailId == id && r.UserId == u.Id && r.Folder == "inbox"));
                Assert.Contains(Secret, Assert.Single(w.Inbox(u, id)));
            }
        Assert.False(w.T.Verify().MailRecipients.Any(r => r.UserId == w.Sam.Id));
    }

    /// Today's behaviour, pinned: the notification is history of its own. Nothing changes for the person or for anyone else.
    [Theory]
    [InlineData("trash")]
    [InlineData("forever")]
    [InlineData("empty")]
    [InlineData("bulk")]
    public async Task A_recipient_deleting_their_copy_keeps_every_notification(string how)
    {
        using var w = new World();
        var mail = await w.Send();
        await w.Notify();
        if (how == "bulk") { await w.Mail.BulkDeleteAsync(w.Bea.Id, [mail], default); await w.Mail.BulkDeleteAsync(w.Bea.Id, [mail], default); }
        else await w.Mail.DeleteAsync(w.Bea.Id, mail, default);
        if (how == "forever") await w.Mail.DeleteAsync(w.Bea.Id, mail, default);
        if (how == "empty") await w.Mail.EmptyTrashAsync(w.Bea.Id, default);

        Assert.Equal(how == "trash", w.T.Verify().MailRecipients.Any(r => r.MailId == mail && r.UserId == w.Bea.Id));
        Assert.Contains(Secret, Assert.Single(w.Inbox(w.Bea, mail)));
        Assert.Contains(Secret, Assert.Single(w.Inbox(w.Cal, mail)));
        Assert.Equal(0, w.Closes);
    }

    [Fact]
    public async Task A_cancelled_scheduled_mail_was_never_announced()
    {
        using var w = new World();
        var mail = await w.Send(at: DateTime.UtcNow.AddHours(2));
        await w.Mail.DeleteAsync(w.Sam.Id, mail, default);
        await w.Notify();
        Assert.Empty(w.Inbox(w.Bea, mail));
    }

    // ── doubles and loopback host ──

    /// The real gateway, with something happening just before it writes.
    public class Before : DispatchProxy
    {
        private INotificationGatewayService _inner = default!;
        private Func<Task> _first = default!;

        public static INotificationGatewayService Publish(INotificationGatewayService inner, Func<Task> first)
        {
            var p = DispatchProxy.Create<INotificationGatewayService, Before>();
            ((Before)(object)p)._inner = inner;
            ((Before)(object)p)._first = first;
            return p;
        }

        protected override object? Invoke(MethodInfo? m, object?[]? args) => Run(m!, args);

        private async Task<NotificationEnqueueResult> Run(MethodInfo m, object?[]? args)
        {
            await _first();
            return await (Task<NotificationEnqueueResult>)m.Invoke(_inner, args)!;
        }
    }

    public class DoneProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? m, object?[]? args) => m?.ReturnType == typeof(Task) ? Task.CompletedTask : null;
    }

    private sealed class Hasher : IPop.Application.Auth.IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => false;
    }

    private sealed class Quiet : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Host(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        private static T Unused<T>() where T : class => (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));

        public static async Task<Host> StartAsync(TestDb t)
        {
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.AddScoped(_ => new IPopDbContext(t.Options));
            b.Services.AddScoped<IMailService>(sp => new MailService(sp.GetRequiredService<IPopDbContext>()));
            b.Services.AddSingleton(DispatchProxy.Create<IFileAccessService, DoneProxy>());
            b.Services.AddSingleton(DispatchProxy.Create<IAttachmentStore, DoneProxy>());
            b.Services.AddSingleton(DispatchProxy.Create<IRealtime, DoneProxy>());
            // Mapped by the export/attachment routes, never called here.
            b.Services.AddSingleton(Unused<IPop.Infrastructure.Documents.MailPdfRenderer>());
            b.Services.AddSingleton(Unused<IPop.Infrastructure.Files.AttachmentFileCache>());
            b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            b.Services.AddAuthorization();
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapMail();
            await app.StartAsync();
            return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }

        public async Task<HttpStatusCode> Recall(Guid mailId, Guid userId)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"/api/mail/{mailId}/recall");
            req.Headers.Add("X-Test-Sub", userId.ToString());
            return (await client.SendAsync(req)).StatusCode;
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Sub", out var sub)) return Task.FromResult(AuthenticateResult.NoResult());
            var id = new ClaimsIdentity([new(ClaimTypes.NameIdentifier, sub.ToString()), new(ClaimTypes.Role, "User")], "test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "test")));
        }
    }
}
