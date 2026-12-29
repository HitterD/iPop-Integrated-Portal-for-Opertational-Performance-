using Bunit;
using IPop.Web.Components.Mail;
using Xunit;

namespace IPop.Tests;

/// Item 990: closing (or replacing) the window keeps what was typed, also when saving the draft fails at that moment and
/// for the words the editor has not reported yet (200 ms). One draft comes out of it, and Discard still discards.
public sealed partial class MailSendOwnershipTests
{
    private static void LastWords(Page p, string? html) => p.Ctx.JSInterop.Setup<string?>("ipop.rte.pendingHtml", _ => true).SetResult(html);
    private static Task Discard(Page p) => p.Cut.InvokeAsync(() => p.Cut.FindComponent<MailComposeFooter>().Instance.OnDiscard.InvokeAsync());

    /// <summary>"First" (a stored draft) was changed and closed while no draft can be saved.</summary>
    private static MailUnsent ClosedUnsaved(bool phone, string words = "<p>last words</p>")
    {
        var p = new Page(phone);
        var first = Draft("First");
        LastWords(p, words);
        p.OpenDraft(first);
        p.Api.DraftsFail = true;
        p.Do(c => { c.MarkDirty(); c.Close(); });
        p.Eventually(() => Assert.Single(p.Api.Saves));
        return new(p, first.Id);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Closing_while_the_draft_cannot_be_saved_tries_again_until_it_is(bool phone)
    {
        using var u = ClosedUnsaved(phone);
        var p = u.Page;
        Assert.False(p.Open);
        p.Eventually(() => Assert.Contains(p.Toasts.Active, t => t.UndoLabel == "Try again" && t.Message.Contains("First")));

        p.Api.DraftsFail = false;
        var before = p.Api.Saves.Length;
        await p.Cut.InvokeAsync(() => p.Toasts.RunUndoAsync(p.Toasts.Active.Single(t => t.UndoLabel == "Try again").Id));
        await Task.Delay(5500); // the timer's own try has nothing left to do
        var save = Assert.Single(p.Api.Saves[before..]);
        Assert.Equal(("PUT", "First", "<p>last words</p>"), (save.Method, Subject(save), Html(save)));
        Assert.EndsWith(u.Draft.ToString(), save.Path);
        Assert.Contains(p.Messages, m => m.Contains("First") && m.Contains("saved in Drafts"));
        Assert.DoesNotContain(p.Messages, m => m.Contains("wasn't sent"));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void A_new_message_whose_autosave_failed_is_saved_once_after_closing_without_a_word(bool phone)
    {
        using var p = new Page(phone);
        p.Api.DraftsFail = true;
        p.OpenNew("First");
        p.Do(c => c.MarkDirty());
        p.Eventually(() => Assert.Single(p.Api.Saves)); // the autosave, refused
        p.Do(c => c.Close());
        p.Eventually(() => Assert.Equal(2, p.Api.Saves.Length));

        p.Api.DraftsFail = false;
        p.Eventually(() => Assert.Equal(3, p.Api.Saves.Length)); // 1 s later, by itself
        Assert.All(p.Api.Saves, s => Assert.Equal(("POST", "First"), (s.Method, Subject(s))));
        Assert.Empty(p.Messages);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Replacing_the_message_keeps_it_the_same_way(bool phone)
    {
        using var p = new Page(phone);
        LastWords(p, "<p>last words</p>");
        var first = Draft("First");
        p.OpenDraft(first);
        p.Api.DraftsFail = true;
        p.Do(c => c.MarkDirty());
        p.OpenDraft(Draft("Second"));
        p.Eventually(() => Assert.Single(p.Api.Saves));
        p.Api.DraftsFail = false;
        p.Eventually(() => Assert.Equal(2, p.Api.Saves.Length));
        Assert.All(p.Api.Saves, s => Assert.Equal(($"/api/mail/drafts/{first.Id}", "<p>last words</p>"), (s.Path, Html(s))));
        Assert.Equal("Second", p.Title);
        Assert.Contains("Second body", p.Body);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Words_typed_just_before_closing_are_saved_even_if_nothing_else_was_changed(bool phone)
    {
        using var p = new Page(phone);
        LastWords(p, "<p>last words</p>");
        p.OpenNew("");
        p.Do(c => c.Close());
        p.Eventually(() => Assert.Equal("<p>last words</p>", Html(p.Api.Saves.Single())));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Closing_an_untouched_message_saves_nothing(bool phone)
    {
        using var p = new Page(phone);
        p.OpenDraft(Draft("First"));
        p.Do(c => { c.Close(); c.Close(); });
        await Settle();
        Assert.Empty(p.Api.Saves);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Opening_the_draft_again_shows_the_unsaved_words_and_never_makes_a_second_draft(bool phone)
    {
        using var u = ClosedUnsaved(phone);
        var p = u.Page;
        var stored = Draft("First") with { Id = u.Draft, Body = "<p>older</p>" };
        for (var i = 0; i < 2; i++) // opened and closed again and again while nothing can be saved
        {
            p.OpenDraft(stored);
            Assert.Contains("last words", p.Body);
            Assert.Equal("First", p.Title);
            Assert.Contains("To First", p.Cut.Markup);
            p.Do(c => c.Close());
        }
        LastWords(p, null);
        p.OpenDraft(stored);
        p.Api.DraftsFail = false;
        var before = p.Api.Saves.Length;
        p.Eventually(() => Assert.NotEmpty(p.Api.Saves[before..])); // the window's own autosave
        await Task.Delay(4000); // what is left of the earlier tries stays quiet
        var save = Assert.Single(p.Api.Saves[before..]);
        Assert.Equal("<p>last words</p>", Html(save));
        Assert.All(p.Api.Saves, s => Assert.Equal(("PUT", $"/api/mail/drafts/{u.Draft}"), (s.Method, s.Path)));
        Assert.True(p.Open);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Discard_throws_away_the_unsaved_words_too(bool phone)
    {
        using var u = ClosedUnsaved(phone);
        var p = u.Page;
        p.OpenDraft(Draft("First") with { Id = u.Draft });
        await Discard(p);
        p.Api.DraftsFail = false;
        var before = p.Api.Saves.Length;
        await Task.Delay(4000);
        Assert.Empty(p.Api.Saves[before..]);
        Assert.Equal([u.Draft], p.Api.Deleted);
        Assert.False(p.Open);
        Assert.Empty(p.Messages);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_draft_deleted_for_good_takes_its_unsaved_words_along(bool phone)
    {
        using var u = ClosedUnsaved(phone);
        var p = u.Page;
        p.Do(c => c.ForgetUnsaved([u.Draft]));
        p.Api.DraftsFail = false;
        var before = p.Api.Saves.Length;
        await Task.Delay(4000);
        Assert.Empty(p.Api.Saves[before..]);
        Assert.Empty(p.Messages);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Discard_without_a_connection_still_closes_the_window(bool phone)
    {
        using var p = new Page(phone);
        p.OpenDraft(Draft("First"));
        p.Api.Offline = true;
        await Discard(p);
        Assert.False(p.Open);
        Assert.Contains(p.Messages, m => m.Contains("could not be removed"));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Typing_during_a_discard_or_a_send_does_not_come_back_as_a_draft(bool phone)
    {
        using var p = new Page(phone);
        p.OpenNew("First");
        LastWords(p, "<p>late</p>");
        await Discard(p);
        p.OpenNew("Second");
        p.Send().SetResult(true);
        p.Eventually(() => Assert.Equal(1, p.SentEvents));
        await Settle();
        Assert.Empty(p.Api.Saves);
        Assert.False(p.Open);
    }
}
