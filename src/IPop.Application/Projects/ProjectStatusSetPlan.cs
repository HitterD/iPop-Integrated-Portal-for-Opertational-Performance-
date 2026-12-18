namespace IPop.Application.Projects;

/// Turns "apply this set to that project" into the full-replace request PUT /statuses already understands, so the
/// server rules (at least one todo and one done, unique labels, tasks must be reassigned) stay in one place.
///
/// Matching keeps every task on a sensible status: a status with the same name stays as it is; the set's other
/// statuses take over a current status of the same stage (renaming it in place, its tasks follow); a current
/// status left over is removed and its tasks go to the closest status of the same stage, or of the neighbouring
/// stage when the set has none of that stage.
public static class ProjectStatusSetPlan
{
    public sealed record Result(SaveStatusOptionsRequest Request, int AffectedTasks);

    private static readonly IReadOnlyDictionary<string, string[]> Fallback = new Dictionary<string, string[]>
    {
        ["todo"] = ["doing", "review", "done"],
        ["doing"] = ["review", "todo", "done"],
        ["review"] = ["doing", "todo", "done"],
        ["done"] = ["review", "doing", "todo"],
    };

    public static Result Build(IReadOnlyList<ProjectStatusOptionDto> current, IReadOnlyList<ProjectStatusSetItemDto> set)
    {
        var ordered = current.OrderBy(o => o.SortOrder).ToList();
        var claimed = new Guid?[set.Count];
        var taken = new HashSet<Guid>();

        for (var i = 0; i < set.Count; i++)
        {
            var same = ordered.FirstOrDefault(o => !taken.Contains(o.Id) && string.Equals(o.Label.Trim(), set[i].Label.Trim(), StringComparison.OrdinalIgnoreCase));
            if (same is null) continue;
            claimed[i] = same.Id;
            taken.Add(same.Id);
        }
        for (var i = 0; i < set.Count; i++)
        {
            if (claimed[i] is not null) continue;
            var sameStage = ordered.FirstOrDefault(o => !taken.Contains(o.Id) && o.Stage == set[i].Stage);
            if (sameStage is null) continue;
            claimed[i] = sameStage.Id;
            taken.Add(sameStage.Id);
        }

        var options = set.Select((s, i) => new SaveStatusOptionRequest(claimed[i], s.Label.Trim(), s.Color, s.Stage)).ToList();
        var reassign = new Dictionary<Guid, Guid>();
        var affected = 0;
        foreach (var o in ordered)
        {
            var at = Array.FindIndex(claimed, id => id == o.Id);
            if (at >= 0)
            {
                // Kept in place; its tasks only notice when the name changes.
                if (!string.Equals(o.Label.Trim(), set[at].Label.Trim(), StringComparison.OrdinalIgnoreCase)) affected += o.TaskCount;
                continue;
            }
            affected += o.TaskCount;
            var target = Target(o.Stage, set, claimed);
            if (target is { } t) reassign[o.Id] = t;
        }
        return new Result(new SaveStatusOptionsRequest(options, reassign.Count > 0 ? reassign : null), affected);
    }

    private static Guid? Target(string stage, IReadOnlyList<ProjectStatusSetItemDto> set, IReadOnlyList<Guid?> claimed)
    {
        foreach (var s in new[] { stage }.Concat(Fallback.GetValueOrDefault(stage, [])))
            for (var i = 0; i < set.Count; i++)
                if (set[i].Stage == s && claimed[i] is { } id) return id;
        return claimed.FirstOrDefault(c => c is not null);
    }
}
