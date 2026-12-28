using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPop.Application.Files;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests.NasConnect;

/// The user moves to another NAS account while an operation runs. "/home" is another folder for the new account, so
/// nothing of that operation may run with it: it stops. The NAS is a fake DSM on 127.0.0.1 behind the real transport.
public class NasAccountSwitchTests
{
    private const string Changed = "account_changed";

    internal sealed class Scene : IDisposable
    {
        public readonly NasHarness H = new();
        public readonly LoopbackNas Nas = new();
        public readonly Guid Me;
        /// Every FileStation call: the session it came with, "Api.method", and the raw request.
        public readonly List<(string Sid, string Call, string Raw)> Calls = [];
        public readonly HashSet<string> Expired = [];
        /// Runs once, when this call arrives and before it is answered.
        public (string Call, Func<Task> Do)? When;
        public Func<string, string?>? Listing;
        /// The answer to one call ("Api.method"); null answers the usual one.
        public Func<string, string?>? Reply;
        private int _signIns;

        public Scene()
        {
            Me = H.Tdb.AddUser("99701").Id;
            Nas.Answer = AnswerAsync;
        }

        private async Task<string?> AnswerAsync(string raw)
        {
            if (raw.Contains("/auth.cgi"))
                return JsonSerializer.Serialize(new { success = true, data = new { sid = $"{Regex.Match(raw, @"account=(\w+)").Groups[1].Value}-{Interlocked.Increment(ref _signIns)}" } });
            var sid = Regex.Match(raw, @"_sid=([\w-]+)").Groups[1].Value;
            var call = Regex.Match(raw, @"api=SYNO\.FileStation\.(\w+)").Groups[1].Value + "." + Regex.Match(raw, @"method=(\w+)").Groups[1].Value;
            lock (Calls) Calls.Add((sid, call, raw));
            if (When is { } w && w.Call == call) { When = null; await w.Do(); }
            if (Expired.Contains(sid)) return """{"success":false,"error":{"code":119}}""";
            if (call == "List.list" && Listing?.Invoke(Uri.UnescapeDataString(Regex.Match(raw, @"folder_path=([^&]+)").Groups[1].Value)) is { } files) return files;
            return Reply?.Invoke(call);
        }

        /// A new one per request, like in production.
        public FileAccessService Svc() => NasFolderEndpointTests.Svc(H, Nas);
        public async Task SignIn(string account, string password = "pw", params string[] servers)
        {
            foreach (var s in servers is { Length: > 0 } ? servers : ["spj"]) Assert.True((await Svc().SetCredentialAsync(Me, s, account, password, default)).Ok);
        }
        public string Sid => H.Cache.TryGet(Me, "spj", out var sid) ? sid : "";
        public void ExpireSession() => Expired.Add(Sid);
        public IEnumerable<string> CallsOf(string account) => Calls.Where(c => c.Sid.StartsWith(account + "-")).Select(c => c.Call);
        public void Dispose() { Nas.Dispose(); H.Dispose(); }
    }

    private static string Files(params string[] paths) =>
        JsonSerializer.Serialize(new { success = true, data = new { files = paths.Select(p => new { path = p, name = p[(p.LastIndexOf('/') + 1)..], isdir = false }) } });

    private static Task Run(IFileAccessService svc, Guid me, string op) => op switch
    {
        "delete" => svc.DeleteAsync(me, "spj", "/home/a.txt", default),
        "delete many" => svc.DeleteManyAsync(me, "spj", ["/home/a.txt"], default),
        "move" => svc.CopyMoveAndWaitAsync(me, "spj", ["/home/a.txt"], "/home/b", true, false, default),
        "copy" => svc.CopyMoveAndWaitAsync(me, "spj", ["/home/a.txt"], "/home/b", false, false, default),
        "rename" => svc.RenameAsync(me, "spj", "/home/a.txt", "b.txt", default),
        "new folder" => svc.CreateFolderAsync(me, "spj", "/home", "b", default),
        _ => svc.UploadAsync(me, "spj", "/home", "a.txt", new MemoryStream(Encoding.ASCII.GetBytes("the-file-content")), false, default),
    };

    private static string CallOf(string op) => op switch
    {
        "delete" or "delete many" => "Delete.delete",
        "move" or "copy" => "CopyMove.start",
        "rename" => "Rename.rename",
        "new folder" => "CreateFolder.create",
        _ => "Upload.upload",
    };

    [Theory]
    [InlineData("delete")]
    [InlineData("delete many")]
    [InlineData("move")]
    [InlineData("copy")]
    [InlineData("rename")]
    [InlineData("new folder")]
    [InlineData("upload")]
    public async Task An_expired_session_is_not_retried_with_another_account(string op)
    {
        using var s = new Scene();
        await s.SignIn("old");
        s.ExpireSession();
        s.When = (CallOf(op), () => s.SignIn("new"));

        var ex = await Assert.ThrowsAsync<SynoException>(() => Run(s.Svc(), s.Me, op));

        Assert.Equal(Changed, ex.FailureCode);
        Assert.False(ex.IsAuthFailure);   // the user is signed in: no sign-in prompt
        Assert.Empty(s.CallsOf("new"));
    }

    [Theory]
    [InlineData("delete", false)]
    [InlineData("move", false)]
    [InlineData("rename", false)]
    [InlineData("upload", false)]
    [InlineData("delete", true)]    // the user signed in again meanwhile, with the same account and a new password
    [InlineData("upload", true)]
    public async Task An_expired_session_is_retried_with_the_same_account(string op, bool signedInAgain)
    {
        using var s = new Scene();
        await s.SignIn("old");
        s.ExpireSession();
        if (signedInAgain) s.When = (CallOf(op), () => s.SignIn("OLD", "pw2"));   // DSM account names ignore case

        await Run(s.Svc(), s.Me, op);

        var calls = s.Calls.Where(c => c.Call == CallOf(op)).ToList();
        Assert.Equal(2, calls.Count);
        Assert.NotEqual(calls[0].Sid, calls[1].Sid);
        if (op == "upload") Assert.All(calls, c => Assert.Contains("the-file-content", c.Raw));
    }

    /// No session expires here: the next step of the same request would simply find the new account's session.
    [Fact]
    public async Task The_next_step_of_a_request_does_not_run_with_another_account()
    {
        using var s = new Scene();
        await s.SignIn("old");
        var request = s.Svc();
        await request.DeleteAsync(s.Me, "spj", "/home/a.txt", default);
        await s.SignIn("new");

        Assert.Equal(Changed, (await Assert.ThrowsAsync<SynoException>(() => request.DeleteAsync(s.Me, "spj", "/home/b.txt", default))).FailureCode);
        Assert.Empty(s.CallsOf("new"));

        await s.Svc().DeleteAsync(s.Me, "spj", "/home/b.txt", default);   // the user does it again
        Assert.Equal(["Delete.delete"], s.CallsOf("new"));
    }

    /// Opening a folder changes nothing: it just shows the new account's files.
    [Fact]
    public async Task Browsing_goes_on_with_the_new_account()
    {
        using var s = new Scene();
        await s.SignIn("old");
        s.ExpireSession();
        s.When = ("List.list", () => s.SignIn("new"));

        await s.Svc().BrowseFolderAsync(s.Me, "spj", "/home", default);

        Assert.Equal(["List.list"], s.CallsOf("new"));
    }

    [Fact]
    public async Task Emptying_the_Recycle_Bin_stops_between_two_batches()
    {
        using var s = new Scene();
        await s.SignIn("old");
        s.Listing = _ => Files(Enumerable.Range(0, 60).Select(i => $"/home/#recycle/{i}.txt").ToArray());
        s.When = ("Delete.delete", () => s.SignIn("new"));

        var ex = await Assert.ThrowsAsync<SynoException>(() => new FilePlacement(s.Svc()).EmptyBinAsync(s.Me, "spj", "home", null, default));

        Assert.Equal(Changed, ex.FailureCode);
        Assert.Equal(1, s.Calls.Count(c => c.Call == "Delete.delete"));
        Assert.Empty(s.CallsOf("new"));
    }

    /// The item is in the scratch folder of "Keep both" at that moment: the message must say where.
    [Fact]
    public async Task Keep_both_says_where_the_item_is()
    {
        using var s = new Scene();
        await s.SignIn("old");
        s.Listing = dir => dir is "/home/from" or "/home/to" || dir.Contains(".ipop-keep") ? Files(dir + "/a.txt") : Files();
        s.When = ("Rename.rename", async () => { s.ExpireSession(); await s.SignIn("new"); });
        var spec = new PlaceSpec(["/home/from/a.txt"], "/home/to", true, false, new HashSet<string>(), new HashSet<string> { "/home/from/a.txt" }, []);

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() => new FilePlacement(s.Svc(), new BinProbeCache()).PlaceAsync(s.Me, "spj", spec, default));

        Assert.Contains("NAS account", ex.Message);
        Assert.Contains("/home/to/.ipop-keep-", ex.Message);
        Assert.Empty(s.CallsOf("new"));
    }

    [Fact]
    public async Task The_page_gets_a_clear_message()
    {
        using var s = new Scene();
        await s.SignIn("old");
        s.ExpireSession();
        s.When = ("Delete.delete", () => s.SignIn("new"));
        var (app, http) = await NasFolderEndpointTests.StartAsync(s.H, s.Nas, s.Me);
        await using var _ = app;
        using var __ = http;

        var res = await http.PostAsJsonAsync("/api/files/delete", new { server = "spj", paths = new[] { "/home/a.txt", "/home/b.txt" } });

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Changed, body.GetProperty("reason").GetString());
        Assert.Contains("NAS account was changed", body.GetProperty("message").GetString());
        Assert.Empty(s.CallsOf("new"));
    }

    // ── Transfers in the queue (FileOperationWorker) ──

    private static async Task Queue(Scene s, string destServer, params string[] paths)
    {
        var (app, http) = await NasFolderEndpointTests.StartAsync(s.H, s.Nas, s.Me);
        await using var _ = app;
        using var __ = http;
        (await http.PostAsJsonAsync("/api/files/transfer", new { sourceServer = "spj", paths, destServer, destDir = "/home/b", mode = "move" })).EnsureSuccessStatusCode();
    }

    private static async Task<FileOperation> Work(Scene s)
    {
        await using var sp = new ServiceCollection()
            .AddScoped(_ => new IPopDbContext(s.H.Tdb.Options))
            .AddScoped<IFileAccessService>(_ => s.Svc())
            .AddSingleton(System.Reflection.DispatchProxy.Create<IRealtime, MailNikPrivacyTests.NullProxy>())
            .BuildServiceProvider();
        Assert.True(await new FileOperationWorker(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<FileOperationWorker>.Instance).ProcessNextOperationAsync(default));
        await using var db = s.H.Tdb.Verify();
        return await db.FileOperations.AsNoTracking().SingleAsync();
    }

    [Theory]
    [InlineData("spj", "spj")]
    [InlineData("krw", "spj")]   // only the source has another account now
    [InlineData("krw", "krw")]   // only the destination
    public async Task A_queued_transfer_does_not_start_with_another_account(string destServer, string switched)
    {
        using var s = new Scene();
        await s.SignIn("old", servers: ["spj", "krw"]);
        await Queue(s, destServer, "/home/a.txt", "/home/b.txt");
        await s.SignIn("new", servers: [switched]);

        var op = await Work(s);

        Assert.Equal(("Failed", 0, 2), (op.Status, op.CompletedFiles, op.FailedFiles));
        Assert.Contains("NAS account was changed", op.Error);
        Assert.Empty(s.CallsOf("new"));
        Assert.DoesNotContain(s.Calls, c => c.Call is "Delete.delete" or "CopyMove.start" or "Upload.upload");
    }

    [Fact]
    public async Task A_running_transfer_stops_at_the_file_where_the_account_changed()
    {
        using var s = new Scene();
        await s.SignIn("old");
        await Queue(s, "spj", "/home/a.txt", "/home/b.txt", "/home/c.txt");
        s.When = ("CopyMove.start", () => s.SignIn("new"));

        var op = await Work(s);

        Assert.Equal(("CompletedWithErrors", 1, 2), (op.Status, op.CompletedFiles, op.FailedFiles));
        Assert.Contains("NAS account was changed", op.Error);
        Assert.Empty(s.CallsOf("new"));
    }

    /// Copied to the other site, but the original can't be removed any more: not "done".
    [Fact]
    public async Task A_move_between_sites_does_not_delete_with_another_account()
    {
        using var s = new Scene();
        await s.SignIn("old", servers: ["spj", "krw"]);
        await Queue(s, "krw", "/home/a.txt");
        s.When = ("Upload.upload", () => s.SignIn("new"));

        var op = await Work(s);

        Assert.Equal("Failed", op.Status);
        Assert.Contains("NAS account was changed", op.Error);
        Assert.DoesNotContain(s.Calls, c => c.Call == "Delete.delete");
    }

    [Fact]
    public async Task A_queued_transfer_runs_after_signing_in_again_with_the_same_account()
    {
        using var s = new Scene();
        await s.SignIn("old", servers: ["spj", "krw"]);
        await Queue(s, "krw", "/home/a.txt");
        await s.SignIn("old", "pw2", "spj", "krw");

        var op = await Work(s);

        Assert.Equal(("Completed", (string?)null), (op.Status, op.Error));
        Assert.Contains(s.Calls, c => c.Call == "Delete.delete");
    }
}
