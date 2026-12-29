using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;

namespace IPop.Web.Components.Mail;

/// Attaching files to the message that is open: from the computer, photos, camera, a drop, a pasted picture ("Make
/// attachment") and the NAS. An upload belongs to the message it was started in and ends with it (EndUploads).
public partial class MailComposer
{
    private MailMessageUploads? messageUploads;
    /// The open message's own uploads; also the identity of that message for the NAS picker (@key).
    private MailMessageUploads Uploads
    {
        get
        {
            if (messageUploads is null)
            {
                messageUploads = new MailMessageUploads(Auth, Http, JS);
                messageUploads.List.Changed += OnUploadListChanged;
            }
            return messageUploads;
        }
    }

    private bool showSynologyPicker;
    /// The API is copying picked NAS files into this message (goes on when the picker is closed).
    private bool nasAttaching;
    private bool Uploading => nasAttaching || messageUploads?.Running == true;

    /// The open message is going away. What had arrived stays with it (the caller saves the draft), the rest is stopped
    /// and named; a discarded message needs neither.
    private void EndUploads(bool discard = false)
    {
        showSynologyPicker = false;
        nasAttaching = false;
        if (messageUploads is not { } old) return;
        messageUploads = null;
        old.List.Changed -= OnUploadListChanged;
        if (old.End() is not { } left || discard) return;
        if (left.Arrived.Count > 0)
        {
            composerAtts.AddRange(left.Arrived);
            editVersion++;
            dirtySince ??= DateTime.UtcNow;
        }
        if (left.Unfinished.Count > 0) Toasts.Show(MailMessageUploads.NotAttached(left.Unfinished), ToastKind.Warning);
    }

    private async Task TriggerLocalUpload()
    {
        await JS.InvokeVoidAsync("ipop.triggerFileInput", ".outlook-composer .mc-file-input");
    }

    private Task TriggerPhotoUpload() => JS.InvokeVoidAsync("ipop.triggerFileInput", ".outlook-composer .m-mail-photo-input").AsTask();
    private Task TriggerCameraUpload() => JS.InvokeVoidAsync("ipop.triggerFileInput", ".outlook-composer .m-mail-camera-input").AsTask();

    private void OpenSynologyPicker()
    {
        if (!RefuseWhileSending()) showSynologyPicker = true;
    }

    private Task OnLocalFileSelected(InputFileChangeEventArgs e) => UploadPickedAsync(".outlook-composer .mc-file-input");
    private Task OnPhotoSelected(InputFileChangeEventArgs e) => UploadPickedAsync(".outlook-composer .m-mail-photo-input");
    private Task OnCameraSelected(InputFileChangeEventArgs e) => UploadPickedAsync(".outlook-composer .m-mail-camera-input");

    /// What goes out is already fixed: a file added now would be lost without a word.
    private bool RefuseWhileSending()
    {
        if (sending) Toasts.Show("This email is being sent, so files can't be added to it any more.", ToastKind.Info);
        return sending;
    }

    // The browser uploads the picked files itself (MailUploadBridge): up to 500 MB each, with progress.
    private async Task UploadPickedAsync(string inputSelector)
    {
        if (RefuseWhileSending()) { await ForgetPickedAsync(inputSelector); return; }
        var mine = Uploads;
        if (mine.Running)
        {
            Toasts.Show("Wait for the current upload to finish.", ToastKind.Info);
            await ForgetPickedAsync(inputSelector);
            return;
        }
        try
        {
            mine.List.Clear();
            var upload = mine.UploadAsync(inputSelector);
            StateHasChanged();
            if (await upload is not { } r) return;
            if (r.Files.Length > 0) AttachUploaded(r.Files);
            if (r.Errors.Length > 0)
                Toasts.Show(string.Join(" ", r.Errors), r.Files.Length > 0 ? ToastKind.Warning : ToastKind.Error);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"mail upload failed: {ex}");
            Toasts.Show(MailUploadBridge.UploadFailedMessage, ToastKind.Error);
            mine.List.FailUploading("Couldn't be uploaded. Check your connection and try again.");
        }
        finally { StateHasChanged(); }
    }

    /// Refused files must not stay selected: the browser reports no change when the same file is picked again.
    private async Task ForgetPickedAsync(string inputSelector)
    {
        try { await JS.InvokeVoidAsync("ipop.clearFileInput", inputSelector); }
        catch (JSException) { /* a cached page without it: as before */ }
    }

    /// From the NAS picker, which drops its result itself when its message has gone (@key="Uploads").
    private void AttachUploaded(IReadOnlyCollection<MailAttachment> files)
    {
        composerAtts.AddRange(files);
        MarkJustAdded(files);
        OnContentChanged();
        StateHasChanged();
    }

    private void OnNasBusy(bool busy) => nasAttaching = busy;

    // #13: a freshly uploaded chip pops its icon once; the mark clears after the animation.
    private readonly HashSet<Guid> justAdded = [];
    private void MarkJustAdded(IEnumerable<MailAttachment> added)
    {
        var ids = added.Select(a => a.Id).ToList();
        foreach (var id in ids) justAdded.Add(id);
        _ = Task.Delay(700).ContinueWith(_ => InvokeAsync(() => { foreach (var id in ids) justAdded.Remove(id); StateHasChanged(); }));
    }
}
