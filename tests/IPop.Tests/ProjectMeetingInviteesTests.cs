using System.Net;
using System.Text;
using Bunit;
using IPop.Web.Components.Projects;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// Projects "Schedule meeting": the people come as user ids and travel to Calendar as per-tab tokens that
/// resolve to user ids, so no NIK (own or anyone else's) is read or put in the address.
public class ProjectMeetingInviteesTests
{
    private sealed class Api(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<string> Paths = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Paths.Add(r.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static (AuthState Auth, Api Api) Setup(HttpStatusCode status, string body)
    {
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api(status, body);
        return (new AuthState(new HttpClient(api) { BaseAddress = new("http://localhost/") }, ctx.JSInterop.JSRuntime), api);
    }

    [Fact]
    public async Task Member_ids_fill_the_form_link_without_any_nik()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var project = Guid.NewGuid(); var task = Guid.NewGuid();
        var (auth, api) = Setup(HttpStatusCode.OK, $"[\"{a}\",\"{b}\",\"{Guid.Empty}\"]");

        var ids = await ProjectMeetingInvitees.GetAsync(auth, project, task);

        Assert.Equal($"/api/projects/{project}/meeting-invitees?taskId={task}", Assert.Single(api.Paths));
        Assert.Equal([a.ToString("D"), b.ToString("D")], ids);

        var people = new PeopleLinks();
        var url = new CalendarLinks(people).NewMeeting("Kickoff", ids, from: "From project X");
        var q = System.Web.HttpUtility.ParseQueryString(new Uri("https://ipop.test" + url).Query);
        Assert.Equal([a, b], people.UserIds(q["people"]));          // Calendar reads user ids, not NIKs
        Assert.DoesNotContain(a.ToString(), url);                    // and the address only holds tokens
    }

    [Fact]
    public async Task A_failed_call_opens_the_form_without_people()
    {
        var (auth, _) = Setup(HttpStatusCode.NotFound, """{"code":"project_not_found"}""");
        Assert.Empty(await ProjectMeetingInvitees.GetAsync(auth, Guid.NewGuid()));
    }
}
