using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Application.Hub;
using IPop.Web.Components.HubUi;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace IPop.Tests;

/// The Hub's real components over a fake API: one topic held in memory, any request can be held open (a slow network),
/// and posts, invites and reads are recorded.
internal sealed class HubUiHarness : IDisposable
{
    public static readonly HubPersonDto Me = new(Guid.NewGuid(), "Me Myself", "Network", null);
    public static readonly HubPersonDto Dedi = new(Guid.NewGuid(), "Dedi Prakoso", "PPIC", null);
    public static readonly HubPersonDto Lina = new(Guid.NewGuid(), "Lina Hartono", "Finance", null);
    private static readonly DateTime T0 = DateTime.UtcNow.AddHours(-2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public BunitContext Ctx { get; } = new();
    public Guid TopicId { get; } = Guid.NewGuid();
    public List<HubPostDto> Posts { get; } = [];
    public bool Removed { get; set; }
    public List<(string Method, string Path, string Body)> Calls { get; } = [];
    private readonly List<(Func<string, string, bool> Match, TaskCompletionSource Gate)> held = [];
    public AuthState Auth { get; }
    private readonly HttpClient http;
    private int clock;

    public HubUiHarness()
    {
        Ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        Ctx.JSInterop.Setup<bool>("ipopHub.mount", _ => true).SetResult(true);
        http = new HttpClient(new Api(this)) { BaseAddress = new("http://localhost/") };
        Auth = new AuthState(http, Ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty("Me")!.SetValue(Auth, new DirectoryEmployeeDto("1", Me.Name, null, Me.Department, null, null, null, null,
            "", null, null, "on", ["Employee"], UserId: Me.Id));
        Ctx.Services.AddSingleton(Auth);
        Ctx.Services.AddSingleton(http);
        Ctx.Services.AddSingleton(new HubApi(Auth));
        Ctx.Services.AddSingleton(new BadgeState(Auth));
        Ctx.Services.AddSingleton<ToastService>();
        Ctx.Services.AddSingleton<PageCache>();
        Ctx.Services.AddSingleton(new MediaStream(Auth, http));
        Ctx.Services.AddSingleton(new PhotoViewerState());
        Ctx.Services.AddSingleton(new OverlayStack());
        Add(null, "Opening post", kind: "op");
    }

    public HubPostDto Add(Guid? replyTo, string body, HubPersonDto? by = null, bool isNew = false, string kind = "reply")
    {
        var p = new HubPostDto(Guid.NewGuid(), null, by ?? Dedi, body, kind, T0.AddMinutes(++clock), isNew, [], null, null, false, ReplyToId: replyTo);
        Posts.Add(p);
        return p;
    }

    public HubTopicDto Topic() => new(TopicId, "idea", "Shift pickup", "Which time?", "ongoing", T0, null, Me, [Me, Dedi], ["Network", "PPIC"],
        Posts.ToList(), [], [], null, null, null, null, new HubSeenDto(1, 2, []), new HubResolutionDto([], [], null, []), [], false);

    /// Holds every matching request until the returned source is completed.
    public TaskCompletionSource Hold(string method, string pathPart)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        held.Add(((m, p) => m == method && p.Contains(pathPart), gate));
        return gate;
    }

    public HubSession Session()
    {
        var s = new HubSession(Ctx.Services.GetRequiredService<HubApi>(), Auth, Ctx.Services.GetRequiredService<ToastService>(),
            Ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>(), Ctx.JSInterop.JSRuntime, http);
        s.Topic = Topic();
        return s;
    }

    public int Count(string method, string pathPart) => Calls.Count(c => c.Method == method && c.Path.Contains(pathPart));

    public void Dispose() => Ctx.Dispose();

    private sealed class Api(HubUiHarness h) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var method = r.Method.Method;
            var path = r.RequestUri!.PathAndQuery;
            var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            h.Calls.Add((method, path, body));
            foreach (var (match, gate) in h.held.ToList())
                if (match(method, path)) await gate.Task.WaitAsync(ct);

            var topic = $"/api/hub/topics/{h.TopicId}";
            if (path.StartsWith("/api/hub/topics?")) return Ok(new HubListDto([], new HubCountsDto(0, 0, 0, 0)));
            if (path.StartsWith(topic + "/gate")) return Ok(new HubGateDto(false, Dedi, 3, null, null));
            if (path.StartsWith(topic + "/read")) return Ok(true);
            if (path.StartsWith(topic + "/posts"))
            {
                var req = JsonSerializer.Deserialize<CreateHubPostRequest>(body, Json)!;
                h.Add(req.ParentId, req.Body ?? "", Me);
                return Ok(h.Topic());
            }
            if (path.StartsWith(topic + "/members")) return Ok(h.Topic() with { People = [Me, Dedi, Lina] });
            if (path.StartsWith(topic)) return h.Removed ? Fail(HttpStatusCode.NotFound, "not_found") : Ok(h.Topic());
            if (path.StartsWith("/api/hub/directory")) return Ok(new HubDirectoryDto([Lina], []));
            if (path.Contains("badge")) return Ok(new Dictionary<string, int>());
            return Ok(Array.Empty<object>());
        }

        private static HttpResponseMessage Ok(object value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, value.GetType(), Json), Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Fail(HttpStatusCode status, string code) =>
            new(status) { Content = new StringContent($"{{\"code\":\"{code}\",\"message\":\"No.\"}}", Encoding.UTF8, "application/json") };
    }
}
