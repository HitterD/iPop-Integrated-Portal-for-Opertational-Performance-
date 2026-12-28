using IPop.Web.Services;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

// What the editor's refusals say, and holding them back while this tab moves the page to Trash.
public partial class Notes
{
    /// Pages this tab is moving to Trash right now. The server sends "noteAccessLost" to every live connection on them,
    /// this one included, before or after it answers the DELETE.
    private readonly HashSet<Guid> trashing = [];
    /// A refusal held back meanwhile, with the page it was about: said after all if the delete fails.
    private (Guid Page, bool Unsaved)? heldRefusal;

    /// The open page, or a parent of it, is being moved to Trash by this tab.
    private bool LeavingForTrash => note is { } n && (trashing.Contains(n.Id) || n.Breadcrumb.Any(c => trashing.Contains(c.Id)));

    /// The delete failed, so we trashed nothing and a held refusal was real (someone else took the page away). Said only
    /// while that page is still the open one: it would otherwise land on whatever the person moved to meanwhile.
    private void SayHeldRefusal()
    {
        if (heldRefusal is { } held && note?.Id == held.Page) OnRefused("not_found", held.Unsaved);
    }

    /// The server refused this page's edits for good (share removed, page deleted, or an update it will never accept).
    /// The editor is already read-only; say why, and whether recent typing was lost, instead of a silent endless "Offline".
    [JSInvokable]
    public void OnRefused(string reason, bool unsaved)
    {
        // Our own Move to Trash, not someone taking the page away: TrashById speaks for it.
        if (reason == "not_found" && note is not null && LeavingForTrash) { heldRefusal = (note.Id, unsaved); return; }
        if (pop is Pop.Style or Pop.Emoji or Pop.Template or Pop.Repeat) pop = Pop.None;
        if (reason == "locked" && note is not null)
        {
            saveState = "locked";
            note = note with { LockedAt = note.LockedAt ?? DateTime.UtcNow };
        }
        else if (reason == "forbidden" && note is not null)
        {
            saveState = "saved";
            note = note with { Access = "view" };
        }
        else if (reason == "not_found" && note is not null)
        {
            pageError = "not_found";
        }
        var why = reason switch
        {
            "not_found" => "You no longer have access to this page",
            "invalid_update" => "That change is too large to save — try pasting it in smaller parts",
            "locked" => "This page was locked, so your last change wasn't saved",
            _ => "You no longer have edit access to this page",
        };
        Toasts.Show(unsaved ? $"{why}. Your last changes were not saved — copy them before leaving." : why + ".", ToastKind.Error);
        StateHasChanged();
    }
}
