using Bunit;
using Xunit;

namespace IPop.Tests;

/// Item 948: neither the send nor the draft save worked. The text must not depend on a toast, and must not replace what the
/// person wrote in that draft afterwards.
public sealed partial class MailSendOwnershipTests
{
    /// <summary>"First" (a stored draft) failed to send and to save; its window is closed.</summary>
    private static MailUnsent NeitherSentNorSaved(bool phone)
    {
        var p = new Page(phone);
        var first = Draft("First");
        p.OpenDraft(first);
        var gate = p.Send();
        p.Do(c => c.Close());
        p.Api.DraftsFail = true;
        gate.SetResult(false);
        p.Eventually(() => Assert.Contains(p.Toasts.Active, t => t.UndoLabel == "Try again"));
        return new(p, first.Id);
    }
    private sealed record MailUnsent(Page Page, Guid Draft) : IDisposable { public void Dispose() => Page.Dispose(); }

    private static bool Typed(Call c) => Subject(c) == "First" && Html(c) == "<p>typed</p>";

    [Theory, InlineData(false), InlineData(true)]
    public void An_unsaved_message_reaches_Drafts_by_itself_after_its_toast_is_pushed_out(bool phone)
    {
        using var u = NeitherSentNorSaved(phone);
        var p = u.Page;
        p.Do(_ => { for (var i = 0; i < 3; i++) p.Toasts.Show($"other {i}", IPop.Web.Services.ToastKind.Info); });
        Assert.DoesNotContain(p.Toasts.Active, t => t.UndoLabel == "Try again");

        p.Api.DraftsFail = false;
        var before = p.Api.Saves.Length;
        p.Eventually(() => Assert.Contains(p.Messages, m => m.Contains("First") && m.Contains("It is in Drafts")));
        var save = Assert.Single(p.Api.Saves[before..]);
        Assert.True(Typed(save));
        Assert.EndsWith(u.Draft.ToString(), save.Path);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Try_again_never_replaces_what_was_written_in_the_draft_afterwards(bool phone)
    {
        using var u = NeitherSentNorSaved(phone);
        var p = u.Page;
        p.OpenDraft(Draft("First") with { Id = u.Draft, Body = "<p>rewritten</p>" });
        Assert.True(p.Open);
        var before = p.Api.Saves.Length;
        p.Api.DraftsFail = false;
        p.Do(c => { c.MarkDirty(); c.Close(); });
        p.Eventually(() => Assert.Contains(p.Api.Saves[before..], s => Html(s) == "<p>rewritten</p>"));

        if (p.Toasts.Active.FirstOrDefault(t => t.UndoLabel == "Try again") is { } toast)
            await p.Cut.InvokeAsync(() => p.Toasts.RunUndoAsync(toast.Id));
        p.Eventually(() => Assert.Contains(p.Messages, m => m.Contains("separate copy")));

        Assert.Equal("<p>rewritten</p>", Html(Assert.Single(p.Api.Saves[before..], s => s.Path.EndsWith(u.Draft.ToString()))));
        Assert.True(Typed(Assert.Single(p.Api.Saves[before..], s => s.Method == "POST")));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_draft_opened_while_its_text_is_being_saved_does_not_cost_that_text(bool phone)
    {
        using var u = NeitherSentNorSaved(phone);
        var p = u.Page;
        p.Api.DraftsFail = false;
        p.Api.DraftGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = p.Api.Saves.Length;
        var again = p.Cut.InvokeAsync(() => p.Toasts.RunUndoAsync(p.Toasts.Active.Single(t => t.UndoLabel == "Try again").Id));
        p.Eventually(() => Assert.Single(p.Api.Saves[before..]));
        p.OpenDraft(Draft("First") with { Id = u.Draft, Body = "<p>older</p>" });

        p.Api.DraftGate.SetResult();
        await again;
        Assert.True(Typed(Assert.Single(p.Api.Saves[before..], s => s.Method == "POST")));
        Assert.Contains("older", p.Body);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_draft_deleted_in_the_meantime_is_saved_as_a_new_one(bool phone)
    {
        using var u = NeitherSentNorSaved(phone);
        var p = u.Page;
        p.Api.DeletedDraft = u.Draft;
        p.Api.DraftsFail = false;
        await p.Cut.InvokeAsync(() => p.Toasts.RunUndoAsync(p.Toasts.Active.Single(t => t.UndoLabel == "Try again").Id));
        Assert.Equal("POST", p.Api.Saves[^1].Method);
        Assert.True(Typed(p.Api.Saves[^1]));
        Assert.Contains(p.Messages, m => m.Contains("It is in Drafts"));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Try_again_that_fails_offers_itself_again_and_a_saved_message_is_saved_once(bool phone)
    {
        using var u = NeitherSentNorSaved(phone);
        var p = u.Page;
        await p.Cut.InvokeAsync(() => p.Toasts.RunUndoAsync(p.Toasts.Active.Single(t => t.UndoLabel == "Try again").Id));
        var toast = Assert.Single(p.Toasts.Active, t => t.UndoLabel == "Try again");

        p.Api.DraftsFail = false;
        var before = p.Api.Saves.Length;
        await p.Cut.InvokeAsync(() => p.Toasts.RunUndoAsync(toast.Id));
        await Task.Delay(6000); // the timer's own try has nothing left to do
        Assert.Single(p.Api.Saves[before..]);
        Assert.DoesNotContain(p.Toasts.Active, t => t.UndoLabel == "Try again");
    }
}
