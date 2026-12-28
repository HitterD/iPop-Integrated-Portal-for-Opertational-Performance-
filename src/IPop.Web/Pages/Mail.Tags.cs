using IPop.Application.Mail;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace IPop.Web.Pages;

/// Subject tags on the Mail page: the sidebar Tags section, the filter, chips in the list and the reading pane title.
/// The tag service is resolved lazily so a host without it (a bare test host) simply shows subjects as they are.
public partial class Mail
{
    private MailTagService? _tagSvc;
    private MailTagService? TagSvc => _tagSvc ??= Services.GetService<MailTagService>();

    /// The tag the open list is filtered by (a name such as "KPI"), or null.
    private string? tagFilter;
    private bool myTagsOpen;

    private void InitTags()
    {
        if (TagSvc is { } t) t.Changed += OnTagsChanged;
    }

    private void DisposeTags()
    {
        if (_tagSvc is { } t) t.Changed -= OnTagsChanged;
    }

    private void OnTagsChanged()
    {
        if (_disposed) return;
        _ = InvokeAsync(async () =>
        {
            // The tag being filtered on was deleted (here, or in Settings or Admin): drop the filter and show the
            // folder again instead of leaving a pill over an empty list.
            if (tagFilter is not null && TagSvc is { Loaded: true } t && t.Find(tagFilter) is null)
            {
                tagFilter = null;
                UpdateHeader();
                await LoadPage(1);
            }
            StateHasChanged();
        });
    }

    private Task LoadTagsAsync() => TagSvc?.LoadAsync() ?? Task.CompletedTask;

    private TaggedSubject ParseSubject(string? subject) => TagSvc?.Parse(subject) ?? new TaggedSubject([], subject ?? "");

    /// "(no subject)" only when there are neither tags nor text.
    private string DetailSubjectText(string subject)
    {
        var p = ParseSubject(subject);
        return p.Text.Length == 0 && p.Tags.Count > 0 ? "" : string.IsNullOrWhiteSpace(p.Text) ? "(no subject)" : p.Text;
    }

    private async Task PickTag(string? name)
    {
        mFolderSheet = false;
        tagFilter = name is null || string.Equals(tagFilter, name, StringComparison.OrdinalIgnoreCase) ? null : name;
        UpdateHeader();
        await LoadPage(1);
    }

    private Task ClearTagFilter() => PickTag(null);

    private void OpenMyTags() { mFolderSheet = false; myTagsOpen = true; }
    private Task CloseMyTags() { myTagsOpen = false; return Task.CompletedTask; }

    private IReadOnlyList<MailTagDto> Official => TagSvc?.Official ?? [];
    private IReadOnlyList<MailTagDto> MyTags => TagSvc?.Mine ?? [];
    private IReadOnlyDictionary<Guid, int> TagUnread => TagSvc?.Unread ?? new Dictionary<Guid, int>();
}
