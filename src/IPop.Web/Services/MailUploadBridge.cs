using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// Mail attachments up to <see cref="MaxFileBytes"/> each. The browser uploads them itself
/// (ipop.mailUploadInput, one XHR per file) so a big file is streamed from disk rather than copied
/// through Blazor's memory; this object gives it the bearer token and receives byte progress.
public sealed class MailUploadBridge(AuthState auth, HttpClient http, IJSRuntime js) : IDisposable
{
    /// Mirrors MailEndpoints.MaxUploadFiles / MaxUploadFileBytes on the API.
    public const int MaxFiles = 20;
    public const long MaxFileBytes = 500L * 1024 * 1024;

    /// What people see when an upload or a send fails: plain Indonesian, no exception text (that goes to the console).
    public const string UploadFailedMessage = "The attachment couldn't be uploaded. Check your connection and try again.";
    public const string SendFailedMessage = "Your email couldn't be sent. Check your connection and try again.";

    public sealed record Result(MailAttachment[] Files, string[] Errors);

    private DotNetObjectReference<MailUploadBridge>? self;
    private Action<long, long>? progress;

    /// Uploads the files currently selected in the InputFile inside <paramref name="inputOrWrapper"/>
    /// (an element or a CSS selector). <paramref name="onProgress"/> gets (sent, total) bytes.
    public async Task<Result> UploadInputAsync(object inputOrWrapper, Action<long, long>? onProgress = null)
    {
        progress = onProgress;
        self ??= DotNetObjectReference.Create(this);
        var url = new Uri(http.BaseAddress!, "/api/mail/attachments/upload").ToString();
        var r = await js.InvokeAsync<Result?>("ipop.mailUploadInput", TimeSpan.FromHours(2),
            inputOrWrapper, url, self, MaxFiles, MaxFileBytes);
        return r ?? new Result([], [UploadFailedMessage]);
    }

    [JSInvokable]
    public async Task<string?> Token(bool refresh)
    {
        if (refresh) await auth.TryRestoreAsync();
        return auth.AccessToken;
    }

    /// Per-file rows for the inline composer; null for callers that only want the totals.
    public MailUploadList? Track { get; set; }

    [JSInvokable]
    public void Queue(MailUploadList.Planned[] plan) => Track?.Queue(plan);

    [JSInvokable]
    public void FileProgress(int index, long loaded) => Track?.Progress(index, loaded);

    [JSInvokable]
    public void FileDone(int index, MailAttachment? attachment, string? error) => Track?.Done(index, attachment, error);

    [JSInvokable]
    public void Progress(long sent, long total) => progress?.Invoke(sent, total);

    public static string Percent(long sent, long total) =>
        total <= 0 ? "" : $"{Math.Clamp(sent * 100 / total, 0, 100)}%";

    public void Dispose() => self?.Dispose();
}
