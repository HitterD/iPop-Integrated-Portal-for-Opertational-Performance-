using IPop.Application.Chat;

namespace IPop.Web.Services;

/// What a thread panel needs from the Chat page to let its replies be edited in the main composer.
/// Cascaded by the page; the panel re-renders whenever the page does.
public interface IChatThreadEditHost
{
    Guid? EditingMessageId { get; }
    Guid? FlashMessageId { get; }
    bool CanEdit(MessageDto reply);
    void BeginEdit(MessageDto reply);
    void OpenReplyMenu(MessageDto reply, double x, double y);
}
