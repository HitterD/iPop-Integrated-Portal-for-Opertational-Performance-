using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPop.Api.Endpoints;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static IPop.Tests.NasConnect.OnlyOfficeAccountTests;

namespace IPop.Tests.NasConnect;

/// The edits of an ONLYOFFICE save that did not reach the NAS: who hears about it, who may download the copy, and how
/// long it stays. Real endpoints with a fake DSM and a fake Document Server on 127.0.0.1.
public class KeptEditTests
{
    private const string Url = "/api/onlyoffice/kept-edits";

    /// A document from /home whose last save is refused because the user moved to another account.
    private static async Task<(Office O, JsonElement Doc, KeptEditDto Item)> RefusedAsync()
    {
        var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me));
        return (o, doc, Assert.Single(await ListAsync(o, o.S.Me)));
    }

    private static async Task<List<KeptEditDto>> ListAsync(Office o, Guid user)
    {
        o.Be(user);
        return (await o.Http.GetFromJsonAsync<List<KeptEditDto>>(Url))!;
    }

    private static async Task<KeptEditDto> GetAsync(Office o, Guid id) => (await o.Http.GetFromJsonAsync<KeptEditDto>($"{Url}/{id}"))!;

    private static async Task<(HttpStatusCode Status, string Code)> DownloadCodeAsync(Office o, Guid id)
    {
        var res = await o.Http.GetAsync($"{Url}/{id}/download");
        return (res.StatusCode, (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()!);
    }

    private static async Task ChangeAsync(Office o, Action<KeptEdit> change)
    {
        await using var db = o.S.H.Tdb.Verify();
        change(await db.KeptEdits.SingleAsync());
        await db.SaveChangesAsync();
    }

    private static Task<int> CleanAsync(Office o) =>
        new KeptEditCleanupWorker(o.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<KeptEditCleanupWorker>.Instance).RunOnceAsync(default);

    [Fact]
    public async Task The_editor_downloads_the_copy_without_touching_the_nas()
    {
        var (o, _, item) = await RefusedAsync();
        await using var __ = o;
        Assert.Equal(("a.docx", "spj", "/home", "account_changed", "available", false),
            (item.FileName, item.Server, item.Folder, item.Reason, item.State, item.SharedEdit));
        Assert.InRange(item.ExpiresAt - item.RefusedAt, TimeSpan.FromDays(30) - TimeSpan.FromSeconds(1), TimeSpan.FromDays(31));
        Assert.Equal(new TimeSpan(23, 59, 59), item.ExpiresAt.AddHours(7).TimeOfDay);   // "by 28 Jan" holds until the end of that day, WIB
        var nasCalls = o.S.Calls.Count;

        var res = await o.Http.GetAsync($"{Url}/{item.Id}/download");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(Edited, await res.Content.ReadAsStringAsync());
        Assert.Equal("a.docx", res.Content.Headers.ContentDisposition?.FileName);
        Assert.Contains("no-store", res.Headers.CacheControl?.ToString());
        Assert.Equal(nasCalls, o.S.Calls.Count);
    }

    /// The key of the refused session is stored: the file on the NAS may have another date (so another key) by now.
    [Fact]
    public async Task The_copy_is_found_when_the_document_has_another_key()
    {
        var (o, doc, item) = await RefusedAsync();
        await using var _ = o;
        o.S.Reply = call => call == "List.getinfo"
            ? """{"success":true,"data":{"files":[{"path":"/x","additional":{"size":8,"time":{"mtime":1765009999}}}]}}""" : null;
        await o.S.SignIn("old");
        Assert.NotEqual(Office.Key(doc), Office.Key(await o.OpenAsync(HomeDoc)));

        Assert.Equal(HttpStatusCode.OK, (await o.Http.GetAsync($"{Url}/{item.Id}/download")).StatusCode);
    }

    [Fact]
    public async Task Someone_else_gets_nothing()
    {
        var (o, _, item) = await RefusedAsync();
        await using var __ = o;

        Assert.Empty(await ListAsync(o, o.Colleague));
        Assert.Equal(HttpStatusCode.NotFound, (await o.Http.GetAsync($"{Url}/{item.Id}")).StatusCode);
        Assert.Equal((HttpStatusCode.NotFound, "not_found"), await DownloadCodeAsync(o, item.Id));
        Assert.DoesNotContain(o.Pushes.Sent, p => p.Event == RealtimeEvents.EditsKept && p.Nik != "99701");
    }

    /// A long session: the header would be too long, so the Document Server signs it with an empty history and only the token in
    /// the body names everyone. The body counts only when it is signed and about the same callback.
    [Theory]
    [InlineData("signed", true)]
    [InlineData("not signed", false)]
    [InlineData("other secret", false)]
    [InlineData("other document", false)]
    [InlineData("other status", false)]
    public async Task Everyone_who_typed_is_known_from_the_signed_body_when_the_header_is_shortened(string body, bool known)
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");
        var (key, life) = (Office.Key(doc), TimeSpan.FromMinutes(5));
        JsonObject Callback(string k, int status, params Guid[] typed) => new()
        {
            ["status"] = status, ["key"] = k, ["url"] = "http://docs/cache/files/data/output.docx", ["users"] = new JsonArray(o.Colleague.ToString()),
            ["history"] = typed.Length == 0 ? new JsonObject() : new JsonObject { ["changes"] =
                new JsonArray(typed.Select(t => (JsonNode)new JsonObject { ["user"] = new JsonObject { ["id"] = t.ToString() } }).ToArray()) },
        };
        var full = Callback(body == "other document" ? "another-key" : key, body == "other status" ? 6 : 2, o.S.Me, o.Colleague);
        var token = OnlyOfficeJwt.Sign(full, body == "other secret" ? "another-secret-another-secret-another" : Secret, DateTimeOffset.UtcNow, life);
        if (body != "not signed") full["token"] = token;
        using var req = new HttpRequestMessage(HttpMethod.Post, Office.CallbackUrl(doc)) { Content = JsonContent.Create(full) };
        req.Headers.Authorization = new("Bearer", OnlyOfficeJwt.Sign(new JsonObject { ["payload"] = Callback(key, 2) }, Secret, DateTimeOffset.UtcNow, life));

        Assert.Equal(HttpStatusCode.OK, (await o.Http.SendAsync(req)).StatusCode);

        foreach (var editor in new[] { o.S.Me, o.Colleague }) Assert.Equal(known ? 1 : 0, (await ListAsync(o, editor)).Count);
    }

    /// Someone else opens the document from the copy, may press Save, and closes it: that does not make the edits theirs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Opening_the_copy_gives_no_right_to_download_it(bool pressedSave)
    {
        var (o, doc, item) = await RefusedAsync();
        await using var _ = o;
        await ChangeAsync(o, k => k.RefusedAt = DateTime.UtcNow.AddDays(-20));
        o.Pushes.Sent.Clear();

        if (pressedSave) Assert.False(await o.SaveAsync(doc, 6, o.Colleague));
        Assert.False(await o.SaveAsync(doc, 2, o.Colleague));

        Assert.Empty(await ListAsync(o, o.Colleague));
        Assert.Equal((HttpStatusCode.NotFound, "not_found"), await DownloadCodeAsync(o, item.Id));
        Assert.DoesNotContain(o.Pushes.Sent, p => p.Event == RealtimeEvents.EditsKept && (p.Nik != "99701" || ((KeptEditDto)p.Payload!).State != "editing"));
        var mine = Assert.Single(await ListAsync(o, o.S.Me));
        Assert.Equal((item.Id, "available", false), (mine.Id, mine.State, mine.SharedEdit));
        Assert.True(mine.RefusedAt > DateTime.UtcNow.AddMinutes(-5));   // the copy is new, so its 30 days start again
    }

    [Fact]
    public async Task Nothing_is_remembered_when_nobody_typed()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");
        Assert.False(await o.SaveAsync(doc, 2));
        Assert.Empty(await ListAsync(o, o.S.Me));
    }

    /// The API was restarting when the document was closed.
    [Theory]
    [InlineData("")]
    [InlineData("/download")]
    public async Task A_copy_is_found_when_the_callback_on_closing_was_lost(string call)
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");
        Assert.False(await o.SaveAsync(doc, 6, o.S.Me));
        var item = Assert.Single(await ListAsync(o, o.S.Me));
        Assert.Equal("editing", (await GetAsync(o, item.Id)).State);
        o.Copies[Office.Key(doc)] = Edited;

        for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.OK, (await o.Http.GetAsync($"{Url}/{item.Id}{call}")).StatusCode);

        Assert.Equal("available", Assert.Single(await ListAsync(o, o.S.Me)).State);
        Assert.Equal(["editing", "available"], o.Pushes.Sent.Where(p => p.Event == RealtimeEvents.EditsKept).Select(p => ((KeptEditDto)p.Payload!).State));
    }

    /// The page of the last Save has to know, also when the document was opened from a copy or by someone who typed nothing.
    [Fact]
    public async Task Whoever_pressed_save_is_told_whether_it_reached_the_nas()
    {
        var (o, doc, item) = await RefusedAsync();
        await using var _ = o;
        (string, string, object?)[] Told() => o.Pushes.Sent.Select(p => (p.Nik, p.Event, p.Payload is KeptEditDto k ? k.State : p.Payload!.GetType().GetProperty("saved")?.GetValue(p.Payload))).ToArray();
        o.Pushes.Sent.Clear();
        Assert.False(await o.SaveAsync(doc, 6, o.Colleague));
        Assert.Equal([("99701", RealtimeEvents.EditsKept, "editing"), ("99702", RealtimeEvents.DocumentSave, (object?)false)], Told());
        Assert.Equal("available", (await ListAsync(o, o.S.Me)).Single().State);   // the earlier copy is still there

        o.Pushes.Sent.Clear();
        await o.S.SignIn("old");
        Assert.True(await o.SaveAsync(doc, 6, o.S.Me));
        Assert.Contains(("99701", RealtimeEvents.DocumentSave, (object?)true), Told());
        Assert.True(await o.SaveAsync(doc, 2, o.S.Me));
        Assert.Equal("saved", Assert.IsType<KeptEditDto>(o.Pushes.Sent[^1].Payload).State);
        Assert.Equal(item.Id, ((KeptEditDto)o.Pushes.Sent[^1].Payload!).Id);
    }

    [Fact]
    public async Task Downloaded_is_remembered_per_person_until_there_is_a_newer_copy()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me, o.Colleague));
        var id = Assert.Single(await ListAsync(o, o.S.Me)).Id;
        Assert.Null((await GetAsync(o, id)).DownloadedAt);

        Assert.Equal(HttpStatusCode.NoContent, (await o.Http.PostAsync($"{Url}/{id}/downloaded", null)).StatusCode);

        Assert.NotNull((await GetAsync(o, id)).DownloadedAt);
        Assert.NotNull(Assert.Single(await ListAsync(o, o.S.Me)).DownloadedAt);
        Assert.Null(Assert.Single(await ListAsync(o, o.Colleague)).DownloadedAt);
        o.Be(o.Stranger);
        Assert.Equal(HttpStatusCode.NotFound, (await o.Http.PostAsync($"{Url}/{id}/downloaded", null)).StatusCode);

        o.Untouched = true;
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me));   // only looked at: they have this copy
        Assert.NotNull(Assert.Single(await ListAsync(o, o.S.Me)).DownloadedAt);
        o.Untouched = false;
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me));   // opened from the copy and edited
        Assert.Null(Assert.Single(await ListAsync(o, o.S.Me)).DownloadedAt);
    }

    /// One per person and copy, when it can be downloaded: not at every Save and not at every closing.
    [Fact]
    public async Task Each_editor_gets_one_notification_when_the_copy_is_ready()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("oldaccount");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("newaccount");
        Assert.False(await o.SaveAsync(doc, 6, o.S.Me, o.Colleague));
        await using var db = o.S.H.Tdb.Verify();
        Assert.Empty(await db.NotificationRequests.ToListAsync());

        for (var i = 0; i < 3; i++) Assert.False(await o.SaveAsync(doc, 2, o.S.Me, o.Colleague));

        var item = Assert.Single(await ListAsync(o, o.S.Me));
        var sent = await db.NotificationRequests.AsNoTracking().ToListAsync();
        Assert.Equal(new[] { o.S.Me, o.Colleague }.Select(u => $"files-kept-edit:{item.Id}:{u}").Order(), sent.Select(r => r.IdempotencyKey).Order());
        Assert.All(sent, r =>
        {
            Assert.Equal(("files.edits_kept", "Edits not saved: a.docx", "high", $"/notifications?open=kept-edit:{item.Id}"), (r.EventType, r.Title, r.Priority, r.TargetUrl));
            Assert.Equal($"The file on the NAS is unchanged. Download your copy by {item.ExpiresAt.AddHours(7).ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture)}.", r.Body);
        });
        var rows = await db.NotificationDeliveries.AsNoTracking().ToListAsync();
        Assert.Equal(new[] { o.S.Me, o.Colleague }.Order(), rows.Select(d => d.UserId).Order());
        Assert.All(rows, d => Assert.Equal($"kept-edit:{item.Id}", d.TargetKey));
        Assert.DoesNotContain("account", string.Concat(sent.Select(r => r.Title + r.Body)));
    }

    /// Only for who has the older copy, and only when the new one can differ from it.
    [Fact]
    public async Task A_newer_copy_is_announced_again_only_to_who_downloaded_the_older_one()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");
        async Task<List<(Guid User, string Key, string? Url)>> Sent()
        {
            await using var db = o.S.H.Tdb.Verify();
            return (await db.NotificationDeliveries.Include(d => d.Request).OrderBy(d => d.CreatedAt).AsNoTracking().ToListAsync()).Select(d => (d.UserId, d.Request.IdempotencyKey, d.Request.TargetUrl)).ToList();
        }
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me, o.Colleague));
        var item = Assert.Single(await ListAsync(o, o.S.Me));
        await o.Http.PostAsync($"{Url}/{item.Id}/downloaded", null);

        o.Untouched = true;
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me));
        Assert.Equal(2, (await Sent()).Count);
        o.Untouched = false;
        for (var i = 0; i < 3; i++) Assert.False(await o.SaveAsync(doc, 6, o.S.Me));   // Save, Save, Save
        Assert.Equal(2, (await Sent()).Count);
        for (var i = 0; i < 3; i++) Assert.False(await o.SaveAsync(doc, 2, o.S.Me));

        var sent = await Sent();
        Assert.Equal(3, sent.Count);
        Assert.Equal(2, sent.Count(n => n.User == o.S.Me));
        Assert.Equal(3, sent.Select(n => n.Key).Distinct().Count());
        Assert.All(sent, n => Assert.Contains(n.User.ToString(), n.Key));
        Assert.Single(sent.Select(n => n.Url).Distinct());   // the older one opens the same item: the newest copy
        Assert.Equal("available", (await GetAsync(o, item.Id)).State);

        await o.Http.PostAsync($"{Url}/{item.Id}/downloaded", null);
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me));
        Assert.Equal(4, (await Sent()).Count);
    }

    /// The date in the text is the last day the copy is there.
    [Theory]
    [InlineData("2026-12-29T02:00:00Z", "2027-01-28T16:59:59Z")]
    [InlineData("2026-12-29T16:59:59Z", "2027-01-28T16:59:59Z")]
    [InlineData("2026-12-29T17:00:00Z", "2027-01-29T16:59:59Z")]   // midnight WIB
    public void The_copy_stays_until_the_end_of_its_last_day(string refused, string expires)
    {
        DateTime Utc(string s) => DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;
        Assert.Equal(Utc(expires), KeptEdits.ExpiresAt(Utc(refused)));
        Assert.False(Utc(refused) < KeptEdits.ExpiredBefore(Utc(expires)));
        Assert.True(Utc(refused) < KeptEdits.ExpiredBefore(Utc(expires).AddSeconds(1)));
    }

    /// "Download by" goes away for the one who downloaded, and for everyone when there is nothing to download any more.
    [Fact]
    public async Task Downloading_or_saving_settles_the_notification()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me, o.Colleague));
        var id = Assert.Single(await ListAsync(o, o.S.Me)).Id;

        await o.Http.PostAsync($"{Url}/{id}/downloaded", null);
        Assert.Equal([(o.S.Me, $"kept-edit:{id}", "download")], o.Settled.Resolved);

        o.Settled.Resolved.Clear();
        await o.S.SignIn("old");
        Assert.True(await o.SaveAsync(doc, 2, o.S.Me));
        Assert.Equal(new[] { o.S.Me, o.Colleague }.Order(), o.Settled.Resolved.Select(r => r.User).Order());
    }

    /// Opened by someone who has signed out since; the one who typed simply may not write there.
    [Fact]
    public async Task The_reason_is_the_one_of_the_person_who_typed()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        await o.SignInColleagueAsync("budi");
        var doc = await o.OpenAsync(SharedDoc);
        await o.S.Svc().ClearCredentialAsync(o.S.Me, "spj", default);
        o.S.Reply = call => call == "CheckPermission.write" ? """{"success":false,"error":{"code":105}}""" : null;

        Assert.False(await o.SaveAsync(doc, 2, o.Colleague));

        Assert.Equal("no_access", Assert.Single(await ListAsync(o, o.Colleague)).Reason);
    }

    /// Everyone who typed, not only the last editor; not someone who only had the link.
    [Fact]
    public async Task Everyone_who_edited_a_shared_document_may_download_it()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(SharedDoc);
        o.S.Reply = call => call == "CheckPermission.write" ? """{"success":false,"error":{"code":105}}""" : null;

        Assert.False(await o.SaveAsync(doc, 2, o.Colleague, o.Stranger));   // opened by me, but the others typed

        foreach (var editor in new[] { o.Colleague, o.Stranger })
        {
            var item = Assert.Single(await ListAsync(o, editor));
            Assert.Equal(("signed_out", true), (item.Reason, item.SharedEdit));   // neither of them has a NAS account here
            Assert.Equal(HttpStatusCode.OK, (await o.Http.GetAsync($"{Url}/{item.Id}/download")).StatusCode);
        }
        Assert.Empty(await ListAsync(o, o.S.Me));
        Assert.Equal(["99702", "99703"], o.Pushes.Sent.Where(p => p.Event == RealtimeEvents.EditsKept).Select(p => p.Nik).Order());
    }

    [Fact]
    public async Task Each_step_is_told_once_and_names_no_account_or_person()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("oldaccount");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("newaccount");

        for (var i = 0; i < 3; i++) Assert.False(await o.SaveAsync(doc, 6, o.S.Me));   // Save, Save, Save
        var open = Assert.Single(await ListAsync(o, o.S.Me));
        Assert.Equal("editing", open.State);
        Assert.Equal((HttpStatusCode.Conflict, "copy_not_ready"), await DownloadCodeAsync(o, open.Id));
        for (var i = 0; i < 2; i++) Assert.False(await o.SaveAsync(doc, 2, o.S.Me));   // closed; opened and closed again

        var told = o.Pushes.Sent.Where(p => p.Event == RealtimeEvents.EditsKept).Select(p => (KeptEditDto)p.Payload!).ToList();
        Assert.Equal(["editing", "available"], told.Select(t => t.State));
        Assert.All(told, t => Assert.Equal(open.Id, t.Id));
        var json = JsonSerializer.Serialize(told) + await o.Http.GetStringAsync(Url);
        Assert.DoesNotContain("account\"", json);
        Assert.DoesNotContain("oldaccount", json);
        Assert.DoesNotContain("newaccount", json);
        Assert.DoesNotContain("User 9970", json);
    }

    [Fact]
    public async Task Signing_out_of_the_nas_is_another_reason()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.Svc().ClearCredentialAsync(o.S.Me, "spj", default);
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me));
        Assert.Equal("signed_out", Assert.Single(await ListAsync(o, o.S.Me)).Reason);
    }

    /// Only the document that opens from the copy: with another account "/home/a.docx" is another file, and a changed file opens itself.
    [Fact]
    public async Task The_editor_is_told_when_the_document_opens_from_its_copy()
    {
        static bool Unsaved(JsonElement config) => config.TryGetProperty("hasUnsavedEdits", out var u) && u.GetBoolean();
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        Assert.False(Unsaved(doc));
        await o.S.SignIn("new");
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me));

        Assert.False(Unsaved(await o.OpenAsync(HomeDoc)));
        await o.S.SignIn("old");
        var again = await o.OpenAsync(HomeDoc);
        Assert.True(Unsaved(again));
        Assert.True(await o.SaveAsync(again, 2, o.S.Me));
        Assert.False(Unsaved(await o.OpenAsync(HomeDoc)));
    }

    /// The page compares this key with its own config: two accounts have two documents at one "/home" path. A Save does not
    /// change the key of the running session, also not for someone who joins after it.
    [Fact]
    public async Task The_save_event_names_the_document_not_the_path()
    {
        await using var o = await Office.StartAsync();
        static object? Get(object? payload, string name) => payload!.GetType().GetProperty(name)?.GetValue(payload);
        List<(object? Key, object? Saved)> Saves() => o.Pushes.Sent.Where(p => p.Event == RealtimeEvents.DocumentSave).Select(p => (Get(p.Payload, "key"), Get(p.Payload, "saved"))).ToList();
        await o.S.SignIn("old");
        var first = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");
        var second = await o.OpenAsync(HomeDoc);

        Assert.False(await o.SaveAsync(first, 6, o.S.Me));
        Assert.True(await o.SaveAsync(second, 6, o.S.Me));
        Assert.Equal([(Office.Key(first), false), (Office.Key(second), true)], Saves());
        Assert.NotEqual(Office.Key(first), Office.Key(second));
        Assert.Equal(Office.Key(first), Assert.Single(await ListAsync(o, o.S.Me)).Key);

        o.S.Reply = call => call == "List.getinfo"   // the file as that Save left it
            ? """{"success":true,"data":{"files":[{"path":"/x","additional":{"size":9,"time":{"mtime":1765009999}}}]}}""" : null;
        Assert.True(await o.SaveAsync(second, 6, o.S.Me));
        Assert.Equal(Office.Key(second), Office.Key(await o.OpenAsync(HomeDoc)));
        Assert.Equal((Office.Key(second), true), Saves()[^1]);
    }

    [Fact]
    public async Task Edits_the_nas_failed_to_store_are_kept_too()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        o.S.Reply = call => call == "Upload.upload" ? """{"success":false,"error":{"code":1800}}""" : null;
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me));
        Assert.Equal("nas_error", Assert.Single(await ListAsync(o, o.S.Me)).Reason);
    }

    [Fact]
    public async Task After_a_good_save_there_is_nothing_left_to_fetch()
    {
        var (o, _, item) = await RefusedAsync();
        await using var __ = o;
        await o.S.SignIn("old");
        var again = await o.OpenAsync(HomeDoc);
        Assert.True(await o.SaveAsync(again, 6, o.S.Me));
        Assert.Equal("available", (await GetAsync(o, item.Id)).State);   // the Document Server drops its copy on closing
        Assert.True(await o.SaveAsync(again, 2, o.S.Me));

        Assert.Empty(await ListAsync(o, o.S.Me));
        Assert.Equal("saved", (await GetAsync(o, item.Id)).State);
        Assert.Equal((HttpStatusCode.Gone, "copy_saved"), await DownloadCodeAsync(o, item.Id));
    }

    /// The earlier edits are on the NAS; the new copy belongs to those who typed since.
    [Fact]
    public async Task A_new_refusal_after_a_good_save_starts_over()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");
        Assert.False(await o.SaveAsync(doc, 2, o.S.Me, o.Colleague));
        var first = Assert.Single(await ListAsync(o, o.S.Me));
        await o.S.SignIn("old");
        Assert.True(await o.SaveAsync(doc, 2, o.S.Me));
        await o.S.SignIn("new");
        o.Pushes.Sent.Clear();

        Assert.False(await o.SaveAsync(doc, 2, o.S.Me));

        var fresh = Assert.Single(await ListAsync(o, o.S.Me));
        Assert.Equal("available", fresh.State);
        Assert.Equal("saved", (await GetAsync(o, first.Id)).State);   // a new item, so it gets its own notification
        Assert.NotEqual(first.Id, fresh.Id);
        Assert.Empty(await ListAsync(o, o.Colleague));
        Assert.Equal(["99701"], o.Pushes.Sent.Where(p => p.Event == RealtimeEvents.EditsKept).Select(p => p.Nik));
    }

    [Fact]
    public async Task A_copy_that_is_gone_is_said_so()
    {
        var (o, _, item) = await RefusedAsync();
        await using var __ = o;
        o.Copies.Clear();
        Assert.Equal((HttpStatusCode.Conflict, "copy_not_ready"), await DownloadCodeAsync(o, item.Id));   // may still be on its way
        await ChangeAsync(o, k => k.RefusedAt = DateTime.UtcNow.AddHours(-1));

        Assert.Equal((HttpStatusCode.Gone, "copy_missing"), await DownloadCodeAsync(o, item.Id));
        Assert.Equal("missing", (await GetAsync(o, item.Id)).State);
        Assert.Empty(await ListAsync(o, o.S.Me));
    }

    [Fact]
    public async Task A_document_server_that_does_not_answer_is_not_a_missing_copy()
    {
        var (o, _, item) = await RefusedAsync();
        await using var __ = o;
        await ChangeAsync(o, k => k.RefusedAt = DateTime.UtcNow.AddHours(-1));
        o.Down = true;
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "document_server_unavailable"), await DownloadCodeAsync(o, item.Id));
        Assert.Equal("available", (await GetAsync(o, item.Id)).State);
        o.Down = false;
        Assert.Equal(HttpStatusCode.OK, (await o.Http.GetAsync($"{Url}/{item.Id}/download")).StatusCode);
    }

    [Fact]
    public async Task The_clean_up_removes_a_copy_after_30_days_and_only_that_one()
    {
        var (o, doc, item) = await RefusedAsync();
        await using var __ = o;
        o.Copies["another-ipop"] = "staging shares this Document Server";
        await ChangeAsync(o, k => { k.RefusedAt = DateTime.UtcNow.AddDays(-29); k.OpenedAt = null; });
        Assert.Equal(0, await CleanAsync(o));
        await ChangeAsync(o, k => k.RefusedAt = DateTime.UtcNow.AddDays(-31));

        Assert.Equal(1, await CleanAsync(o));

        Assert.Equal(["another-ipop"], o.Copies.Keys);
        Assert.Equal((HttpStatusCode.Gone, "copy_expired"), await DownloadCodeAsync(o, item.Id));
        await ChangeAsync(o, k => k.ClosedAt = DateTime.UtcNow.AddDays(-91));
        await CleanAsync(o);
        Assert.Equal((HttpStatusCode.NotFound, "not_found"), await DownloadCodeAsync(o, item.Id));
    }

    [Theory]
    [InlineData("open")]
    [InlineData("just opened")]
    [InlineData("server down")]
    public async Task The_clean_up_leaves_a_document_in_use_alone(string state)
    {
        var (o, doc, _) = await RefusedAsync();
        await using var __ = o;
        await ChangeAsync(o, k => { k.RefusedAt = DateTime.UtcNow.AddDays(-31); k.OpenedAt = null; });
        if (state == "open") o.Open.Add(Office.Key(doc));
        if (state == "just opened") { await o.S.SignIn("old"); await o.OpenAsync(HomeDoc); }
        if (state == "server down") o.Down = true;

        Assert.Equal(0, await CleanAsync(o));

        Assert.Single(o.Copies);
        Assert.Equal("available", Assert.Single(await ListAsync(o, o.S.Me)).State);
    }
}
