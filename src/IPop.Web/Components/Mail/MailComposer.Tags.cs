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

    /// Takes a stored subject (draft, reply, forward, template) apart into tags + plain text.
    private void SetSubject(string? full)
    {
        (subjectTags, subject) = MailSubjectPrefix.Split(full, TagSvc.Parse);
    }

    /// A template's subject fills the blank subject. If it starts with tags ("[KPI] Report"), they join the chips (a tag that is
    /// already picked is not added again) and only the text goes into the field, so the subject never reads "[KPI] [KPI] Report".
    private void ApplyTemplateSubject(string? templateSubject)
    {
        (subjectTags, subject) = MailSubjectPrefix.FromTemplate(subjectTags, templateSubject, TagSvc.Parse);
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
        else subjectTags.Add(tag);
        OnContentChanged();
    }

    /// The tag list loads after the composer is first built (it lives in MainLayout). A draft opened before that
    /// still carries "[KPI] " in its text: once the tags are known, move it into the chips.
    private void OnTagsChanged() => _ = InvokeAsync(() =>
    {
        if (subjectTags.Count == 0 && subject.TrimStart().StartsWith('[')) SetSubject(subject);
        StateHasChanged();
    });

    private void SubscribeTags() => TagSvc.Changed += OnTagsChanged;
    private void UnsubscribeTags() => TagSvc.Changed -= OnTagsChanged;
    private void EnsureTags() { if (!TagSvc.Loaded) _ = TagSvc.LoadAsync(); }
}
