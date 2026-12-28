using IPop.Api.Endpoints;
using IPop.Application.Projects;

namespace IPop.Api.Notifications;

/// Tasks, subtasks (the Notifier's checklist) and comments. Runs inside ProjectNikPrivacy, which then clears NIKs as always.
public static class OutsideProjectFilter
{
    public static ValueTask<object?> Filter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next) => OutsideText.FilterAsync(ctx, next, Hide);

    private static object? Hide(object value) => value switch
    {
        ProjectTaskDto t => Hide(t),
        IEnumerable<ProjectTaskDto> list => OutsideText.All(list, Hide),
        PagedResult<ProjectTaskDto> p => p with { Items = OutsideText.All(p.Items, Hide) },
        ProjectEndpoints.TaskCommentDto c => Hide(c),
        IEnumerable<ProjectEndpoints.TaskCommentDto> list => OutsideText.All(list, Hide),
        _ => null,
    };

    internal static ProjectTaskDto Hide(ProjectTaskDto t) => t with
    {
        Title = OutsideText.Line(t.Title), Description = OutsideText.Text(t.Description), Tags = OutsideText.Text(t.Tags),
        DependsOn = t.DependsOn is { } d ? OutsideText.All(d, x => x with { Title = OutsideText.Line(x.Title) }) : null,
    };

    private static ProjectEndpoints.TaskCommentDto Hide(ProjectEndpoints.TaskCommentDto c) => c with { Content = OutsideText.Text(c.Content)! };
}
