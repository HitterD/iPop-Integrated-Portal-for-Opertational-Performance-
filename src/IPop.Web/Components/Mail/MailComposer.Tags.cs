using IPop.Application.Mail;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;

namespace IPop.Web.Components.Mail;

/// Subject tags in the composer: the picker, the "Sent as" line and the [TAG] prefix. Tags come from the same
/// service as the list and the sidebar (MailTagService); the subject field itself stays plain text.
public partial class MailComposer
{
    [Inject] private MailTagService TagSvc { get; set; } = default!;

    private List<MailTagDto> subjectTags = [];

    /// What is saved and sent: the tags in front of the plain subject.
    private string FullSubject => MailSubjectPrefix.Build(subjectTags, subject);

    /// The official tags stored with the opened draft, kept until the tag list is there to turn them into chips.
    private IReadOnlyList<Guid> storedOfficial = [];
    private bool splitPending;

    /// The official tags sent with the mail: only what was picked from the Tag menu, never what the subject text says.
    private List<Guid> OfficialTagIds => splitPending ? storedOfficial.ToList() : subjectTags.Where(t => t.IsOfficial).Select(t => t.Id).ToList();

    /// Takes a stored subject (draft, reply, forward, template) apart into tags + plain text.
    private void SetSubject(string? full, IReadOnlyList<Guid>? officialIds = null)
    {
        (subjectTags, subject) = ([], full ?? "");
        storedOfficial = officialIds ?? [];
        SplitSubject();
    }

    private void SplitSubject()
    {
        splitPending = !TagSvc.Loaded;
        if (!splitPending) (subjectTags, subject) = MailSubjectPrefix.Split(subject, TagSvc.Known, storedOfficial);
    }

    /// A template's subject fills the blank subject; see MailSubjectPrefix.FromTemplate for what happens to its tags.
    private void ApplyTemplateSubject(string? templateSubject)
    {
        (subjectTags, subject) = MailSubjectPrefix.FromTemplate(subjectTags, templateSubject, TagSvc.Known);
    }

    private void OnSubjectTyped(string text)
    {
        subject = text;
        OnContentChanged();
    }

    private void ToggleSubjectTag(MailTagDto tag)
    {
        var at = subjectTags.FindIndex(t => t.Id == tag.Id);
        if (at >= 0) subjectTags.RemoveAt(at);
        else if (subjectTags.Count >= MailSubjectTags.MaxChips)
        {
            Toasts.Show($"Up to {MailSubjectTags.MaxChips} tags per subject.", ToastKind.Info);
            return;
        }
        else
        {
            subjectTags.Add(tag);
            // "[KPI] " already typed in front: the chip replaces it, so readers don't get "[KPI] [KPI] …".
            if (MailSubjectTags.SplitLeading(subject, TagSvc.Known, t => t.Id == tag.Id) is { Tags.Count: > 0 } typed) subject = typed.Text;
        }
        OnContentChanged();
    }

    /// The tag list loads after the composer is first built (it lives in MainLayout). A draft opened before that still carries
    /// "[KPI] " in its text: once the tags are known, move it into the chips. Later changes never touch what was typed.
    private void OnTagsChanged() => _ = InvokeAsync(() =>
    {
        if (splitPending) SplitSubject();
        StateHasChanged();
    });

    private void SubscribeTags() => TagSvc.Changed += OnTagsChanged;
    private void UnsubscribeTags() => TagSvc.Changed -= OnTagsChanged;
    private void EnsureTags() { if (!TagSvc.Loaded) _ = TagSvc.LoadAsync(); }
}
