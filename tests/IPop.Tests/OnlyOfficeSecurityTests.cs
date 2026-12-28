using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Audit item 62: ONLYOFFICE JWT (B-2), write-checked edit mode and saver (B-3), mtime/size document key (B-7).
public class OnlyOfficeSecurityTests
{
    private const string Secret = "unit-test-onlyoffice-secret-0123456789abcdef";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    // ---- JWT ---------------------------------------------------------------------------------------

    [Fact]
    public void Jwt_SignedConfig_ValidatesWithTheSameSecretOnly()
    {
        var token = OnlyOfficeJwt.Sign(new JsonObject { ["document"] = new JsonObject { ["key"] = "k1" } }, Secret);

        var claims = OnlyOfficeJwt.Validate(token, Secret, Now);
        Assert.NotNull(claims);
        Assert.Equal("k1", claims.Value.GetProperty("document").GetProperty("key").GetString());
        Assert.Null(OnlyOfficeJwt.Validate(token, "another-secret-another-secret-another", Now));
    }

    [Fact]
    public void Jwt_TamperedPayload_AlgNone_AndExpiredTokens_AreRejected()
    {
        var token = OnlyOfficeJwt.Sign(new JsonObject { ["status"] = 2 }, Secret);
        var parts = token.Split('.');
        var forgedBody = B64(Encoding.UTF8.GetBytes("""{"status":6}"""));
        Assert.Null(OnlyOfficeJwt.Validate($"{parts[0]}.{forgedBody}.{parts[2]}", Secret, Now));

        var none = $"{B64(Encoding.UTF8.GetBytes("""{"alg":"none","typ":"JWT"}"""))}.{parts[1]}.";
        Assert.Null(OnlyOfficeJwt.Validate(none, Secret, Now));

        var expired = OnlyOfficeJwt.Sign(new JsonObject { ["exp"] = Now.AddMinutes(-5).ToUnixTimeSeconds() }, Secret);
        Assert.Null(OnlyOfficeJwt.Validate(expired, Secret, Now));
        Assert.Null(OnlyOfficeJwt.Validate("not-a-jwt", Secret, Now));
        Assert.Null(OnlyOfficeJwt.Validate(null, Secret, Now));
    }

    [Fact]
    public void Jwt_Callback_ReadsHeaderPayloadOrBodyToken_AndRejectsUnsigned()
    {
        var body = new JsonObject { ["status"] = 2, ["key"] = "k9", ["url"] = "http://oo/cache/files/x" };
        var docserver = TimeSpan.FromMinutes(5);   // docserver default outbox token expiry
        var header = "Bearer " + OnlyOfficeJwt.Sign(new JsonObject { ["payload"] = body.DeepClone() }, Secret, Now, docserver);
        var fromHeader = OnlyOfficeJwt.VerifiedCallback(header, null, Secret, Now);
        Assert.Equal("k9", fromHeader!.Value.GetProperty("key").GetString());

        var fromBody = OnlyOfficeJwt.VerifiedCallback(null, OnlyOfficeJwt.Sign(body, Secret, Now, docserver), Secret, Now);
        Assert.Equal(2, fromBody!.Value.GetProperty("status").GetInt32());

        Assert.Null(OnlyOfficeJwt.VerifiedCallback(null, null, Secret, Now));
        Assert.Null(OnlyOfficeJwt.VerifiedCallback("Bearer " + OnlyOfficeJwt.Sign(body, "wrong-secret-wrong-secret-wrong", Now, docserver), null, Secret, Now));
    }

    [Fact]
    public void Jwt_Callback_WithoutExp_Expired_OrNotCallbackShaped_IsRejected()
    {
        var body = new JsonObject { ["status"] = 2, ["key"] = "k9", ["url"] = "http://oo/cache/files/x" };
        Assert.Null(OnlyOfficeJwt.VerifiedCallback(null, OnlyOfficeJwt.Sign(body, Secret), Secret, Now));
        Assert.Null(OnlyOfficeJwt.VerifiedCallback("Bearer " + OnlyOfficeJwt.Sign(new JsonObject { ["payload"] = body.DeepClone() }, Secret), null, Secret, Now));
        Assert.Null(OnlyOfficeJwt.VerifiedCallback(null, OnlyOfficeJwt.Sign(body, Secret, Now.AddMinutes(-10), TimeSpan.FromMinutes(5)), Secret, Now));

        // An editor config the API signed with the same secret is not a callback.
        var config = Config(canWrite: true);
        var configToken = OnlyOfficeJwt.Sign(config, Secret, Now, OnlyOfficeEndpoints.ConfigTokenLifetime);
        Assert.Null(OnlyOfficeJwt.VerifiedCallback("Bearer " + configToken, configToken, Secret, Now));
    }

    [Fact]
    public void Jwt_ConfigToken_ExpiresAfterTheConfiguredLifetime_WithSmallSkew()
    {
        var token = OnlyOfficeJwt.Sign(Config(canWrite: false), Secret, Now, OnlyOfficeEndpoints.ConfigTokenLifetime);
        var claims = OnlyOfficeJwt.Validate(token, Secret, Now)!.Value;
        Assert.Equal(Now.ToUnixTimeSeconds(), claims.GetProperty("iat").GetInt64());
        Assert.Equal(Now.Add(OnlyOfficeEndpoints.ConfigTokenLifetime).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());
        Assert.True(OnlyOfficeEndpoints.ConfigTokenLifetime >= TimeSpan.FromHours(8));

        var end = Now.Add(OnlyOfficeEndpoints.ConfigTokenLifetime);
        Assert.NotNull(OnlyOfficeJwt.Validate(token, Secret, end.AddSeconds(30)));
        Assert.Null(OnlyOfficeJwt.Validate(token, Secret, end.AddMinutes(2)));
    }

    [Theory]
    [InlineData("""{"alg":1,"typ":"JWT"}""")]
    [InlineData("""{"alg":null}""")]
    [InlineData("""["HS256"]""")]
    [InlineData("""{"alg":{"x":"HS256"}}""")]
    public void Jwt_NonStringAlg_IsRejected_NotThrown(string headerJson)
    {
        var good = OnlyOfficeJwt.Sign(new JsonObject { ["status"] = 2, ["key"] = "k" }, Secret, Now, TimeSpan.FromMinutes(5)).Split('.');
        var token = $"{B64(Encoding.UTF8.GetBytes(headerJson))}.{good[1]}.{good[2]}";
        Assert.Null(OnlyOfficeJwt.Validate(token, Secret, Now));
        Assert.Null(OnlyOfficeJwt.VerifiedCallback("Bearer " + token, token, Secret, Now));
    }

    [Fact]
    public void Jwt_NonNumericExp_IsRejected()
    {
        var token = OnlyOfficeJwt.Sign(new JsonObject { ["exp"] = "never" }, Secret);
        Assert.Null(OnlyOfficeJwt.Validate(token, Secret, Now));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("x", false)]
    [InlineData("0123456789abcdef0123456789abcde", false)]    // 31
    [InlineData("0123456789abcdef0123456789abcdef", true)]    // 32
    [InlineData(Secret, true)]
    public void JwtSecret_ShorterThan32Characters_CountsAsNotConfigured(string? value, bool accepted)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OnlyOffice:JwtSecret"] = value }).Build();
        Assert.Equal(accepted ? value : null, OnlyOfficeEndpoints.JwtSecret(cfg));
    }

    // ---- Document key -----------------------------------------------------------------------------

    private static readonly byte[] KeySecret = Encoding.UTF8.GetBytes("doc-key-secret");

    [Fact]
    public void DocKey_IsStable_AndChangesWithFileStateModeAndSecret()
    {
        var k = OnlyOfficeDocKey.Compute(KeySecret, "spj", "/ict/a.xlsx", 1000, 50, edit: true);
        Assert.Equal(k, OnlyOfficeDocKey.Compute(KeySecret, "SPJ", "/ict/a.xlsx", 1000, 50, edit: true));
        Assert.Matches("^[0-9a-f]{32}$", k);
        Assert.NotEqual(k, OnlyOfficeDocKey.Compute(KeySecret, "spj", "/ict/a.xlsx", 1001, 50, edit: true));   // SMB edit / save
        Assert.NotEqual(k, OnlyOfficeDocKey.Compute(KeySecret, "spj", "/ict/a.xlsx", 1000, 51, edit: true));
        Assert.NotEqual(k, OnlyOfficeDocKey.Compute(KeySecret, "spj", "/ict/a.xlsx", 1000, 50, edit: false));  // viewers never join editors
        Assert.NotEqual(k, OnlyOfficeDocKey.Compute(Encoding.UTF8.GetBytes("other"), "spj", "/ict/a.xlsx", 1000, 50, edit: true));
    }

    [Fact]
    public void DocKey_AfterForcesave_LaterOpenersJoinTheRunningSession()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var session = OnlyOfficeDocKey.Compute(KeySecret, "spj", "/a.docx", 1000, 50, true);
        var afterSave = OnlyOfficeDocKey.Compute(KeySecret, "spj", "/a.docx", 2000, 60, true);
        Assert.Equal(afterSave, OnlyOfficeDocKey.Resolve(cache, afterSave));

        OnlyOfficeDocKey.RememberForcesave(cache, afterSave, session);
        Assert.Equal(session, OnlyOfficeDocKey.Resolve(cache, afterSave));
    }

    // ---- Config + saver ----------------------------------------------------------------------------

    private static JsonObject Config(bool canWrite) => OnlyOfficeEndpoints.BuildConfig(
        "cell", ".xlsx", "/ict/a.xlsx", "key1", canWrite, "http://api/file?x", "http://api/callback?x", "u1", "Ani");

    [Fact]
    public void Config_ViewMode_HasNoEditRightsAndNoSaveCallback()
    {
        var view = Config(canWrite: false);
        Assert.Equal("view", (string?)view["editorConfig"]!["mode"]);
        Assert.False((bool)view["document"]!["permissions"]!["edit"]!);
        Assert.False((bool)view["document"]!["permissions"]!["review"]!);
        Assert.Null(view["editorConfig"]!["callbackUrl"]);

        var edit = Config(canWrite: true);
        Assert.Equal("edit", (string?)edit["editorConfig"]!["mode"]);
        Assert.True((bool)edit["document"]!["permissions"]!["edit"]!);
        Assert.Equal("http://api/callback?x", (string?)edit["editorConfig"]!["callbackUrl"]);
    }

    [Fact]
    public void Config_SignedToken_CarriesTheSamePermissions()
    {
        var cfg = Config(canWrite: false);
        cfg["token"] = OnlyOfficeJwt.Sign(cfg, Secret);
        var claims = OnlyOfficeJwt.Validate((string?)cfg["token"], Secret, Now)!.Value;
        Assert.False(claims.GetProperty("document").GetProperty("permissions").GetProperty("edit").GetBoolean());
        Assert.Equal("key1", claims.GetProperty("document").GetProperty("key").GetString());
    }

    [Fact]
    public async Task Saver_IsTheFirstSessionMemberWhoMayWrite_NotBlindlyTheOpener()
    {
        var opener = Guid.NewGuid(); var writer = Guid.NewGuid(); var broken = Guid.NewGuid();
        var svc = new WriteRights { Writers = { writer }, Failing = { broken } };
        var candidates = OnlyOfficeEndpoints.SaverCandidates(opener, [broken.ToString(), "not-a-guid", writer.ToString(), opener.ToString()]).ToList();
        Assert.Equal([opener, broken, writer], candidates);

        Assert.Equal(writer, await OnlyOfficeEndpoints.PickSaverAsync(svc, candidates, "spj", "/a.xlsx", NullLogger.Instance, default));
        Assert.Null(await OnlyOfficeEndpoints.PickSaverAsync(svc, [opener, broken], "spj", "/a.xlsx", NullLogger.Instance, default));
    }

    private sealed class WriteRights : IFileAccessService
    {
        public HashSet<Guid> Writers { get; } = [];
        public HashSet<Guid> Failing { get; } = [];
        public Task<bool> CanWriteAsync(Guid userId, string server, string path, SynoFileInfo? known, CancellationToken ct)
            => Failing.Contains(userId) ? throw new SynoException("signed out", 105, authFailure: true) : Task.FromResult(Writers.Contains(userId));
        public Task<(bool Ok, string? Error)> SetCredentialAsync(Guid u, string s, string n, string p, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<SiteConnectResult>> ConnectAllAsync(Guid u, string n, string p, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Found, CredentialDto? Credential)> GetCredentialAsync(Guid u, string s, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<CredentialDto>> ListCredentialsAsync(Guid u, CancellationToken ct) => throw new NotImplementedException();
        public Task ClearCredentialAsync(Guid u, string s, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<string>> ListSharesAsync(Guid u, string s, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<SynoItem>> ListFolderAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotImplementedException();
        public Task<Stream> DownloadAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotImplementedException();
        public Task UploadAsync(Guid u, string s, string d, string f, Stream c, CancellationToken ct) => throw new NotImplementedException();
        public Task RenameAsync(Guid u, string s, string p, string n, CancellationToken ct) => throw new NotImplementedException();
        public Task CreateFolderAsync(Guid u, string s, string f, string n, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotImplementedException();
        public Task CopyMoveAsync(Guid u, string s, IEnumerable<string> p, string d, bool r, bool o, CancellationToken ct) => throw new NotImplementedException();
        public Task<SynoShareLink> CreateSharingLinkAsync(Guid u, string s, string p, string? pw, int? e, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(Guid u, string s, string? p, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteSharingLinkAsync(Guid u, string s, string id, CancellationToken ct) => throw new NotImplementedException();
        public Task<SynoStorageInfo> GetStorageInfoAsync(Guid u, string s, CancellationToken ct) => throw new NotImplementedException();
        public Task<Stream> DownloadAsServiceAsync(string p, CancellationToken ct) => throw new NotImplementedException();
        public Task UploadAsServiceAsync(string d, string f, Stream c, CancellationToken ct) => throw new NotImplementedException();
        public void DropSession(Guid u, string s) { }
        public void DropAllSessions(Guid u) { }
        public bool HasServiceAccount => false;
        public string? ServiceServer => null;
    }

    // ---- DSM calls ---------------------------------------------------------------------------------

    private static HttpSynologyGateway Gateway(Func<string, string> answer, List<string> seen)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Synology:Servers:spj"] = "https://nas:30001" }).Build();
        return new HttpSynologyGateway(new HttpClient(new Answer(answer, seen)), cfg);
    }

    private sealed class Answer(Func<string, string> answer, List<string> seen) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(req.RequestUri!.ToString());
            seen.Add(url);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(answer(url), Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData("""{"success":true,"data":{"blSkip":false,"file_exist":true}}""", true)]
    [InlineData("""{"success":false,"error":{"code":105}}""", false)]   // no privilege
    [InlineData("""{"success":false,"error":{"code":120}}""", null)]    // DSM did not understand: unknown
    public async Task Gateway_CheckPermission_AsksDsmForAnOverwriteOfThatFile(string reply, bool? expected)
    {
        var seen = new List<string>();
        var got = await Gateway(_ => reply, seen).CanWriteAsync("spj", "sid1", "/ict/KPI", "a b.xlsx", default);
        Assert.Equal(expected, got);
        Assert.Contains("api=SYNO.FileStation.CheckPermission", seen[0]);
        Assert.Contains("method=write", seen[0]);
        Assert.Contains("path=\"/ict/KPI\"", seen[0]);
        Assert.Contains("filename=\"a b.xlsx\"", seen[0]);
        Assert.Contains("overwrite=true", seen[0]);
    }

    [Fact]
    public async Task Gateway_GetInfo_ReadsSizeMtimeAndAclWrite_AndReportsMissingFiles()
    {
        var seen = new List<string>();
        var gw = Gateway(_ => """{"success":true,"data":{"files":[{"name":"a.xlsx","path":"/ict/a.xlsx","isdir":false,"additional":{"size":2048,"time":{"mtime":1765000000},"perm":{"acl":{"read":true,"write":false},"is_acl_mode":true,"posix":755}}}]}}""", seen);
        var info = await gw.GetFileInfoAsync("spj", "sid1", "/ict/a.xlsx", default);
        Assert.Equal(new SynoFileInfo("/ict/a.xlsx", 2048, 1765000000, false), info);
        Assert.Contains("method=getinfo", seen[0]);
        Assert.Contains("path=[\"/ict/a.xlsx\"]", seen[0]);

        var missing = Gateway(_ => """{"success":true,"data":{"files":[{"code":408,"path":"/ict/gone.xlsx"}]}}""", seen);
        var ex = await Assert.ThrowsAsync<SynoException>(() => missing.GetFileInfoAsync("spj", "sid1", "/ict/gone.xlsx", default));
        Assert.Equal(408, ex.Code);
    }

    [Fact]
    public async Task FileAccess_CanWrite_FallsBackToAclWhenDsmCannotAnswer()
    {
        using var tdb = new TestDb();
        var seen = new List<string>();
        var acl = "true";
        var gw = Gateway(url =>
            url.Contains("auth.cgi") ? """{"success":true,"data":{"sid":"s1"}}"""
            : url.Contains("CheckPermission") ? """{"success":false,"error":{"code":120}}"""
            : """{"success":true,"data":{"files":[{"path":"/ict/a.xlsx","additional":{"size":1,"time":{"mtime":2},"perm":{"acl":{"write":""" + acl + "}}}}]}}", seen);
        var svc = new FileAccessService(tdb.Db, gw, new EphemeralDataProtectionProvider(), new ConfigurationBuilder().Build(), NullLogger<FileAccessService>.Instance);
        var user = tdb.AddUser("90062");
        Assert.True((await svc.SetCredentialAsync(user.Id, "spj", "ani", "pw", default)).Ok);

        Assert.True(await svc.CanWriteAsync(user.Id, "spj", "/ict/a.xlsx", null, default));
        acl = "false";
        Assert.False(await svc.CanWriteAsync(user.Id, "spj", "/ict/a.xlsx", null, default));
        Assert.Contains(seen, u => u.Contains("path=\"/ict\"") && u.Contains("filename=\"a.xlsx\""));
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
