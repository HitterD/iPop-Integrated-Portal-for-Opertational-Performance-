using IPop.Application.Hub;

namespace IPop.Web.Components.HubUi;

/// How the replies of the open topic are shown (BIGIS 359): the focused view, folded groups, the "New" marks and the
/// linked post. Kept here, not in the topic DTO, because every "hubChanged" reloads the topic.
public sealed partial class HubSession
{
    private readonly List<Guid> focus = [];
    private HubTree? tree;

    public HubTree Tree => tree ??= new HubTree(Topic?.Posts ?? []);

    /// The replies opened one inside the other; the last one is on screen. Empty = the whole topic.
    public IReadOnlyList<Guid> FocusStack => focus;
    public Guid? Focus => focus.Count > 0 ? focus[^1] : null;
    /// "Show N earlier replies" was pressed in the focused view.
    public bool ShowEarlier { get; set; }
    /// Groups opened with "View N more replies" (by the reply at their head).
    public HashSet<Guid> OpenGroups { get; } = [];
    /// Every post that was "New" since the topic was opened: reading it reloads the topic without the flag.
    public HashSet<Guid> NewIds { get; } = [];
    private readonly HashSet<Guid> jumped = [];
    /// Unsaved text of my own posts being edited: Back closes the box, Edit brings the text back.
    public Dictionary<Guid, string> EditDrafts { get; } = [];
    /// The post a link or notification pointed at.
    public Guid? Highlight { get; private set; }

    public void ResetThread()
    {
        focus.Clear(); OpenGroups.Clear(); NewIds.Clear(); jumped.Clear(); EditDrafts.Clear();
        Highlight = null; ShowEarlier = false;
    }

    public void OpenFocus(Guid id)
    {
        if (Focus == id) return;
        focus.Add(id);
        ShowEarlier = false; Menu = null;
        Notify();
    }

    public void BackFocus()
    {
        if (focus.Count == 0) return;
        focus.RemoveAt(focus.Count - 1);
        DropHiddenEdit();
        ShowEarlier = false; Menu = null;
        Notify();
    }

    public void LeaveFocus()
    {
        if (focus.Count == 0) return;
        focus.Clear();
        DropHiddenEdit();
        ShowEarlier = false; Menu = null;
        Notify();
    }

    private void DropHiddenEdit() { if (EditingDepth > focus.Count) EditingPost = null; }

    /// Makes a post visible (leaving the focused view or opening its group), then scrolls to it and flashes it.
    public void Reveal(Guid id)
    {
        if (Focus is { } f && f != id)
        {
            if (Tree.HeadOf(id, f) is null)
            {
                if (Tree.Chain(f).Any(p => p.Id == id)) ShowEarlier = true;
                else { focus.Clear(); DropHiddenEdit(); }
            }
        }
        if (Tree.HeadOf(id, Focus) is { } head && head != id) OpenGroups.Add(head);
        FlashPost = id;
        Notify();
    }

    /// A link or notification to one post. False when that post isn't on screen any more.
    public bool ShowLinked(Guid id)
    {
        if (Tree.Find(id) is not { } post) return false;
        if (post.Kind != "op" && post.Deleted && Tree.Under(id).Count == 0) return false;
        focus.Clear();
        DropHiddenEdit();
        Highlight = post.Kind == "op" ? null : id;
        Reveal(id);
        return true;
    }

    /// Replies that arrived since the topic was opened and haven't been jumped to, oldest first; in a focused view
    /// only the ones under its reply.
    public IReadOnlyList<HubPostDto> NewReplies(Guid? under = null) =>
        (Topic?.Posts ?? []).Where(p => p.Kind == "reply" && !p.Deleted && NewIds.Contains(p.Id) && !jumped.Contains(p.Id)
            && (under is null || Tree.HeadOf(p.Id, under) is not null)).OrderBy(p => p.CreatedAt).ToList();

    public void JumpToNew(Guid? under = null)
    {
        var waiting = NewReplies(under);
        if (waiting.Count == 0) return;
        foreach (var p in waiting) jumped.Add(p.Id);
        Reveal(waiting[0].Id);
    }
}
