using Bunit;
using IPop.Web.Components;
using IPop.Web.Components.Admin;
using IPop.Web.Components.News;
using IPop.Web.Components.Phone.News;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Item 241 (BIGIS 229): the News client keys "user" audiences by user id and tells two people with
/// the same name apart by email or site. It never shows a NIK and never looks a person up by NIK.
public class NewsNikPrivacyUiTests
{
    private static readonly Guid BudiS = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid BudiK = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string SecretNik = "NIKSECRET777";

    private static MemberSearchRow Row(Guid id, string email, string site) =>
        new(SecretNik, "Budi Santoso", "Secret Position", "ICT", id, email, site);

    private static NewsDetailDto Detail(IReadOnlyList<NewsTargetDto> targets, string type = "news") =>
        PhoneNewsTests.Detail(type) with { AuthorNik = "", Targets = targets, CanEdit = true };

    private sealed class Api : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Paths.Add(req.RequestUri!.PathAndQuery);
            object body = req.RequestUri.AbsolutePath.EndsWith("news-videos") ? new List<NewsVideoAdminDto>() : new { };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = System.Net.Http.Json.JsonContent.Create(body) });
        }
    }

    private static (BunitContext Ctx, Api Api) Context()
    {
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton<ToastService>(); ctx.Services.AddSingleton<ConfirmService>();
        ctx.Services.AddSingleton<PeopleLinks>(); ctx.Services.AddSingleton<PhotoViewerState>();
        ctx.Services.AddSingleton<OverlayStack>();
        return (ctx, api);
    }

    [Fact]
    public void Reader_audience_shows_names_with_email_for_twins_and_no_nik_lookup()
    {
        var (ctx, api) = Context();
        using var _ = ctx;
        var cut = ctx.Render<NewsDetailDrawer>(p => p.Add(x => x.Detail, Detail([
            new("user", BudiS.ToString(), "Budi Santoso", "budi.s@t.co"),
            new("user", BudiK.ToString(), "Budi Santoso", "budi.k@t.co")])));

        var audience = cut.Find(".reader-audience").TextContent;
        Assert.Contains("Budi Santoso (budi.s@t.co)", audience);
        Assert.Contains("Budi Santoso (budi.k@t.co)", audience);
        Assert.DoesNotContain(SecretNik, cut.Markup);
        // The server already named them: no per-person lookup (that used to go out by NIK).
        Assert.DoesNotContain(api.Paths, p => p.Contains("/api/chat/users/"));
    }

    [Fact]
    public void Author_and_ack_avatars_are_keyed_by_user_id_never_nik()
    {
        var (ctx, api) = Context();
        using var _ = ctx;
        var detail = Detail([]) with { AuthorNik = SecretNik };
        var cut = ctx.Render<NewsDetailDrawer>(p => p.Add(x => x.Detail, detail));
        var avatar = cut.FindComponents<PersonAvatar>().First();
        Assert.Equal(detail.AuthorId, avatar.Instance.UserId);
        Assert.Null(avatar.Instance.Nik);
        Assert.All(cut.FindComponents<PersonAvatar>(), a => Assert.Null(a.Instance.Nik));
        Assert.DoesNotContain(SecretNik, cut.Markup);
        Assert.DoesNotContain(api.Paths, p => p.Contains(SecretNik));
    }

    [Fact]
    public void Reader_audience_without_twins_shows_just_the_name()
    {
        var (ctx, _) = Context();
        using var __ = ctx;
        var cut = ctx.Render<NewsDetailDrawer>(p => p.Add(x => x.Detail, Detail([
            new("user", BudiS.ToString(), "Budi Santoso", "budi.s@t.co")])));
        Assert.Equal("Budi Santoso", cut.Find(".reader-audience").TextContent.Trim());
    }

    [Fact]
    public async Task Editor_drawer_picks_people_by_user_id_and_labels_twins_by_email()
    {
        var (ctx, _) = Context();
        using var __ = ctx;
        NewsSaveRequest? saved = null;
        var cut = ctx.Render<NewsEditorDrawer>(p => p.Add(x => x.IsEdit, true)
            .Add(x => x.Detail, Detail([new("user", BudiS.ToString(), "Budi Santoso", "budi.s@t.co")]))
            .Add(x => x.OnSave, (NewsSaveRequest r) => saved = r));

        var kind = cut.FindComponents<AppSelect>().First(c => c.Instance.Label == "Target type");
        await cut.InvokeAsync(() => kind.Instance.ValueChanged.InvokeAsync("user"));
        var picker = cut.FindComponent<AppMemberPicker>();
        await cut.InvokeAsync(() => picker.Instance.ValueChanged.InvokeAsync(Row(BudiK, "budi.k@t.co", "Karawang")));

        var chips = cut.FindAll(".tag-target-chip").Select(c => c.TextContent.Trim()).ToList();
        Assert.Contains(chips, c => c.Contains("Budi Santoso (budi.s@t.co)"));
        Assert.Contains(chips, c => c.Contains("Budi Santoso (budi.k@t.co)"));
        Assert.DoesNotContain(SecretNik, cut.Markup);
        Assert.DoesNotContain("Secret Position", cut.Markup);

        cut.FindAll("button").First(b => b.TextContent.Contains("Save changes")).Click();
        Assert.NotNull(saved);
        Assert.Equal([BudiS.ToString("D"), BudiK.ToString("D")], saved!.Targets.Select(t => t.Value).ToList());
        Assert.DoesNotContain(saved.Targets, t => t.Value == SecretNik);
    }

    [Fact]
    public async Task Phone_condolence_colleague_is_passed_on_as_user_id()
    {
        var (ctx, _) = Context();
        using var __ = ctx;
        Guid? chosen = null;
        var cut = ctx.Render<NewsArticlePhone>(p => p.Add(x => x.Detail, Detail([], "condolence"))
            .Add(x => x.OnCondolencePerson, (Guid key) => chosen = key));
        cut.Find("button[data-action=condolence]").Click();
        var picker = cut.FindComponent<AppMemberPicker>();
        await cut.InvokeAsync(() => picker.Instance.ValueChanged.InvokeAsync(Row(BudiK, "budi.k@t.co", "Karawang")));
        Assert.Equal(BudiK, chosen);
    }

    [Fact]
    public async Task Admin_announcement_audience_uses_user_id_and_name_not_nik()
    {
        var (ctx, _) = Context();
        using var __ = ctx;
        var cut = ctx.Render<AdminAnnouncements>();
        var kind = cut.FindComponents<AppSelect>().First(c => c.Instance.Label == "Target type");
        await cut.InvokeAsync(() => kind.Instance.ValueChanged.InvokeAsync("user"));
        var picker = cut.FindComponent<AppMemberPicker>();
        await cut.InvokeAsync(() => picker.Instance.ValueChanged.InvokeAsync(Row(BudiS, "budi.s@t.co", "Sepanjang")));
        await cut.InvokeAsync(() => picker.Instance.ValueChanged.InvokeAsync(Row(BudiK, "budi.k@t.co", "Karawang")));

        var chips = cut.FindAll(".tag-target-chip").Select(c => c.TextContent.Trim()).ToList();
        Assert.Equal(2, chips.Count);
        Assert.Contains(chips, c => c.Contains("Budi Santoso (budi.s@t.co)"));
        Assert.DoesNotContain("NIK", cut.Find(".adm-an-chips").TextContent);
        Assert.DoesNotContain(SecretNik, cut.Markup);
    }

    [Fact]
    public void Twin_helper_only_adds_a_hint_for_repeated_names()
    {
        var twins = NewsUiHelper.TwinNames(["Budi Santoso", "budi santoso ", "Ani"]);
        Assert.Equal("Budi Santoso (a@t.co)", NewsUiHelper.PersonLabel("Budi Santoso", "a@t.co", twins));
        Assert.Equal("Ani", NewsUiHelper.PersonLabel("Ani", "ani@t.co", twins));
        Assert.Equal("Karawang", NewsUiHelper.Hint("", "Karawang"));
        Assert.Equal("x@t.co", NewsUiHelper.Hint("x@t.co", "Karawang"));
    }

    [Fact]
    public void Composer_audience_code_keys_people_by_user_id()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "IPop.Web"))) dir = Path.GetDirectoryName(dir);
        var pages = Path.Combine(dir!, "src", "IPop.Web", "Pages");
        var audience = File.ReadAllText(Path.Combine(pages, "NewsCompose.Audience.cs"));
        Assert.Contains("r.UserId is not { } id", audience);
        Assert.DoesNotContain("r.Nik", audience);
        // The 1514-line page was split; every part stays under the 800-line limit.
        foreach (var f in Directory.GetFiles(pages, "NewsCompose*"))
            Assert.True(File.ReadAllLines(f).Length <= 800, $"{Path.GetFileName(f)} is over 800 lines");
    }
}
