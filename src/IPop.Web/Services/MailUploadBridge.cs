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
    private readonly string id = Guid.NewGuid().ToString("N");

    /// Uploads the files currently selected in the InputFile inside <paramref name="inputOrWrapper"/>
    /// (an element or a CSS selector).
    public async Task<Result> UploadInputAsync(object inputOrWrapper)
    {
        self ??= DotNetObjectReference.Create(this);
        var url = new Uri(http.BaseAddress!, "/api/mail/attachments/upload").ToString();
        var r = await js.InvokeAsync<Result?>("ipop.mailUploadInput", TimeSpan.FromHours(2),
            inputOrWrapper, url, self, MaxFiles, MaxFileBytes, id);
        return r ?? new Result([], [UploadFailedMessage]);
    }

    /// Stops this bridge's upload in the browser; files that already arrived are kept by the server until its clean-up.
    public async Task CancelAsync()
    {
        try { await js.InvokeVoidAsync("ipop.mailCancelUpload", id); }
        catch (Exception e) when (e is JSException or JSDisconnectedException or OperationCanceledException or InvalidOperationException) { }
    }

    [JSInvokable]
    public async Task<string?> Token(bool refresh)
    {
        if (refresh) await auth.TryRestoreAsync();
        return auth.AccessToken;
    }

    /// The per-file rows this upload reports into.
    public MailUploadList? Track { get; set; }

    [JSInvokable]
    public void Queue(MailUploadList.Planned[] plan) => Track?.Queue(plan);

    [JSInvokable]
    public void FileProgress(int index, long loaded) => Track?.Progress(index, loaded);

    [JSInvokable]
    public void FileDone(int index, MailAttachment? attachment, string? error) => Track?.Done(index, attachment, error);

    public void Dispose() => self?.Dispose();
}
