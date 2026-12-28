using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Chat;

internal static class ChatMessageQueries
{
    /// What MapToMessageDto needs for a page of messages, one query per collection: one JOIN of all of them returns
    /// attachments x reactions x receipts rows per message. The page before it must have a unique order, or each query could
    /// pick other rows. Receipts only for the viewer's own messages: nobody sees who read somebody else's.
    public static IQueryable<ChatMessage> WithRowData(this IQueryable<ChatMessage> page, Guid viewerId) => page
        .Include(m => m.Sender)
        .Include(m => m.Attachments)
        .Include(m => m.Reactions)
        .Include(m => m.ReadReceipts.Where(r => r.Message.SenderId == viewerId))
        .Include(m => m.ReplyTo)
            .ThenInclude(r => r!.Sender)
        .Include(m => m.ReplyTo)
            .ThenInclude(r => r!.Attachments)
        .AsSplitQuery();
}
