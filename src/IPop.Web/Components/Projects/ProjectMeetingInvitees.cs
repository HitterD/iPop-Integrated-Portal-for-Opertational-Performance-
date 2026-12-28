using IPop.Web.Services;

namespace IPop.Web.Components.Projects;

/// "Schedule meeting" prefill. Calendar's compose form takes user ids (CalendarLinks turns them into per-tab
/// tokens), so the ids come from GET /api/projects/{id}/meeting-invitees just in time: no NIK is read, sent or
/// put in the address (item 229, step C).
public static class ProjectMeetingInvitees
{
    /// The project's members, or the task's assignees when taskId is set, as user ids in "D" format (the form
    /// CalendarLinks.NewMeeting accepts). Empty on any failure: the form then simply opens without people.
    public static async Task<IReadOnlyList<string>> GetAsync(AuthState auth, Guid projectId, Guid? taskId = null)
    {
        try
        {
            var url = $"/api/projects/{projectId}/meeting-invitees" + (taskId is { } t ? $"?taskId={t}" : "");
            var ids = await auth.GetAsync<Guid[]>(url) ?? [];
            return ids.Where(i => i != Guid.Empty).Select(i => i.ToString("D")).ToList();
        }
        catch (HttpRequestException) { return []; }
        catch (System.Text.Json.JsonException) { return []; }
    }
}
