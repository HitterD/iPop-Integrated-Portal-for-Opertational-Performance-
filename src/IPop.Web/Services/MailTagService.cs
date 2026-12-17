using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.Mail;

namespace IPop.Web.Services;

/// What a create/rename/colour call answered: the tag, or the server's own message ("A tag with this name already exists.").
public sealed record MailTagOutcome(MailTagDto? Tag, string? Error);

/// Subject tags on the client: loads the official + personal tags once, parses a subject into chips + text,
/// and wraps the tag endpoints. Reusable by the list, the reading pane, Admin and (later) the composer.
public sealed class MailTagService(AuthState Auth)
{
    private IReadOnlyDictionary<string, MailTagDto> known = new Dictionary<string, MailTagDto>();
    public IReadOnlyList<MailTagDto> Official { get; private set; } = [];
    public IReadOnlyList<MailTagDto> Mine { get; private set; } = [];
    /// Unread Inbox mails per tag id.
    public IReadOnlyDictionary<Guid, int> Unread { get; private set; } = new Dictionary<Guid, int>();
    public bool Loaded { get; private set; }

    /// Raised after the tag list changed, so rows and chips re-render.
    public event Action? Changed;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        MailTagListDto? list;
        try { list = await Auth.GetAsync<MailTagListDto>("/api/mail/tags", ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return; }
        if (list is null) return;
        Apply(list);
    }

    private void Apply(MailTagListDto list)
    {
        Official = list.Official;
        Mine = list.Mine;
        Unread = list.Unread ?? new Dictionary<Guid, int>();
        known = MailSubjectTags.Index(Official, Mine);
        Loaded = true;
        Changed?.Invoke();
    }

    public TaggedSubject Parse(string? subject) => MailSubjectTags.Parse(subject, known);

    public MailTagDto? Find(string? name)
        => !string.IsNullOrWhiteSpace(name) && known.TryGetValue(MailSubjectTags.Normalize(name), out var t) ? t : null;

    // ── my tags ──
    public Task<MailTagOutcome> CreateAsync(string name, string color) => WriteAsync(HttpMethod.Post, "/api/mail/tags", new { name, color });
    public Task<MailTagOutcome> UpdateAsync(Guid id, string? name, string? color) => WriteAsync(HttpMethod.Put, $"/api/mail/tags/{id}", new { name, color });
    public async Task<bool> DeleteAsync(Guid id)
    {
        using var resp = await Auth.SendAsync(HttpMethod.Delete, $"/api/mail/tags/{id}");
        if (resp.IsSuccessStatusCode) await LoadAsync();
        return resp.IsSuccessStatusCode;
    }

    // ── official tags (Admin only; the server checks the role) ──
    public Task<IReadOnlyList<OfficialTagAdminDto>?> AdminListAsync(CancellationToken ct = default)
        => AdminGetAsync(ct);
    public Task<MailTagOutcome> AdminCreateAsync(string name, string? description, string color)
        => WriteAsync(HttpMethod.Post, "/api/admin/mail/tags", new { name, description, color });
    public Task<MailTagOutcome> AdminUpdateAsync(Guid id, string? description = null, string? color = null, int? sortOrder = null, bool? isActive = null)
        => WriteAsync(HttpMethod.Put, $"/api/admin/mail/tags/{id}", new { description, color, sortOrder, isActive });

    private async Task<IReadOnlyList<OfficialTagAdminDto>?> AdminGetAsync(CancellationToken ct)
        => await Auth.GetAsync<List<OfficialTagAdminDto>>("/api/admin/mail/tags", ct);

    private async Task<MailTagOutcome> WriteAsync(HttpMethod method, string url, object body)
    {
        using var resp = await Auth.SendAsync(method, url, body);
        if (resp.IsSuccessStatusCode)
        {
            var tag = await resp.Content.ReadFromJsonAsync<MailTagDto>();
            await LoadAsync();
            return new MailTagOutcome(tag, null);
        }
        return new MailTagOutcome(null, await ErrorAsync(resp));
    }

    private static async Task<string> ErrorAsync(HttpResponseMessage resp)
    {
        try
        {
            var text = await resp.Content.ReadAsStringAsync();
            if (text.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) return m.GetString()!;
            }
        }
        catch (JsonException) { }
        return resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests ? "Too many changes, try again in a minute." : $"Couldn't save the tag ({(int)resp.StatusCode}).";
    }
}
