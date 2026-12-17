using System.Net.Http.Json;
using IPop.Application.Notes;
using IPop.Application.Search;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;

namespace IPop.Web.Components.Search;

/// One "Quick actions" entry on the empty search screen (owner, item 205). Module: the search module the user must be able to
/// search for the action to show (the server's module list already applies RBAC). Url null = handled in RunAsync.
public sealed record SearchQuickAction(string Key, string Icon, string Label, string Module, string? Url);

public static class SearchQuickActions
{
    public static readonly IReadOnlyList<SearchQuickAction> All =
    [
        new("mail", "mail-plus", "New mail", SearchModules.Mail, "/mail?compose=1"),
        new("event", "calendar-plus", "New event", SearchModules.Calendar, "/calendar?new=1"),
        new("note", "notebook-pen", "New note", SearchModules.Notes, null),
        new("chat", "message-circle-plus", "New chat", SearchModules.Chat, "/chat?new=dm"),
        new("call", "phone-call", "Start a call", SearchModules.Calls, "/calls"),
        new("ticket", "ticket-plus", "New ticket", SearchModules.Tickets, "/tickets/new"),
    ];

    /// The actions whose module this user may use, in the fixed order above.
    public static List<SearchQuickAction> For(IEnumerable<string> moduleKeys)
    {
        var keys = moduleKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return All.Where(a => keys.Contains(a.Module)).ToList();
    }

    /// Opens the action's page. "New note" first creates a blank top-level page (same request as the Notes sidebar), then opens it;
    /// if that fails it falls back to /notes.
    public static async Task RunAsync(SearchQuickAction action, AuthState auth, NavigationManager nav)
    {
        if (action.Url is { } url) { nav.NavigateTo(url); return; }
        try
        {
            using var res = await auth.SendAsync(HttpMethod.Post, "/api/notes", new CreateNoteRequest(null, "", null, null, null, null, "page"));
            if (res.IsSuccessStatusCode && await res.Content.ReadFromJsonAsync<NotePageDto>() is { } created)
            {
                nav.NavigateTo($"/notes/{created.Id}");
                return;
            }
        }
        catch { }
        nav.NavigateTo("/notes");
    }
}
