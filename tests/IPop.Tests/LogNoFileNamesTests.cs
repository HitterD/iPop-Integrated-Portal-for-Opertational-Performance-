using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using IPop.Api.Endpoints;
using IPop.Application.Attachments;
using IPop.Application.Email;
using IPop.Application.Files;
using IPop.Application.Mail;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Email;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Item 496: a file name, a path, a subject or an address never reaches the server log. Ids, the extension and the cause do.
public class LogNoFileNamesTests : IDisposable
{
    private const string Name = "Slip Gaji Budi Hartono", Address = "budi.hartono@example.com";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipop-lognames-" + Guid.NewGuid().ToString("N"));
    private readonly TestDb _t = new();
    private readonly ChatLogCapture _log = new();
    private readonly List<Action> _unlock = [];

    public LogNoFileNamesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var unlock in _unlock) unlock();
        _t.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }

    private string All() => string.Join("\n", _log.Lines.Select(l => l.Text));

    private void AssertNothingPersonal()
    {
        Assert.DoesNotContain("Budi", All(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hartono", All(), StringComparison.OrdinalIgnoreCase);
    }

    private ILogger Logger(string category = "IPop.Test") => new ChatLogger(_log, category);
    private ILogger<T> Logger<T>() => LoggerFactory.Create(b => b.AddProvider(_log)).CreateLogger<T>();

    [Theory]
    [InlineData("Slip Gaji Budi.PDF", "pdf")]
    [InlineData("/ict/Budi/a.xlsx", "xlsx")]
    [InlineData("Surat.Budi Hartono", "-")]
    [InlineData("tanpa-ekstensi", "-")]
    [InlineData("/ict/folder.v2/Budi", "-")]
    [InlineData(null, "-")]
    public void Only_a_short_plain_extension_is_taken_from_a_name(string? name, string expected)
        => Assert.Equal(expected, ChatLogText.Extension(name));

    // ── Mail ──

    [Theory]
    [InlineData("download")]
    [InlineData("thumbnail")]
    public async Task Unreadable_local_mail_attachment_logs_its_id_and_not_its_path(string route)
    {
        var user = _t.AddUser("LN1");
        var rel = $"mail-files/{user.Id:N}/{Guid.NewGuid():N}_{Name}.png";
        var full = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "x");
        var a = new MailAttachment
        {
            Id = Guid.NewGuid(), UploaderId = user.Id, FileName = $"{Name}.png", FileSize = 1, MimeType = "image/png",
            SynologyServer = "local", SynologyPath = rel, ThumbnailPath = rel, CreatedAt = DateTime.UtcNow,
        };
        _t.Db.MailAttachments.Add(a);
        await _t.Db.SaveChangesAsync();
        var held = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.None);
        _unlock.Add(held.Dispose);

        await using var host = await MailHost(ChatLogNas.Fake(hasAccount: false));
        var res = await host.Client.SendAsync(As(user, HttpMethod.Get, $"/api/mail/attachments/{a.Id}/{route}"));

        Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
        Assert.Contains("server_error", await res.Content.ReadAsStringAsync());
        Assert.Contains(a.Id.ToString(), All());
        AssertNothingPersonal();
    }

    [Fact]
    public async Task Mail_upload_the_NAS_refuses_logs_the_stored_id_and_extension_only()
    {
        var user = _t.AddUser("LN2");
        var nas = ChatLogNas.Fake(upload: (dir, file) => new SynoException($"Synology HTTP 500: {{\"path\":\"{dir}/{file}\"}}", 1800));
        await using var host = await MailHost(nas);
        var form = new MultipartFormDataContent();
        var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(content, "files", $"{Name}.pdf");
        var req = As(user, HttpMethod.Post, "/api/mail/attachments/upload");
        req.Content = form;

        var res = await host.Client.SendAsync(req);

        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        var stored = Path.GetFileName((await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(_t.Verify().MailAttachments)).SynologyPath);
        var line = Assert.Single(_log.Lines, l => l.Text.Contains("falling back to local storage")).Text;
        Assert.Contains(stored[..32], line);
        Assert.Contains("pdf", line);
        Assert.Contains("SynoException (code 1800", line);
        AssertNothingPersonal();
    }

    [Fact]
    public async Task Mail_upload_the_local_disk_refuses_logs_the_stored_id_and_extension_only()
    {
        var user = _t.AddUser("LN4");
        var dir = Path.Combine(_root, "mail-files", user.Id.ToString("N"));
        Directory.CreateDirectory(dir);
        if (!RefuseNewFiles(dir)) return;
        await using var host = await MailHost(ChatLogNas.Fake(hasAccount: false));
        var form = new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3]), "files", $"{Name}.pdf" } };
        var req = As(user, HttpMethod.Post, "/api/mail/attachments/upload");
        req.Content = form;

        var res = await host.Client.SendAsync(req);

        Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
        var line = Assert.Single(_log.Lines, l => l.Category == "MailEndpoints").Text;
        Assert.Matches("stored file [0-9a-f]{32} \\(\\.pdf\\)", line);
        Assert.Contains("UnauthorizedAccessException", line);
        AssertNothingPersonal();   // every category, so also what the server logs for the unhandled exception
    }

    /// Creating a file in the folder fails until the test ends. False where nothing can refuse it (root).
    private bool RefuseNewFiles(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            var folder = new DirectoryInfo(dir);
            var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
            var acl = folder.GetAccessControl();
            acl.AddAccessRule(rule);
            folder.SetAccessControl(acl);
            _unlock.Add(() => { if (!OperatingSystem.IsWindows()) return; acl.RemoveAccessRule(rule); folder.SetAccessControl(acl); });
            return true;
        }
        if (Environment.IsPrivilegedProcess) return false;
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        _unlock.Add(() => { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); });
        return true;
    }

    [Theory]
    [InlineData("local")]
    [InlineData("spj")]
    public async Task Mail_cleanup_that_cannot_delete_logs_the_attachment_id(string server)
    {
        if (server == "local" && !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess) return;   // root deletes anything
        var dir = Path.Combine(_root, "mail-files", "u");
        var rel = $"mail-files/u/{Name}.pdf";
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(_root, rel), "x");
        var a = new MailAttachment
        {
            Id = Guid.NewGuid(), FileName = $"{Name}.pdf", FileSize = 1, MimeType = "application/pdf",
            SynologyServer = server, SynologyPath = rel, CreatedAt = DateTime.UtcNow.AddDays(-30),
        };
        _t.Db.MailAttachments.Add(a);
        await _t.Db.SaveChangesAsync();
        if (server == "local")
        {
            if (OperatingSystem.IsWindows())
            {
                var held = new FileStream(Path.Combine(_root, rel), FileMode.Open, FileAccess.Read, FileShare.None);
                _unlock.Add(held.Dispose);
            }
            else
            {
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                _unlock.Add(() => File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            }
        }
        var nas = ChatLogNas.Fake(delete: path => new SynoException($"Could not delete {path}", 407));

        var removed = await MailAttachmentGcWorker.RunOnceAsync(_t.Verify(), nas, _root, DateTime.UtcNow, Logger(), default);

        Assert.Equal(0, removed);
        var line = Assert.Single(_log.Lines).Text;
        Assert.Contains(a.Id.ToString(), line);
        Assert.Contains("pdf", line);
        AssertNothingPersonal();
    }

    // ── OnlyOffice ──

    private const string JwtKey = "unit-test-jwt-key-0123456789-0123456789", DocSecret = "unit-test-onlyoffice-secret-0123456789abcdef";

    public class DocNas : DispatchProxy
    {
        public bool CanWrite;
        public Exception? Upload, Check;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IFileAccessService.CanWriteAsync) => Check is null ? Task.FromResult(CanWrite) : Task.FromException<bool>(Check),
            nameof(IFileAccessService.UploadAsync) => Upload is null ? Task.CompletedTask : Task.FromException(Upload),
            _ => throw new NotSupportedException(method.Name),
        };
    }

    private sealed class DocServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });
    }

    [Theory]
    [InlineData("unsigned")]
    [InlineData("refused")]
    [InlineData("check-failed")]
    [InlineData("saved")]
    [InlineData("upload-failed")]
    public async Task OnlyOffice_callback_logs_ids_and_extension_not_the_document_path(string outcome)
    {
        var user = _t.AddUser("LN3");
        var path = $"/ict/{Name}/{Name}.docx";
        var proxy = DispatchProxy.Create<IFileAccessService, DocNas>();
        var nas = (DocNas)(object)proxy;
        nas.CanWrite = outcome is "saved" or "upload-failed";
        if (outcome == "check-failed") nas.Check = new SynoException($"Synology error 407 on {path}", 407);
        if (outcome == "upload-failed") nas.Upload = new IOException($"Could not write {path}");

        await using var host = await Start(b =>
        {
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = JwtKey, ["OnlyOffice:JwtSecret"] = DocSecret });
            b.Services.AddSingleton(proxy);
            b.Services.AddSingleton(new HttpClient(new DocServer()));
            b.Services.AddSingleton(typeof(IRealtime), MailStub<IRealtime>());
            b.Services.AddScoped<KeptEdits>();
        }, app => app.MapOnlyOffice());

        var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var cfg = host.App.Services.GetRequiredService<IConfiguration>();
        var token = OnlyOfficeEndpoints.CreateFileToken(OnlyOfficeEndpoints.LinkKey(cfg), user.Id, "spj", path, exp);
        var url = $"/api/onlyoffice/callback?server=spj&path={Uri.EscapeDataString(path)}&userId={user.Id}&exp={exp}&token={token}";
        var body = new JsonObject { ["status"] = 2, ["key"] = "doc-key-1", ["history"] = new JsonObject { ["changes"] = new JsonArray(new JsonObject { ["user"] = new JsonObject { ["id"] = user.Id.ToString() } }) }, ["url"] = "http://localhost:8088/cache/files/x" };
        var signed = OnlyOfficeJwt.Sign(body, DocSecret, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
        var res = await host.Client.PostAsJsonAsync(url, new JsonObject { ["token"] = outcome == "unsigned" ? "nope" : signed });

        Assert.True(res.StatusCode is HttpStatusCode.OK or HttpStatusCode.Forbidden, $"{(int)res.StatusCode}");
        var ours = _log.Lines.Where(l => l.Category == "OnlyOfficeEndpoints").Select(l => l.Text).ToArray();
        Assert.NotEmpty(ours);
        Assert.All(ours, l => Assert.Contains("docx", l));
        Assert.Contains(user.Id.ToString(), All());
        if (outcome != "unsigned") Assert.Contains("doc-key-1", All());
        if (outcome == "upload-failed") Assert.Contains("IOException", All());
        if (outcome == "check-failed") Assert.Contains("SynoException (code 407", All());
        AssertNothingPersonal();
    }

    // ── Email ──

    [Fact]
    public async Task Email_that_is_not_sent_logs_neither_address_nor_subject()
    {
        var msg = new EmailMessage([Address], $"Reset password {Name}", "<p>x</p>");
        var store = new SmtpSettingsStore(_t.Db, new SmtpOptions(), new EphemeralDataProtectionProvider());

        // Not configured is an error to the caller: the outbox must keep the mail, not record it as sent.
        await Assert.ThrowsAsync<NotConfiguredException>(() => new SmtpEmailSender(store, Logger<SmtpEmailSender>()).SendAsync(msg));
        await new LogEmailSender(Logger<LogEmailSender>()).SendAsync(msg);

        Assert.Equal(2, _log.Lines.Count);
        Assert.All(_log.Lines, l => Assert.Contains("1 recipient", l.Text));
        AssertNothingPersonal();
    }

    private sealed class RejectingSender : IEmailSender
    {
        public Task SendAsync(EmailMessage msg, CancellationToken ct = default) => throw new MailKit.Net.Smtp.SmtpCommandException(
            MailKit.Net.Smtp.SmtpErrorCode.RecipientNotAccepted, MailKit.Net.Smtp.SmtpStatusCode.MailboxUnavailable,
            MimeKit.MailboxAddress.Parse(Address), $"5.1.1 <{Address}>: user unknown");
    }

    [Fact]
    public async Task Rejected_email_logs_its_id_and_the_SMTP_status_not_the_address()
    {
        await new DbEmailQueue(_t.Db).EnqueueAsync(new EmailMessage([Address], Name, "<p>x</p>"));
        var processor = new EmailOutboxProcessor(_t.Db, new RejectingSender(), Logger<EmailOutboxProcessor>());

        await processor.ProcessDueAsync(DateTime.UtcNow.AddMinutes(1));

        var row = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(_t.Verify().EmailOutbox);
        Assert.Equal("smtp-550", row.LastError);   // the status code only: the server's answer quotes the address
        var line = Assert.Single(_log.Lines).Text;
        Assert.Contains(row.Id.ToString(), line);
        Assert.Contains("MailboxUnavailable", line);
        AssertNothingPersonal();
    }

    // ── loopback host ──

    private static T MailStub<T>() where T : class => DispatchProxy.Create<T, MailNikPrivacyTests.NullProxy>();

    private static HttpRequestMessage As(User user, HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Add("X-Test-Sub", user.Id.ToString());
        return req;
    }

    private Task<Running> MailHost(IFileAccessService nas) => Start(b =>
    {
        b.Services.AddScoped<IMailService>(sp => new MailService(sp.GetRequiredService<IPopDbContext>()));
        b.Services.AddSingleton(nas);
        b.Services.AddSingleton(MailStub<IAttachmentStore>());
        b.Services.AddSingleton(MailStub<IRealtime>());
        b.Services.AddSingleton((IPop.Infrastructure.Documents.MailPdfRenderer)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(IPop.Infrastructure.Documents.MailPdfRenderer)));
        b.Services.AddSingleton(new AttachmentFileCache(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Attachments:CacheDir"] = Path.Combine(_root, "cache") }).Build()));
    }, app => app.MapMail());

    private async Task<Running> Start(Action<WebApplicationBuilder> services, Action<WebApplication> map)
    {
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _root });
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Logging.AddProvider(_log);
        b.Logging.AddFilter("Microsoft", LogLevel.Warning);
        b.Services.AddScoped(_ => new IPopDbContext(_t.Options));
        b.Services.AddMemoryCache();
        b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        services(b);
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        map(app);
        await app.StartAsync();
        return new Running(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private sealed record Running(WebApplication App, HttpClient Client) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { Client.Dispose(); await App.StopAsync(); await App.DisposeAsync(); }
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Sub", out var sub)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new[] { new Claim(ClaimTypes.NameIdentifier, sub.ToString()), new Claim(ClaimTypes.Role, "Employee") };
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
