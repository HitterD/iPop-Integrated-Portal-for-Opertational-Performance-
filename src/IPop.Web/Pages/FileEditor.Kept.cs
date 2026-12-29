using IPop.Web.Components.Files;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

// A save that did not reach the NAS (approved mockup ipop-files-rejected-save): "Not saved", the strip above the editor, and
// closing the document to get a copy. The Document Server keeps the copy only after everyone has closed the document.
public partial class FileEditor
{
    /// How long "Preparing…" is shown before the page says that it takes longer. Normally the copy is there after 6 to 9 s.
    internal static TimeSpan SlowAfter { get; set; } = TimeSpan.FromSeconds(20);
    internal static TimeSpan AskEvery { get; set; } = TimeSpan.FromSeconds(3);

    private KeptEditDto? kept;
    private KeptStep keptStep;
    private bool unsaved;   // the last Save pressed here did not reach the NAS, or the document was opened from a kept copy
    private string? openFile;
    private IDisposable? keptSub, saveSub;
    private readonly CancellationTokenSource keptStop = new();

    private bool NotSaved => kept is not null || unsaved;

    /// The page is reused when only the address changes: nothing of the previous document may stay.
    private void ForgetPreviousFile()
    {
        var file = $"{ServerParam}\n{PathParam}\n{ModeParam}";
        if (file == openFile) return;
        openFile = file;
        (kept, keptStep, unsaved) = (null, KeptStep.None, false);
    }

    private void WatchKeptEdits()
    {
        keptSub = KeptEditCopies.OnChanged(Auth, item => _ = InvokeAsync(() => OnKeptEdit(item)));
        saveSub = KeptEditCopies.OnSave(Auth, save => _ = InvokeAsync(() => OnDocumentSave(save)));
        Auth.ConnectionStateChanged += OnKeptConnection;
    }

    internal void OnDocumentSave(DocumentSaveDto save)
    {
        if (ViewOnly || !IsThisFile(save.Server, save.Path)) return;
        unsaved = !save.Saved;
        // The copy may still be listed until the document is closed, but everything typed here is on the NAS now.
        if (save.Saved && keptStep == KeptStep.None) kept = null;
        StateHasChanged();
    }

    private void StopKeptEdits()
    {
        Auth.ConnectionStateChanged -= OnKeptConnection;
        keptSub?.Dispose();
        saveSub?.Dispose();
        keptStop.Cancel();
    }

    /// Events sent while the connection was down are lost: ask once when it is back.
    private void OnKeptConnection()
    {
        if (Auth.ConnectionState != DirectoryConnectionState.Live || ViewOnly || kept is not null || isConnecting) return;
        _ = InvokeAsync(async () =>
        {
            if ((await KeptEditCopies.ListAsync(Auth)).Find(k => k.State == "editing" && IsThisFile(k)) is { } item) await OnKeptEdit(item);
        });
    }

    private bool IsThisFile(KeptEditDto item) => IsThisFile(item.Server, $"{item.Folder.TrimEnd('/')}/{item.FileName}");
    private bool IsThisFile(string server, string path) => server.Equals(ServerParam?.Trim(), StringComparison.OrdinalIgnoreCase) && path == PathParam?.Trim();

    internal async Task OnKeptEdit(KeptEditDto item)
    {
        if (kept is null ? ViewOnly || item.State != "editing" || !IsThisFile(item) : item.Id != kept.Id) return;
        if (keptStep == KeptStep.None)
        {
            // Saved after all: the user signed in with the first account again. "available" while the editor is open here means
            // that this copy was closed somewhere else; the edits of this page are still not saved.
            kept = item.State == "saved" ? null : item;
            if (kept is null) unsaved = false;
        }
        else if (keptStep is KeptStep.Preparing or KeptStep.Slow && IsAnswer(item))
        {
            kept = item;
            keptStep = KeptStep.Copy;
        }
        StateHasChanged();
        await JS.InvokeVoidAsync("ipop.icons");
    }

    /// An "available" from before closing is an earlier copy, without the last edits: the document was opened from it.
    private bool IsAnswer(KeptEditDto item) =>
        item.State != "editing" && (!item.HasCopy || item.RefusedAt > kept!.RefusedAt.AddMilliseconds(1));

    private async Task CloseForCopy()
    {
        if (kept is null || keptStep != KeptStep.None) return;
        var id = kept.Id;
        keptStep = KeptStep.Preparing;
        StateHasChanged();
        await JS.InvokeVoidAsync("ipop.destroyOnlyOffice", PlaceholderId);
        var since = DateTime.UtcNow;
        // The event normally comes first; asking covers a lost connection or a callback lost during a deploy.
        try
        {
            while (keptStep is KeptStep.Preparing or KeptStep.Slow)
            {
                await Task.Delay(AskEvery, keptStop.Token);
                if (keptStep is not (KeptStep.Preparing or KeptStep.Slow) || kept?.Id != id) return;   // answered, or another file
                if ((await KeptEditCopies.GetAsync(Auth, id)).Item is { } item && kept?.Id == id && IsAnswer(item)) { await OnKeptEdit(item); return; }
                if (keptStep == KeptStep.Preparing && DateTime.UtcNow - since >= SlowAfter) { keptStep = KeptStep.Slow; StateHasChanged(); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task BackToFolder()
    {
        if (Phone.IsPhone) BackToPhoneFiles(); else await CloseEditor();
    }
}
