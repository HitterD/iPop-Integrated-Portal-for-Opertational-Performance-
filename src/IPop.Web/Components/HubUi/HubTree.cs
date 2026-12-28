using IPop.Application.Hub;

namespace IPop.Web.Components.HubUi;

/// The replies of one topic as a tree (BIGIS 359), built from ReplyToId; rows from before it hang under their thread
/// (ParentId). A deleted reply stays while something under it is still there. A null id (or the opening post's)
/// means the topic itself.
public sealed class HubTree
{
    private readonly Dictionary<Guid, HubPostDto> replies = [];
    private readonly Dictionary<Guid, Guid> parents = [];
    private readonly Dictionary<Guid, List<HubPostDto>> kids = [];   // Guid.Empty = direct replies to the topic
    private readonly Dictionary<Guid, int> live = [];                // Guid.Empty = the whole topic
    private readonly HubPostDto? op;

    public HubTree(IReadOnlyList<HubPostDto> posts)
    {
        op = posts.FirstOrDefault(p => p.Kind == "op");
        var ordered = posts.Where(p => p.Kind == "reply").OrderBy(p => p.CreatedAt).ToList();
        foreach (var p in ordered)
        {
            // A parent is always an earlier reply, so the tree can't loop.
            var parent = Known(p.ReplyToId) ?? Known(p.ParentId);
            replies[p.Id] = p;
            if (parent is { } id) parents[p.Id] = id;
            var key = parent ?? Guid.Empty;
            if (!kids.TryGetValue(key, out var list)) kids[key] = list = [];
            list.Add(p);
        }
        foreach (var p in Enumerable.Reverse(ordered))   // children before parents
        {
            var key = parents.GetValueOrDefault(p.Id);
            live[key] = live.GetValueOrDefault(key) + live.GetValueOrDefault(p.Id) + (p.Deleted ? 0 : 1);
        }
    }

    public HubPostDto? Find(Guid id) => replies.TryGetValue(id, out var p) ? p : op?.Id == id ? op : null;

    /// The reply this one answers; null when it answers the topic.
    public HubPostDto? ParentOf(HubPostDto p) => parents.TryGetValue(p.Id, out var id) ? replies[id] : null;

    /// Live replies under a post, at any depth.
    public int Count(Guid? id) => live.GetValueOrDefault(Key(id));

    /// Direct replies that are shown, oldest first.
    public IReadOnlyList<HubPostDto> Children(Guid? id) =>
        kids.TryGetValue(Key(id), out var list) ? list.Where(Shown).ToList() : [];

    /// Every shown reply under a post, oldest first (a group on screen is flat).
    public IReadOnlyList<HubPostDto> Under(Guid id)
    {
        var all = new List<HubPostDto>();
        var todo = new Stack<HubPostDto>(Children(id));
        while (todo.TryPop(out var p))
        {
            all.Add(p);
            foreach (var c in Children(p.Id)) todo.Push(c);
        }
        return all.OrderBy(p => p.CreatedAt).ToList();
    }

    /// The replies above a post, the one closest to the topic first.
    public IReadOnlyList<HubPostDto> Chain(Guid id)
    {
        var up = new List<HubPostDto>();
        while (parents.TryGetValue(id, out id)) up.Insert(0, replies[id]);
        return up;
    }

    /// The direct child of <paramref name="under"/> that holds the target; null when the target isn't under it.
    public Guid? HeadOf(Guid target, Guid? under)
    {
        if (!replies.ContainsKey(target)) return null;
        var top = Key(under);
        while (true)
        {
            var up = parents.GetValueOrDefault(target);
            if (up == top) return target;
            if (up == Guid.Empty) return null;
            target = up;
        }
    }

    /// Who to name in "Replying to": the answered reply, unless it sits right above.
    public HubPostDto? ReplyingTo(HubPostDto reply, HubPostDto above) =>
        ParentOf(reply) is { } parent && parent.Id != above.Id ? parent : null;

    private bool Shown(HubPostDto p) => !p.Deleted || live.GetValueOrDefault(p.Id) > 0;
    private Guid Key(Guid? id) => id is null || id == op?.Id ? Guid.Empty : id.Value;
    private Guid? Known(Guid? id) => id is { } x && replies.ContainsKey(x) ? x : null;
}
