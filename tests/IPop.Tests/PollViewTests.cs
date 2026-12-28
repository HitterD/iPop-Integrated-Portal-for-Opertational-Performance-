using System.Net;
using System.Text.Json;
using Bunit;
using IPop.Web.Components.Chat;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The poll card against the real AuthState + HTTP: the server now sends voter ids (and rewrites old NIK votes to ids), older rows and
/// servers still hold NIKs, so "I voted", vote, switch and cancel must work for BOTH forms. Real clicks, real POST body.
public class PollViewTests
{
    private static readonly Guid Me = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string MyNik = "ME-9";

    private sealed class Api : HttpMessageHandler
    {
        public readonly List<(string Url, string Body)> Posts = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Posts.Add((r.RequestUri!.AbsolutePath, r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private static (IRenderedComponent<PollView> Cut, Api Api) Render(string votes, string nik = MyNik, bool multiple = false)
    {
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api();
        var http = new HttpClient(api) { BaseAddress = new("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty("Me")!.SetValue(auth, new DirectoryEmployeeDto(nik, "Me", null, null, null, null, null, null, "", null, null, "on", UserId: Me));
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new ChatState(auth, http));
        var json = $$"""{"Question":"Lunch?","Options":["Rice","Noodles","Soup"],"AllowMultiple":{{(multiple ? "true" : "false")}},"Votes":{{votes}}}""";
        return (ctx.Render<PollView>(p => p.Add(c => c.PollJson, json).Add(c => c.MessageId, Guid.NewGuid())), api);
    }

    private static string[] Ticks(IRenderedComponent<PollView> cut) => cut.FindAll(".poll-opt").Select(o => o.ClassList.Contains("voted") ? "x" : "-").ToArray();
    private static string[] Counts(IRenderedComponent<PollView> cut) => cut.FindAll(".poll-opt-pct").Select(o => o.TextContent.Split('(')[1].Split(')')[0].Trim()).ToArray();

    [Theory]
    [InlineData("""{"0":["11111111-1111-1111-1111-111111111111"]}""")]     // current: user id
    [InlineData("""{"0":["ME-9"]}""")]                                    // old row / old server: NIK
    [InlineData("""{"0":["me-9"]}""")]                                    // NIK in another case
    public void My_vote_shows_as_ticked_whichever_form_the_row_holds(string votes)
    {
        var (cut, _) = Render(votes);
        Assert.Equal(["x", "-", "-"], Ticks(cut));
        Assert.Equal(["1", "0", "0"], Counts(cut));
    }

    [Fact]
    public void Somebody_elses_vote_is_not_mine_and_an_empty_poll_has_no_tick()
    {
        Assert.Equal(["-", "-", "-"], Ticks(Render($$"""{"0":["{{Other}}"],"1":["OTHER-1"]}""").Cut));
        Assert.Equal(["-", "-", "-"], Ticks(Render("{}").Cut));
    }

    [Theory]
    [InlineData("""{"0":["11111111-1111-1111-1111-111111111111"]}""")]
    [InlineData("""{"0":["ME-9"]}""")]
    public async Task Clicking_my_chosen_option_cancels_it_and_never_adds_a_second_vote(string votes)
    {
        var (cut, api) = Render(votes);
        cut.FindAll(".poll-opt")[0].Click();
        await cut.WaitForAssertionAsync(() => Assert.Single(api.Posts));
        Assert.Equal(["-", "-", "-"], Ticks(cut));
        Assert.Equal(["0", "0", "0"], Counts(cut));
        using var body = JsonDocument.Parse(api.Posts[0].Body);
        Assert.Equal(0, body.RootElement.GetProperty("optionIndex").GetInt32());   // the server toggles the same option off
    }

    [Theory]
    [InlineData("""{"0":["11111111-1111-1111-1111-111111111111"]}""")]
    [InlineData("""{"0":["ME-9"]}""")]
    public async Task Choosing_another_option_moves_my_vote_in_a_single_choice_poll(string votes)
    {
        var (cut, api) = Render(votes);
        cut.FindAll(".poll-opt")[2].Click();
        await cut.WaitForAssertionAsync(() => Assert.Single(api.Posts));
        Assert.Equal(["-", "-", "x"], Ticks(cut));
        Assert.Equal(["0", "0", "1"], Counts(cut));
    }

    [Fact]
    public async Task A_new_vote_ticks_and_counts_once_and_a_second_click_cancels_it()
    {
        var (cut, api) = Render($$"""{"1":["{{Other}}"]}""");
        cut.FindAll(".poll-opt")[0].Click();
        await cut.WaitForAssertionAsync(() => Assert.Single(api.Posts));
        Assert.Equal(["x", "-", "-"], Ticks(cut));
        Assert.Equal(["1", "1", "0"], Counts(cut));
        cut.FindAll(".poll-opt")[0].Click();
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, api.Posts.Count));
        Assert.Equal(["-", "-", "-"], Ticks(cut));
        Assert.Equal(["0", "1", "0"], Counts(cut));
    }

    [Fact]
    public async Task Multiple_choice_keeps_other_ticks_and_cancels_only_the_clicked_one_for_either_form()
    {
        var (cut, api) = Render($$"""{"0":["ME-9"],"1":["{{Me}}"]}""", multiple: true);
        Assert.Equal(["x", "x", "-"], Ticks(cut));
        cut.FindAll(".poll-opt")[0].Click();
        await cut.WaitForAssertionAsync(() => Assert.Single(api.Posts));
        Assert.Equal(["-", "x", "-"], Ticks(cut));
    }

    [Fact]
    public void A_viewer_without_a_NIK_claim_is_recognised_by_the_user_id_alone()
    {
        var (cut, _) = Render($$"""{"2":["{{Me}}"]}""", nik: "");
        Assert.Equal(["-", "-", "x"], Ticks(cut));
    }
}
