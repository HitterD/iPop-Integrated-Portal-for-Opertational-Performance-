using IPop.Application.Hub;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// The Hub test world: Rina + Yuli (Marketing), Dedi + Head (PPIC, Head is PPIC's head), Lina (Finance, outside
/// every topic unless invited), and the three Hub services over one SQLite database with fake gateway/realtime/Projects.
public sealed record HubWorld(TestDb T, HubService Hub, HubResolutionService Res, HubPeopleService People,
    HubWorld.Gateway Gw, HubWorld.Realtime Rt, HubWorld.Projects Pj, User Rina, User Dedi, User Yuli, User Head, User Lina, Department Finance)
{
    public sealed class Gateway : INotificationGatewayService
    {
        public List<(string Type, string Title, string Message, List<Guid> To)> Sent { get; } = [];
        public List<(string Type, string? Url)> Urls { get; } = [];
        public Task<NotificationEnqueueResult> PublishInternalAsync(string clientSlug, string eventType, string title, string message,
            NotificationTarget target, string priority = "normal", string? targetUrl = null, CancellationToken ct = default)
        {
            Sent.Add((eventType, title, message, target.UserIds?.ToList() ?? []));
            Urls.Add((eventType, targetUrl));
            return Task.FromResult(new NotificationEnqueueResult(true, null, null, Guid.NewGuid(), "delivered", 1, DateTime.UtcNow));
        }
        public Task<NotificationGatewayClientInfo?> AuthenticateClientAsync(string clientId, string secret, string? remoteIp, CancellationToken ct) => throw new NotImplementedException();
        public Task<NotificationEnqueueResult> EnqueueAsync(Guid clientId, NotificationEnqueueRequest req, CancellationToken ct) => throw new NotImplementedException();
        public Task<NotificationDeliveryState?> MarkReadAsync(Guid requestId, Guid userId, CancellationToken ct) => throw new NotImplementedException();
        public Task<int> MarkAllReadAsync(Guid userId, CancellationToken ct) => throw new NotImplementedException();
        public Task<NotificationDeliveryState?> MarkAcknowledgedAsync(Guid requestId, Guid userId, CancellationToken ct) => throw new NotImplementedException();
        public Task<NotificationDeliveryState?> RetryDeliveryAsync(Guid requestId, Guid userId, CancellationToken ct) => throw new NotImplementedException();
    }

    public sealed class Realtime : IRealtime
    {
        public List<(string Evt, object? Payload, List<string> To)> Events { get; } = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) { Events.Add((evt, payload, [])); return Task.CompletedTask; }
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) { Events.Add((evt, payload, [nik])); return Task.CompletedTask; }
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) { Events.Add((evt, payload, niks.ToList())); return Task.CompletedTask; }
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) { Events.Add((evt, payload, [])); return Task.CompletedTask; }
    }

    /// Only the two calls the Hub makes are implemented (a DispatchProxy, so the other members need no stubs).
    public class Projects : System.Reflection.DispatchProxy
    {
        public List<CreateTaskRequest> Created { get; } = [];
        public List<(Guid Task, Guid User)> Assigned { get; } = [];
        public string? FailWith { get; set; }
        public bool AssignFails { get; set; }
        public static (IProjectService Service, Projects Fake) New()
        {
            var svc = Create<IProjectService, Projects>();
            return (svc, (Projects)(object)svc);
        }
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a)
        {
            switch (m!.Name)
            {
                case nameof(IProjectService.CreateTaskAsync):
                    if (FailWith is not null) return Task.FromResult(new TaskResultDto(false, null, FailWith));
                    var req = (CreateTaskRequest)a![1]!;
                    Created.Add(req);
                    var dto = System.Text.Json.JsonSerializer.Deserialize<ProjectTaskDto>(
                        System.Text.Json.JsonSerializer.Serialize(new { Id = Guid.NewGuid(), req.ProjectId, req.Title, Status = "todo" }))!;
                    return Task.FromResult(new TaskResultDto(true, dto, null));
                case nameof(IProjectService.AssignUserAsync):
                    Assigned.Add(((Guid)a![1]!, (Guid)a[2]!));
                    return Task.FromResult(new MemberResultDto(!AssignFails, AssignFails ? "not_member" : null));
                default:
                    throw new NotImplementedException(m.Name);
            }
        }
    }

    public static HubWorld Make()
    {
        var t = new TestDb();
        var marketing = new Department { Id = Guid.NewGuid(), Code = "MKT", Name = "Marketing" };
        var ppic = new Department { Id = Guid.NewGuid(), Code = "PPIC", Name = "PPIC" };
        var finance = new Department { Id = Guid.NewGuid(), Code = "FIN", Name = "Finance" };
        t.Db.Departments.AddRange(marketing, ppic, finance);
        t.Db.SaveChanges();
        var rina = t.AddUser("1001"); var dedi = t.AddUser("1002"); var yuli = t.AddUser("1003"); var head = t.AddUser("1004"); var lina = t.AddUser("1005");
        rina.Name = "Rina Wulandari"; dedi.Name = "Dedi Prakoso"; yuli.Name = "Yuli Astuti"; head.Name = "Hendra Head"; lina.Name = "Lina Hartono";
        rina.DepartmentId = marketing.Id; yuli.DepartmentId = marketing.Id; dedi.DepartmentId = ppic.Id; head.DepartmentId = ppic.Id; lina.DepartmentId = finance.Id;
        ppic.HeadUserId = head.Id;
        t.Db.SaveChanges();
        var gw = new Gateway(); var rt = new Realtime(); var (svc, pj) = Projects.New();
        var core = new HubCore(t.Db, gw, rt, NullLogger<HubCore>.Instance);
        var builder = new HubTopicBuilder(core);
        return new HubWorld(t, new HubService(t.Db, core, builder), new HubResolutionService(t.Db, core, builder, svc),
            new HubPeopleService(t.Db, core, builder), gw, rt, pj, rina, dedi, yuli, head, lina, finance);
    }

    /// Rina (Marketing) starts a topic with the given people.
    public async Task<HubTopicDto> StartAsync(params Guid[] people)
    {
        var r = await Hub.CreateAsync(Rina.Id, new CreateHubTopicRequest("change", "Mocca 25g stops after June 2027",
            "Dedi, how much packaging is left?", DateTime.UtcNow.AddDays(7), people), default);
        Assert.True(r.Success, r.Message);
        return r.Value!;
    }

    public async Task<(HubTopicDto Topic, Guid PostId)> WithReplyAsync(Guid author, string body, Guid? ask = null)
    {
        var topic = await StartAsync(Dedi.Id, Yuli.Id);
        var r = await Hub.PostAsync(author, topic.Id, new CreateHubPostRequest(body, null, ask, null), default);
        Assert.True(r.Success, r.Message);
        return (r.Value!, r.Value!.Posts.Last(p => p.Kind == "reply").Id);
    }

    public async Task<HubTopicDto> AddPointAsync(Guid topicId, string text = "Stop buying after the March PO.", string kind = HubPointKinds.Decision,
        Guid? by = null, Guid? pic = null, DateTime? due = null)
    {
        var r = await Res.AddPointAsync(by ?? Rina.Id, topicId, new HubPointRequest(kind, text, pic, due), default);
        Assert.True(r.Success, r.Message);
        return r.Value!;
    }

    public Attachment AddFile(Guid uploader, string name = "a.pdf")
    {
        var att = new Attachment { Id = Guid.NewGuid(), FileName = name, ContentType = "application/pdf", Size = 1, Sha256 = "x", StoragePath = "p", UploaderId = uploader, Area = "hub", CreatedAt = DateTime.UtcNow };
        T.Db.Attachments.Add(att);
        T.Db.SaveChanges();
        return att;
    }
}
