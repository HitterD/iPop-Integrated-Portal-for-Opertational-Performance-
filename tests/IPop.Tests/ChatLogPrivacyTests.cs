using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace IPop.Tests;

/// The server log is readable outside iPop (Grafana, 14 days): a chat file may leave ids there, never the name the sender gave it.
/// A stored path ends in that name and an I/O or NAS exception can quote the path, so neither belongs in a line.
/// Real /api/chat endpoints on a loopback host; only the NAS is a stand-in.
public class ChatLogPrivacyTests : IDisposable
{
    private const string Name = "Slip Gaji Budi Hartono", RoomName = "Line 2";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipop-chatlog-" + Guid.NewGuid().ToString("N"));
    private readonly ChatNikPrivacyWorld _w = new();
    private readonly Capture _log = new();

    public ChatLogPrivacyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _w.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }

    private Task<(WebApplication App, HttpClient Client)> Start(IFileAccessService files) => _w.StartAsync(configure: b =>
    {
        b.Environment.ContentRootPath = _root;
        b.Logging.AddProvider(_log).SetMinimumLevel(LogLevel.Trace).AddFilter("Microsoft", LogLevel.Warning);
        b.Services.AddSingleton(files);
    });

    private async Task<HttpResponseMessage> Upload(HttpClient client, string fileName, byte[] bytes, string mime)
    {
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue(mime);
        var form = new MultipartFormDataContent { { new StringContent(_w.Group.Id.ToString()), "roomId" }, { part, "files", fileName } };
        using var req = ChatNikPrivacyWorld.Req(HttpMethod.Post, "/api/chat/attachments/upload", ChatNikPrivacyWorld.MeNik);
        req.Content = form;
        return await client.SendAsync(req);
    }

    [Fact]
    public async Task Undecodable_picture_kept_on_local_disk_logs_attachment_and_room_ids()
    {
        var (app, client) = await Start(Nas.Fake(hasAccount: false));
        await using var _ = app;

        var res = await Upload(client, $"{Name}.png", "not a picture"u8.ToArray(), "image/png");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var id = _w.T.Verify().ChatAttachments.Single(a => a.FileName == $"{Name}.png").Id.ToString();
        var lines = _log.Chat();
        Assert.Contains(lines, l => l.Contains("No thumbnail") && l.Contains(id));
        Assert.Contains(lines, l => l.Contains("local disk") && l.Contains(id) && l.Contains(_w.Group.Id.ToString()));
        AssertNothingPersonal();
    }

    [Fact]
    public async Task Failed_NAS_upload_logs_ids_and_the_failure_only()
    {
        // DSM answers quote the path it refused, and the path ends in the sender's file name.
        var (app, client) = await Start(Nas.Fake(upload: (dir, file) => new SynoException($"Synology HTTP 500: {{\"path\":\"{dir}/{file}\"}}", 1800)));
        await using var _ = app;

        var res = await Upload(client, $"{Name}.pdf", [1, 2, 3], "application/pdf");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        var line = Assert.Single(_log.Chat(), l => l.Contains("upload failed"));
        Assert.Contains(_w.Group.Id.ToString(), line);
        Assert.Contains("SynoException (code 1800", line);
        AssertNothingPersonal();
    }

    [Fact]
    public async Task Failed_video_poster_logs_the_attachment_id_and_the_failure_only()
    {
        var message = _w.T.AddMessage(_w.Group.Id, _w.Me.Id, "(attachment)");
        var video = Attachment(message.Id, $"/home/chat/{_w.Group.Id}/{Guid.NewGuid():N}_{Name}.mp4", $"{Name}.mp4", "video/mp4");
        var (app, client) = await Start(Nas.Fake(upload: (dir, file) => new IOException($"Could not write {dir}/{file}")));
        await using var _ = app;

        using var image = new Image<Rgba32>(32, 18);
        using var png = new MemoryStream();
        image.SaveAsPng(png);
        using var req = ChatNikPrivacyWorld.Req(HttpMethod.Post, $"/api/chat/attachments/{video.Id}/video-metadata", ChatNikPrivacyWorld.MeNik);
        req.Content = new MultipartFormDataContent { { new ByteArrayContent(png.ToArray()), "poster", "poster.png" } };
        var res = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        var line = Assert.Single(_log.Chat(), l => l.Contains("video poster"));
        Assert.Contains(video.Id.ToString(), line);
        Assert.Contains("IOException", line);
        AssertNothingPersonal();
    }

    [Fact]
    public async Task Leftover_file_of_a_deleted_room_is_logged_by_its_stored_id()
    {
        var stored = Guid.NewGuid().ToString("N");
        var message = _w.T.AddMessage(_w.Group.Id, _w.Me.Id, "(attachment)");
        Attachment(message.Id, $"/home/chat/{_w.Group.Id}/{stored}_{Name}.pdf", $"{Name}.pdf", "application/pdf");
        var (app, client) = await Start(Nas.Fake(delete: path => new SynoException($"Synology error 1800 at {path}", 1800)));
        await using var _ = app;

        var res = await client.SendAsync(ChatNikPrivacyWorld.Req(HttpMethod.Post, $"/api/chat/rooms/{_w.Group.Id}/delete-for-everyone",
            ChatNikPrivacyWorld.MeNik, body: new { confirmName = RoomName }));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var line = Assert.Single(_log.Chat(), l => l.Contains("Could not delete"));
        Assert.Contains(stored, line);
        Assert.Contains(_w.Group.Id.ToString(), line);
        AssertNothingPersonal();
    }

    /// The fallback write on the server: its I/O errors quote the full path, which the framework would log if they escaped.
    [Fact]
    public async Task Failed_local_write_answers_storage_unavailable_and_logs_ids_only()
    {
        var attachmentId = Guid.NewGuid();
        var unique = $"{attachmentId:N}_{Name}.pdf";
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging(b => b.AddProvider(_log)).BuildServiceProvider() };
        var file = new FormFile(new Unreadable(Path.Combine(_root, unique)), 0, 3, "files", $"{Name}.pdf");
        var env = new Env(_root);

        var stored = await ChatEndpoints.StoreAttachmentBytesAsync(http, Nas.Fake(hasAccount: false), env, _w.Group.Id,
            "/home/chat/room", unique, attachmentId, file, null, null, false, default);

        Assert.Equal(503, Assert.IsAssignableFrom<IStatusCodeHttpResult>(stored.Error).StatusCode);
        var line = Assert.Single(_log.Chat(), l => l.Contains("local disk write failed"));
        Assert.Contains(_w.Group.Id.ToString(), line);
        Assert.Contains(attachmentId.ToString(), line);
        AssertNothingPersonal();
    }

    [Theory]
    [InlineData("spj")]
    [InlineData("local")]
    public async Task Attachment_clean_up_that_fails_logs_the_attachment_id_only(string server)
    {
        var stored = Guid.NewGuid().ToString("N");
        var path = server == "local" ? $"chat-files/room/{stored}_{Name}.pdf" : $"/home/chat/room/{stored}_{Name}.pdf";
        var attachment = Attachment(null, path, $"{Name}.pdf", "application/pdf", server, DateTime.UtcNow.AddDays(-3));
        var log = new Logger(_log, "IPop.Infrastructure.Chat.ChatAttachmentGcWorker");
        FileStream? held = null;
        if (server == "local")
        {
            // A read-only file cannot be deleted on Windows and a read-only folder keeps it on Linux.
            var full = Path.Combine(_root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "x");
            if (OperatingSystem.IsWindows()) held = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.None);
            else File.SetUnixFileMode(Path.GetDirectoryName(full)!, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        try
        {
            await ChatAttachmentGcWorker.RunOnceAsync(_w.T.Verify(), Nas.Fake(delete: p => new SynoException($"Synology error 1800 at {p}", 1800)),
                _root, DateTime.UtcNow, log, default);
        }
        finally
        {
            held?.Dispose();
            if (server == "local" && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(_root, "chat-files", "room"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var line = Assert.Single(_log.Chat());
        Assert.Contains(attachment.Id.ToString(), line);
        AssertNothingPersonal();
    }

    private ChatAttachment Attachment(Guid? messageId, string path, string fileName, string mime, string server = "spj", DateTime? created = null)
    {
        var a = new ChatAttachment
        {
            Id = Guid.NewGuid(), MessageId = messageId, FileName = fileName, FileSize = 3, MimeType = mime,
            SynologyServer = server, SynologyPath = path, CreatedAt = created ?? DateTime.UtcNow,
        };
        _w.T.Db.ChatAttachments.Add(a);
        _w.T.Db.SaveChanges();
        return a;
    }

    private void AssertNothingPersonal()
    {
        foreach (var (_, text) in _log.Lines)
            foreach (var secret in new[] { Name, "Budi Hartono", "Slip Gaji", RoomName })
                Assert.DoesNotContain(secret, text);
    }

    private sealed class Unreadable(string path) : MemoryStream(new byte[3])
    {
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken ct) => throw new IOException($"The process cannot access the file '{path}'.");
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException($"The process cannot access the file '{path}'.");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => throw new IOException($"The process cannot access the file '{path}'.");
    }

    private sealed class Env(string root) : IWebHostEnvironment
    {
        public string ContentRootPath { get; set; } = root;
        public string WebRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "IPop.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    /// Everything a sink could store, from every category: the rendered line, each structured value and the exception.
    private sealed class Capture : ILoggerProvider
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<(string Category, string Text)> Lines = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public string[] Chat() => Lines.Where(l => l.Category == "ChatEndpoints" || l.Category.StartsWith("IPop.", StringComparison.Ordinal)).Select(l => l.Text).ToArray();
        public void Dispose() { }
    }

    private sealed class Logger(Capture capture, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> kv ? string.Join(" ", kv.Select(p => $"{p.Key}={p.Value}")) : "";
            capture.Lines.Enqueue((category, $"{formatter(state, ex)} {values} {ex}"));
        }
    }

    /// The NAS as chat sees it through IFileAccessService: a service account whose upload or delete fails the way the test says.
    public class Nas : DispatchProxy
    {
        private bool _hasAccount;
        private Func<string, string, Exception>? _upload;
        private Func<string, Exception>? _delete;

        public static IFileAccessService Fake(bool hasAccount = true, Func<string, string, Exception>? upload = null, Func<string, Exception>? delete = null)
        {
            var proxy = Create<IFileAccessService, Nas>();
            var nas = (Nas)(object)proxy;
            (nas._hasAccount, nas._upload, nas._delete) = (hasAccount, upload, delete);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_HasServiceAccount" => _hasAccount,
            "get_ServiceServer" => "spj",
            nameof(IFileAccessService.UploadAsServiceAsync) => Task.FromException(_upload!((string)args![0]!, (string)args[1]!)),
            nameof(IFileAccessService.DeleteAsServiceAsync) => Task.FromException(_delete!((string)args![0]!)),
            _ => throw new NotSupportedException(method.Name),
        };
    }
}
