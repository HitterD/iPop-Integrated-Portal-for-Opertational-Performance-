using IPop.Web.Services;

namespace IPop.Web.Components.Projects;

/// "Schedule meeting" prefill. Calendar's meeting form still takes NIKs only, and Projects no longer sends
/// other people's NIK in its lists, so the NIKs come from GET /api/projects/{id}/meeting-invitees just in
/// time. Once Calendar accepts user ids this switches to the user ids the lists already carry (item 229).
public static class ProjectMeetingInvitees
{
    /// The project's members, or the task's assignees when taskId is set. Empty on any failure: the form
    /// then simply opens without people.
    public static async Task<IReadOnlyList<string>> GetAsync(AuthState auth, Guid projectId, Guid? taskId = null)
    {
        try
        {
            var url = $"/api/projects/{projectId}/meeting-invitees" + (taskId is { } t ? $"?taskId={t}" : "");
            return await auth.GetAsync<string[]>(url) ?? [];
        }
        catch (HttpRequestException) { return []; }
        catch (System.Text.Json.JsonException) { return []; }
    }
}
