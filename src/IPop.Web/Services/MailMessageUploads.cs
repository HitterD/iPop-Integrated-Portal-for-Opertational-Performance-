using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// The uploads of ONE message (item 937). The composer and the inline reply are reused for one message after another, so
/// each message gets its own of these: its own rows, its own channel to the browser. A result that comes late has no way
/// into the message that is on screen by then.
public sealed class MailMessageUploads
{
    /// <summary>What an upload cut short leaves: the files that had arrived, and the names of the ones that had not.</summary>
    public sealed record Leftover(IReadOnlyList<MailAttachment> Arrived, IReadOnlyList<string> Unfinished);

    private readonly MailUploadBridge bridge;
    private bool ended;

    public MailMessageUploads(AuthState auth, HttpClient http, IJSRuntime js) => bridge = new MailUploadBridge(auth, http, js) { Track = List };

    public MailUploadList List { get; } = new();
    public bool Running { get; private set; }

    /// Uploads what is selected in the InputFile. Null when the message ended first: there is nobody left to give it to.
    public async Task<MailUploadBridge.Result?> UploadAsync(object inputOrWrapper)
    {
        Running = true;
        try
        {
            var result = await bridge.UploadInputAsync(inputOrWrapper);
            return ended ? null : result;
        }
        catch (Exception) when (ended) { return null; }
        finally
        {
            Running = false;
            if (ended) bridge.Dispose();
        }
    }

    /// The message is closed, sent, discarded or left: stops what is still going. Null when nothing was.
    public Leftover? End()
    {
        if (ended) return null;
        ended = true;
        if (!Running) { bridge.Dispose(); return null; }
        _ = bridge.CancelAsync();
        return new(List.Attached, List.Items.Where(i => i.State == MailUploadState.Uploading).Select(i => i.Name).ToList());
    }

    public static string NotAttached(IReadOnlyCollection<string> names) => names.Count == 1
        ? $"{names.First()} wasn't attached: its email was closed before the upload finished."
        : $"{names.Count} files weren't attached, their email was closed before the upload finished: {string.Join(", ", names)}.";
}
