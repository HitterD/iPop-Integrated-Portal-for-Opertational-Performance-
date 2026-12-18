namespace IPop.Application.Projects;

/// The status sets that ship with the app (seeded by fixed id). Standard is what a blank project has always
/// started with, so it is the picker's default.
public static class ProjectStatusSetCatalog
{
    public static readonly Guid SimpleId = new("6f1d2a10-0000-4c00-9000-00000000b001");
    public static readonly Guid StandardId = new("6f1d2a10-0000-4c00-9000-00000000b002");
    public static readonly Guid ApprovalId = new("6f1d2a10-0000-4c00-9000-00000000b003");

    public sealed record BuiltIn(Guid Id, string Name, int SortOrder, IReadOnlyList<ProjectStatusSetItemDto> Statuses);

    public static readonly IReadOnlyList<BuiltIn> All =
    [
        new(SimpleId, "Simple", 10,
        [
            new("Not started", "#c4c4c4", "todo"),
            new("Working on it", "#fdab3d", "doing"),
            new("Done", "#00c875", "done"),
        ]),
        new(StandardId, "Standard", 20,
            ProjectStatusDefaults.Options.Select(o => new ProjectStatusSetItemDto(o.Label, o.Color, o.Stage)).ToList()),
        new(ApprovalId, "Approval", 30,
        [
            new("Not started", "#c4c4c4", "todo"),
            new("Working on it", "#fdab3d", "doing"),
            // The review stage: tasks here wait for the verifier ("Needs check" in the Statuses modal).
            new("Waiting approval", "#579bfc", "review"),
            new("Done", "#00c875", "done"),
        ]),
    ];

    public const int MaxNameLength = 60;
    /// Team sets one person may keep.
    public const int MaxPerOwner = 30;
}
