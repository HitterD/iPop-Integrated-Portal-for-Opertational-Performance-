using System.Net;
using Bunit;
using IPop.Web.Components;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Item 230 step C2, client side: with the server sending a non-admin no NIK (Nik "" / ManagerNik null), the Directory
/// selection, bulk actions, profile links and the contact card run on the user id (Employee.Key). Every receiver on main
/// (Chat ?p= and ?new=group, Mail ?to=, Calendar ?people=, POST /api/calls) takes a user id.
[Collection("AvatarPhotos")]
public class DirectoryNikContractUiTests : IDisposable
{
    private static readonly Guid Jane = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Boss = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private static readonly Guid Me = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    public DirectoryNikContractUiTests() => AvatarPhotos.Clear();
    public void Dispose() { AvatarPhotos.LegacyLoader = null; AvatarPhotos.Clear(); }

    /// A Directory row as a non-admin now receives it: no NIK, no manager NIK, no position.
    private static Employee NoNik() => new("Jane Smith", "—", "", "1204", "Office", "ICT", "ict", "Sepanjang", "sja", "Mary",
        "jane@example.invalid", "on", "#123528", UserId: Jane, ManagerId: Boss);

    private sealed class Server : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery} {body}".Trim());
            var path = request.RequestUri!.AbsolutePath;
            var reply = path.StartsWith("/api/chat/users/")
                ? $"{{\"nik\":\"\",\"name\":\"Jane\",\"email\":\"\",\"status\":\"on\",\"userId\":\"{Jane}\"}}"
                : request.Method == HttpMethod.Get ? "[]" : "{}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) };
        }
    }

    private static (BunitContext ctx, Server server) Context()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var server = new Server();
        var http = new HttpClient(server) { BaseAddress = new Uri("https://api.test") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth,
            new DirectoryEmployeeDto("ME-NIK", "Me", null, null, null, null, null, null, "", null, null, "on", UserId: Me));
        var links = new PeopleLinks();
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(links);
        ctx.Services.AddSingleton(new CalendarLinks(links));
        ctx.Services.AddSingleton(new FavoriteContacts(ctx.JSInterop.JSRuntime, auth));
        ctx.Services.AddSingleton(new CallState(auth, http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddSingleton<PhotoViewerState>();
        return (ctx, server);
    }

    private static string Query(string uri, string key) =>
        System.Web.HttpUtility.ParseQueryString(new Uri(uri).Query)[key] ?? "";

    [Fact]
    public void Employee_key_is_the_user_id_when_the_server_sends_no_nik()
    {
        var p = NoNik();
        Assert.Equal(Jane.ToString("D"), p.Key);
        Assert.Equal("", p.Nik);
    }

    [Fact]
    public async Task Contact_card_chats_and_mails_by_user_id_when_the_row_has_no_nik()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var links = ctx.Services.GetRequiredService<PeopleLinks>();
        var nav = ctx.Services.GetRequiredService<NavigationManager>();

        var card = ctx.Render<ContactCard>(p => p.Add(x => x.Person, NoNik()));
        await card.InvokeAsync(() => card.Find("button[aria-label='Message']").Click());
        Assert.StartsWith("http://localhost/chat?p=", nav.Uri);
        Assert.Equal(Jane, links.UserId(Query(nav.Uri, "p")));
        await card.InvokeAsync(() => card.Find("button[aria-label='Mail']").Click());
        Assert.StartsWith("http://localhost/mail?to=", nav.Uri);
        Assert.Equal(Jane, links.UserId(Query(nav.Uri, "to")));

        card = ctx.Render<ContactCard>(p => p.Add(x => x.Person, NoNik()));
        var meeting = card.FindAll("a").Select(a => a.GetAttribute("href") ?? "").Single(h => h.StartsWith("/calendar?new=1"));
        Assert.Equal([Jane], links.UserIds(Query("https://x" + meeting, "people")));
    }

    [Fact]
    public void Contact_card_from_a_chat_nik_never_looks_the_user_id_up()
    {
        // Item 277: Chat B2 (#120) always sends the UserId, so the NIK-only lookup through /api/chat/users/{nik} is gone.
        var (ctx, server) = Context();
        using var _ctx = ctx;
        var chatPerson = NoNik() with { Nik = "OTHER-NIK", UserId = null, ManagerId = null };
        var card = ctx.Render<ContactCard>(p => p.Add(x => x.Person, chatPerson));
        Assert.Empty(card.FindAll("button.inset-action-row"));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void Member_fetch_returns_user_ids_when_rows_have_no_nik()
    {
        var row = new DirectoryEmployeeDto("", "Jane", null, null, null, null, null, null, "", null, null, "on", UserId: Jane);
        var legacy = new DirectoryEmployeeDto("OLD-NIK", "Old", null, null, null, null, null, null, "", null, null, "on");
        var blank = new DirectoryEmployeeDto("", "Nobody", null, null, null, null, null, null, "", null, null, "on");
        var keys = DirectoryMemberFetch.LoadAsync(_ => Task.FromResult<DirectoryPageDto?>(new(3, 1, 3, [row, legacy, blank])), () => true).Result;
        Assert.Equal([Jane.ToString("D"), "OLD-NIK"], keys);
    }

    [Fact]
    public void People_picker_multi_select_tells_rows_without_nik_apart_by_user_id()
    {
        var a = new MemberSearchRow("", "Budi", null, "ICT", Jane);
        var b = new MemberSearchRow("", "Budi", null, "HR", Boss);
        Assert.False(a.Is(b));
        Assert.True(a.Is(a with { Department = "x" }));
    }

    private static string Web(params string[] parts) =>
        Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "IPop.Web", .. parts]);

    [Fact]
    public void Directory_bulk_actions_and_links_use_employee_key_not_the_nik()
    {
        var razor = File.ReadAllText(Web("Pages", "Directory.razor"));
        Assert.DoesNotContain(".Nik", razor);
        Assert.Contains("OpenChatWith(p.Key)", razor);
        Assert.Contains("CallPerson(p, ", razor);   // rows call through the offline question
        Assert.Contains("OpenMailWith(person.Key)", razor);
        Assert.Contains("MeetingUrl(person)", razor);
        // The row menu and the offline-call question act by the same key.
        var desktop = File.ReadAllText(Web("Pages", "Directory.Desktop.cs"));
        Assert.DoesNotContain(".Nik", desktop);
        Assert.Contains("OpenMailWith(person.Key)", desktop);
        Assert.Contains("StartCallWith(person.Key)", desktop);
        Assert.Contains("MeetingUrl(person)", desktop);
        Assert.Contains("userIds: ids", desktop);

        var selection = File.ReadAllText(Web("Pages", "Directory.Selection.cs"));
        Assert.DoesNotContain("SelectedNiks", selection);
        Assert.Contains("members={PLinks.Tokens(SelectedKeys.Where(k => !IsMe(k)))}", selection);
        Assert.Contains("/mail?to={PLinks.Tokens(SelectedKeys)}", selection);
        Assert.Contains("CalLinks.NewMeeting(userIds: [id]", selection);

        var profile = File.ReadAllText(Web("Pages", "EmployeeProfile.razor"));
        foreach (var gone in new[] { "PLinks.Chat(person.Nik)", "PLinks.Mail(person.Nik)", "CallSvc.CreateAsync(person.Nik)", "niks: [person.Nik], from:" })
            Assert.DoesNotContain(gone, profile);
        Assert.Contains("CalLinks.NewMeeting(userIds: [id]", profile);

        var card = File.ReadAllText(Web("Components", "ContactCard.razor"));
        Assert.Contains("CallSvc.CreateAsync(Person.Key)", card);
        Assert.DoesNotContain("PLinks.Chat(Person.Nik)", card);

        foreach (var file in new[] { Web("Components", "Admin", "AdminApproval.razor"), Web("Components", "Admin", "AdminApprovalPanel.razor") })
            Assert.All(File.ReadLines(file).Where(l => l.Contains("<AppMemberPicker")), l => Assert.Contains("AdminMode=\"true\"", l));

        foreach (var file in System.IO.Directory.GetFiles(Web("Pages"), "Directory*").Append(Web("Pages", "EmployeeProfile.razor")))
            Assert.True(File.ReadLines(file).Count() <= 800, $"{Path.GetFileName(file)} is over 800 lines");
    }
}
