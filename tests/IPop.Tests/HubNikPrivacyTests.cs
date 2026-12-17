using System.Text.Json;
using Bunit;
using IPop.Application.Hub;
using IPop.Infrastructure.Hub;
using IPop.Web.Components.HubUi;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Office rule (owner, 2026-12-17): NIK is for admins only, and people are told apart by user id (item 229 step C).
/// Nothing the Hub sends to a client carries a NIK, and every Hub avatar is drawn from the user id.
[Collection("AvatarPhotos")]
public class HubNikPrivacyTests : IDisposable
{
    private const string Mark = "NIKSECRET";

    public void Dispose() => AvatarPhotos.Clear();

    private static HubWorld World()
    {
        var w = HubWorld.Make();
        foreach (var u in new[] { w.Rina, w.Dedi, w.Yuli, w.Head, w.Lina }) u.Nik = $"{Mark}-{u.Nik}";
        w.T.Db.SaveChanges();
        return w;
    }

    private static string Json(object o) => JsonSerializer.Serialize(o);

    [Fact]
    public async Task Topic_list_pickers_and_gate_carry_user_ids_and_no_nik()
    {
        var w = World();
        var (topic, _) = await w.WithReplyAsync(w.Dedi.Id, "Stock lasts until March.", w.Rina.Id);
        await w.AddPointAsync(topic.Id, pic: w.Dedi.Id);

        var full = (await w.Hub.GetAsync(w.Rina.Id, topic.Id, false, default)).Value!;
        var list = await w.Hub.ListAsync(w.Rina.Id, "all", null, default);
        var dir = await w.People.DirectoryAsync(w.Rina.Id, "Dedi", default);
        var suggested = await w.People.SuggestedAsync(w.Rina.Id, default);
        var dept = await w.People.DepartmentPeopleAsync(w.Dedi.DepartmentId!.Value, default);
        var gate = (await w.People.GateAsync(w.Lina.Id, topic.Id, default)).Value!;

        foreach (var payload in new object[] { full, list, dir, suggested, dept, gate })
            Assert.DoesNotContain(Mark, Json(payload));

        // The ids are what the client draws avatars from.
        Assert.Contains(full.People, p => p.Id == w.Dedi.Id);
        Assert.Equal(w.Dedi.Id, Assert.Single(dir.People).Id);
        Assert.Equal(w.Rina.Id, gate.StartedBy.Id);
    }

    [Fact]
    public async Task Share_to_Chat_gets_the_other_persons_user_id_of_my_direct_chats_only()
    {
        var w = World();
        var db = w.T;
        var mine = db.AddRoom("dm"); db.AddMember(mine.Id, w.Rina.Id); db.AddMember(mine.Id, w.Dedi.Id);
        var group = db.AddRoom("group", "Team"); db.AddMember(group.Id, w.Rina.Id); db.AddMember(group.Id, w.Yuli.Id);
        var theirs = db.AddRoom("dm"); db.AddMember(theirs.Id, w.Dedi.Id); db.AddMember(theirs.Id, w.Lina.Id);
        var left = db.AddRoom("dm"); db.AddMember(left.Id, w.Rina.Id); db.AddMember(left.Id, w.Yuli.Id, leftAt: DateTime.UtcNow);

        var map = await w.People.DmRecipientsAsync(w.Rina.Id, [mine.Id, group.Id, theirs.Id, left.Id, Guid.NewGuid()], default);

        Assert.Equal(w.Dedi.Id, Assert.Single(map).Value);
        Assert.Equal(mine.Id, map.Keys.Single());
        Assert.DoesNotContain(Mark, Json(map));
        Assert.Empty(await w.People.DmRecipientsAsync(w.Rina.Id, [], default));
    }

    [Fact]
    public void A_Hub_avatar_is_drawn_from_the_user_id_not_from_a_photo_url_or_NIK()
    {
        var id = Guid.NewGuid();
        AvatarPhotos.Set(new Uri("http://api.test/"), new Dictionary<string, string> { [AvatarPhotos.Key(id)] = "ph1" });
        using var ctx = new BunitContext();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();

        // PhotoUrl is still sent for older cached clients, but the avatar ignores it and reads the id map.
        var cut = ctx.Render<HubStack>(p => p.Add(a => a.People, [new HubPersonDto(id, "Dedi Prakoso", "PPIC", "/api/photos/stale")]));

        var style = cut.Find(".pav").GetAttribute("style")!;
        Assert.Contains("http://api.test/api/photos/ph1", style);
        Assert.DoesNotContain("stale", style);
    }

    [Fact]
    public void No_Hub_screen_draws_an_avatar_from_a_NIK_or_a_photo_URL()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        var ui = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("repo root not found"), "src", "IPop.Web", "Components", "HubUi");
        var offenders = Directory.EnumerateFiles(ui, "*.razor")
            .SelectMany(f => File.ReadAllLines(f).Select((l, i) => (File: Path.GetFileName(f), Line: i + 1, Text: l)))
            .Where(x => x.Text.Contains("<PersonAvatar") && (x.Text.Contains(" Nik=") || x.Text.Contains(" Photo=")))
            .Select(x => $"{x.File}:{x.Line}")
            .ToList();
        Assert.Empty(offenders);
    }
}
