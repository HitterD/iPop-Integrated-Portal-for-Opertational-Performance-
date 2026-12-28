namespace IPop.Application.Notifications;

/// Names that belong to iPop's own modules. An outside gateway client may not send their event types ("chat.emergency" breaks
/// through mute and quiet hours) or register under their client id.
public static class GatewayModules
{
    /// SecretHash of the client rows iPop creates for its own modules: not a hash, so nobody can sign in with it.
    public const string InternalSecret = "internal-no-secret";

    // Event heads and client ids of the modules. "approval" and "hris" are not here: outside systems (ERP, HRIS) own those.
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "chat", "mail", "news", "memo", "project", "projects", "task", "tasks", "note", "notes", "calendar", "meeting", "meetings",
        "hub", "call", "calls", "ticket", "tickets", "idesk", "file", "files", "remote", "system", "admin",
    };

    /// "chat.emergency", "Chat.x" and a bare "chat" all belong to Chat.
    public static bool Owns(string? eventTypeOrClientId) =>
        Names.Contains((eventTypeOrClientId ?? "").Trim().Split('.', 2)[0].Trim());
}
