using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Documents;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// <summary>PR #25 review: /api/files/preview (Word/PowerPoint to PDF, .xls to .xlsx) with its cache and limits.</summary>
public sealed class FilePreviewEndpointTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ipop-preview-endpoint-test-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();

    private sealed class Nas : IFileAccessService
    {
        public Dictionary<(Guid User, string Path), SynoFileInfo> Info = [];
        public HashSet<Guid> Denied = [];
        public int InfoCalls, Downloads;
        public Task<SynoFileInfo> GetFileInfoAsync(Guid userId, string server, string path, CancellationToken ct)
        {
            InfoCalls++;
            if (Denied.Contains(userId)) throw new SynoException("Sign in to the NAS first.", failure: NasFailure.NoCredential);
            return Info.TryGetValue((userId, path), out var i) ? Task.FromResult(i) : throw new SynoException("No such file.", 408);
        }
        public Task<Stream> DownloadAsync(Guid userId, string server, string path, CancellationToken ct)
        { Downloads++; return Task.FromResult<Stream>(new MemoryStream([1, 2, 3])); }

        public Task UploadAsync(Guid userId, string server, string dir, string filename, Stream content, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Ok, string? Error)> SetCredentialAsync(Guid userId, string server, string username, string password, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Found, CredentialDto? Credential)> GetCredentialAsync(Guid userId, string server, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<CredentialDto>> ListCredentialsAsync(Guid userId, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearCredentialAsync(Guid userId, string server, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListSharesAsync(Guid userId, string server, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoItem>> ListFolderAsync(Guid userId, string server, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task RenameAsync(Guid userId, string server, string path, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task CreateFolderAsync(Guid userId, string server, string folderPath, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(Guid userId, string server, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task CopyMoveAsync(Guid userId, string server, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoShareLink> CreateSharingLinkAsync(Guid userId, string server, string path, string? password, int? expiresInDays, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(Guid userId, string server, string? path, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteSharingLinkAsync(Guid userId, string server, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoStorageInfo> GetStorageInfoAsync(Guid userId, string server, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SiteConnectResult>> ConnectAllAsync(Guid userId, string username, string password, CancellationToken ct) => throw new NotSupportedException();
        public void DropSession(Guid userId, string server) { }
        public void DropAllSessions(Guid userId) { }
        public bool HasServiceAccount => false;
        public string? ServiceServer => null;
        public Task<Stream> DownloadAsServiceAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task UploadAsServiceAsync(string dir, string filename, Stream content, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Docs : IWordDocumentService, IPresentationService, ISpreadsheetService
    {
        public int Word, Slides, Xlsx;
        public bool Fail;
        public TaskCompletionSource? Hold;
        private async Task<byte[]> Out(byte[] bytes)
        {
            if (Hold is not null) await Hold.Task;
            return Fail ? throw new InvalidDataException("broken") : bytes;
        }
        Task<byte[]> IWordDocumentService.ConvertToPdfAsync(Stream s, CancellationToken ct) { Word++; return Out("%PDF-word"u8.ToArray()); }
        Task<byte[]> IPresentationService.ConvertToPdfAsync(Stream s, CancellationToken ct) { Slides++; return Out("%PDF-slides"u8.ToArray()); }
        public Task<byte[]> ConvertToXlsxAsync(Stream s, string fileName, CancellationToken ct = default) { Xlsx++; return Out("PK-xlsx"u8.ToArray()); }
        public Task<byte[]> CreateSampleDocumentAsync(string title, string content, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> ExtractTextAsync(Stream s, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]> ReplaceTextAsync(Stream s, IDictionary<string, string> r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]> CreateSamplePresentationAsync(string t, string s, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> GetSlideCountAsync(Stream s, CancellationToken ct = default) => throw new NotSupportedException();
        Task<byte[]> ISpreadsheetService.ConvertToPdfAsync(Stream s, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> CreateSampleSpreadsheetAsync(string sheetName, IEnumerable<string[]> rows, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<List<string[]>> ReadSheetDataAsync(Stream s, string? sheetName = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> GetSheetCountAsync(Stream s, string fileName, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private PreviewCache Cache(params (string Key, string Value)[] extra)
    {
        var values = new Dictionary<string, string?> { ["Preview:CacheDir"] = _dir };
        foreach (var (k, v) in extra) values["Preview:" + k] = v;
        return new PreviewCache(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    private static Nas WithFile(string path, long size = 1000, long mtime = 1_700_000_000, params Guid[] users)
    {
        var nas = new Nas();
        foreach (var u in users.Length == 0 ? [Alice] : users) nas.Info[(u, path)] = new SynoFileInfo(path, size, mtime, true);
        return nas;
    }

    private static Task<IResult> Run(Guid user, string path, Nas nas, PreviewCache cache, Docs docs, List<string>? audits = null)
        => FilePreviewEndpoint.RenderAsync(user, "spj", path, nas, cache, docs, docs, docs, p => { audits?.Add(p); return Task.CompletedTask; }, default);

    private static int Status(IResult r) => ((IStatusCodeHttpResult)r).StatusCode ?? 200;
    private static string Code(IResult r) => JsonSerializer.Serialize(((IValueHttpResult)r).Value) is var j ? JsonDocument.Parse(j).RootElement.GetProperty("code").GetString()! : "";
    private static string Message(IResult r) => JsonDocument.Parse(JsonSerializer.Serialize(((IValueHttpResult)r).Value)).RootElement.GetProperty("message").GetString()!;
    private static async Task<(string ContentType, byte[] Bytes)> Body(IResult r)
    {
        var file = Assert.IsType<FileStreamHttpResult>(r);
        await using var s = file.FileStream;
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        return (file.ContentType, ms.ToArray());
    }

    [Fact]
    public async Task A_docx_comes_back_as_pdf_and_the_second_open_skips_the_conversion_but_not_the_access_check()
    {
        var nas = WithFile("/team/plan.docx"); var cache = Cache(); var docs = new Docs(); var audits = new List<string>();
        var first = await Body(await Run(Alice, "/team/plan.docx", nas, cache, docs, audits));
        var second = await Body(await Run(Alice, "/team/plan.docx", nas, cache, docs, audits));
        Assert.Equal("application/pdf", first.ContentType);
        Assert.Equal(first.Bytes, second.Bytes);
        Assert.Equal(1, docs.Word);
        Assert.Equal(1, nas.Downloads);
        Assert.Equal(2, nas.InfoCalls);              // the NAS is asked about the user's access every time
        Assert.Equal(["spj:/team/plan.docx", "spj:/team/plan.docx"], audits);
    }

    [Fact]
    public async Task A_cached_file_is_not_served_to_someone_the_NAS_refuses()
    {
        var nas = WithFile("/team/plan.docx", users: [Alice, Bob]); var cache = Cache(); var docs = new Docs();
        await Body(await Run(Alice, "/team/plan.docx", nas, cache, docs));   // cached for Alice
        nas.Denied.Add(Bob);

        var refused = await Run(Bob, "/team/plan.docx", nas, cache, docs);
        Assert.Equal(401, Status(refused));
        Assert.IsNotType<FileStreamHttpResult>(refused);
        Assert.Equal(1, docs.Word);
    }

    [Fact]
    public async Task A_pptx_goes_through_the_presentation_converter()
    {
        var nas = WithFile("/team/deck.pptx"); var docs = new Docs();
        var body = await Body(await Run(Alice, "/team/deck.pptx", nas, Cache(), docs));
        Assert.Equal("%PDF-slides", System.Text.Encoding.UTF8.GetString(body.Bytes));
        Assert.Equal((1, 0), (docs.Slides, docs.Word));
    }

    [Fact]
    public async Task A_legacy_xls_comes_back_as_xlsx()
    {
        var nas = WithFile("/team/old.xls"); var docs = new Docs();
        var body = await Body(await Run(Alice, "/team/old.xls", nas, Cache(), docs));
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", body.ContentType);
        Assert.Equal("PK-xlsx", System.Text.Encoding.UTF8.GetString(body.Bytes));
        Assert.Equal(1, docs.Xlsx);
    }

    [Fact]
    public async Task A_ppt_is_refused_with_a_pointer_to_Open_full_view_before_the_NAS_is_touched()
    {
        var nas = WithFile("/team/old.ppt"); var docs = new Docs();
        var r = await Run(Alice, "/team/old.ppt", nas, Cache(), docs);
        Assert.Equal(400, Status(r));
        Assert.Contains("Open full view", Message(r));
        Assert.Equal(0, nas.InfoCalls);
        Assert.Equal((0, 0, 0), (docs.Word, docs.Slides, docs.Xlsx));
    }

    [Theory]
    [InlineData("/team/photo.png")]
    [InlineData("/team/data.xlsx")]
    [InlineData("/team/noext")]
    public async Task Other_types_are_unsupported(string path)
    {
        var r = await Run(Alice, path, WithFile(path), Cache(), new Docs());
        Assert.Equal(400, Status(r));
        Assert.Equal("unsupported", Code(r));
    }

    [Fact]
    public async Task A_broken_document_is_a_conversion_error_that_is_not_cached()
    {
        var nas = WithFile("/team/bad.docx"); var cache = Cache(); var docs = new Docs { Fail = true };
        var r = await Run(Alice, "/team/bad.docx", nas, cache, docs);
        Assert.Equal(500, Status(r));
        Assert.Equal("conversion_failed", Code(r));
        Assert.Empty(Directory.Exists(_dir) ? Directory.GetFiles(_dir) : []);

        docs.Fail = false;
        Assert.Equal("%PDF-word", System.Text.Encoding.UTF8.GetString((await Body(await Run(Alice, "/team/bad.docx", nas, cache, docs))).Bytes));
    }

    [Fact]
    public async Task A_file_over_the_size_cap_is_refused_without_downloading_it()
    {
        var nas = WithFile("/team/huge.docx", size: 3L * 1024 * 1024); var docs = new Docs();
        var r = await Run(Alice, "/team/huge.docx", nas, Cache(("MaxMb", "2")), docs);
        Assert.Equal(413, Status(r));
        Assert.Equal("too_large", Code(r));
        Assert.Contains("Open full view", Message(r));
        Assert.Equal(0, nas.Downloads);
        Assert.Equal(0, docs.Word);
    }

    [Fact]
    public async Task A_stuck_conversion_answers_504_and_a_full_queue_answers_503()
    {
        var nas = WithFile("/team/a.docx", users: [Alice]); nas.Info[(Alice, "/team/b.docx")] = new SynoFileInfo("/team/b.docx", 10, 5, true);
        var cache = Cache(("MaxConcurrent", "1"), ("TimeoutSeconds", "1"), ("QueueWaitSeconds", "1"));
        var docs = new Docs { Hold = new TaskCompletionSource() };

        var slow = await Run(Alice, "/team/a.docx", nas, cache, docs);
        Assert.Equal(504, Status(slow));
        Assert.Equal("timeout", Code(slow));

        var queued = await Run(Alice, "/team/b.docx", nas, cache, docs);   // the stuck one still holds the only slot
        Assert.Equal(503, Status(queued));
        Assert.Equal("busy", Code(queued));
        docs.Hold.SetResult();
    }

    [Fact]
    public async Task Per_user_home_paths_are_cached_per_user_but_shared_folders_are_shared()
    {
        var nas = WithFile("/home/notes.docx", users: [Alice, Bob]);
        nas.Info[(Alice, "/team/plan.docx")] = nas.Info[(Alice, "/home/notes.docx")] with { Path = "/team/plan.docx" };
        nas.Info[(Bob, "/team/plan.docx")] = nas.Info[(Bob, "/home/notes.docx")] with { Path = "/team/plan.docx" };
        var cache = Cache(); var docs = new Docs();

        await Body(await Run(Alice, "/home/notes.docx", nas, cache, docs));
        await Body(await Run(Bob, "/home/notes.docx", nas, cache, docs));    // same path, size and mtime, different home
        Assert.Equal(2, docs.Word);

        await Body(await Run(Alice, "/team/plan.docx", nas, cache, docs));
        await Body(await Run(Bob, "/team/plan.docx", nas, cache, docs));     // one shared file: converted once
        Assert.Equal(3, docs.Word);
    }

    [Fact]
    public async Task A_NAS_error_is_passed_on_as_502_and_a_missing_path_as_400()
    {
        var nas = new Nas();   // no file registered: DSM answers 408
        var r = await Run(Alice, "/team/gone.docx", nas, Cache(), new Docs());
        Assert.Equal(502, Status(r));
        Assert.Equal(400, Status(await Run(Alice, "  ", nas, Cache(), new Docs())));
    }
}
