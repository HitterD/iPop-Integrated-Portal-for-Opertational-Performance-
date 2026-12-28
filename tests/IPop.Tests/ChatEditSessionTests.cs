using System.Net;
using IPop.Application.Chat;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// The composer's edit mode (BIGIS 537): what it is called, when Save works, when leaving asks first,
/// and which failures are worth a "Try again".
public class ChatEditSessionTests
{
    private static MessageDto Msg(string content = "hello", Guid? parent = null, int files = 0) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Me", "", "text", content, DateTime.UtcNow, null, false, null, null, null, parent, 0, null,
            Enumerable.Range(0, files).Select(i => new AttachmentDto(Guid.NewGuid(), $"f{i}.png", 1, "image/png", null)).ToList(),
            [], [], false, Guid.NewGuid());

    private static ChatEditSession Session(MessageDto m) => new(m, m.Content, [], "half typed", []);

    [Fact]
    public void Bar_title_and_placeholder_follow_what_is_being_edited()
    {
        Assert.Equal(("Editing message", "Edit your message"), (Session(Msg()).Title, Session(Msg()).Placeholder));
        Assert.Equal(("Editing caption", "Add a caption"), (Session(Msg(files: 1)).Title, Session(Msg(files: 1)).Placeholder));
        Assert.Equal("Editing reply in thread", Session(Msg(parent: Guid.NewGuid())).Title);
    }

    [Fact]
    public void Only_a_real_change_counts_as_dirty()
    {
        var s = Session(Msg("hello"));

        Assert.False(s.IsDirty("hello"));
        Assert.False(s.IsDirty("hello  \n"));
        Assert.True(s.IsDirty("hello!"));
        Assert.True(s.IsDirty(""));
    }

    [Fact]
    public void Text_cannot_be_saved_empty_but_a_caption_can()
    {
        Assert.False(Session(Msg()).CanSave("  ", ""));
        Assert.True(Session(Msg(files: 1)).CanSave("  ", ""));
        Assert.True(Session(Msg()).CanSave("x", "x"));
    }

    [Fact]
    public void Save_is_off_while_saving_and_past_the_length_limit()
    {
        var s = Session(Msg());

        Assert.False(s.CanSave("x", new string('x', ChatState.MaxMessageLength + 1)));
        s.Busy = true;
        Assert.False(s.CanSave("x", "x"));
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, "edit_window_expired", ChatEditFailure.Permanent)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "not_editable", ChatEditFailure.Permanent)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "message_deleted", ChatEditFailure.Permanent)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "message_not_found", ChatEditFailure.Permanent)]
    [InlineData(HttpStatusCode.Forbidden, "forbidden", ChatEditFailure.Permanent)]
    [InlineData(HttpStatusCode.TooManyRequests, null, ChatEditFailure.Retry)]
    [InlineData(HttpStatusCode.InternalServerError, null, ChatEditFailure.Retry)]
    [InlineData(HttpStatusCode.Unauthorized, null, ChatEditFailure.Retry)]
    public void Only_failures_that_can_pass_offer_try_again(HttpStatusCode status, string? error, ChatEditFailure expected)
        => Assert.Equal(expected, ChatEditSession.Classify(status, error));
}
