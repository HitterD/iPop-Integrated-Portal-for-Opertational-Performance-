using IPop.Application.Notifications;
using IPop.Application.Tickets;

namespace IPop.Api.Notifications;

/// Tickets and their chat as the iPop Notifier reads them (outside iPop, InAppClient): typed passcodes are hidden. The web app,
/// the mirror, the outbox and iDesk keep the text as it was written.
public sealed class OutsideTicketFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var result = await next(ctx);
        if (InAppClient.Is(ctx.HttpContext)) return result;
        return (result as IValueHttpResult)?.Value switch
        {
            TicketMessagesDto m => Results.Ok(m with { Messages = Hide(m.Messages), Last = Hide(m.Last) }),
            IdeskTicketPreviewDto p => Results.Ok(p with { Messages = Hide(p.Messages) }),
            IdeskTicketDetailDto d => Results.Ok(d with { Title = PasscodeMask.Title(d.Title), Description = Text(d.Description), LastComment = Hide(d.LastComment) }),
            TicketDetailDto d => Results.Ok(d with { Title = PasscodeMask.Title(d.Title), Description = Text(d.Description), CriticalReason = Text(d.CriticalReason) }),
            TicketListDto l => Results.Ok(l with { Tickets = l.Tickets.Select(t => t with { Title = PasscodeMask.Title(t.Title) }).ToList() }),
            _ => result,
        };
    }

    private static string? Text(string? s) => s is null ? null : PasscodeMask.TextOrHtml(s);
    private static TicketMessageDto? Hide(TicketMessageDto? m) => m is null ? null : m with { Content = PasscodeMask.TextOrHtml(m.Content) };
    private static IReadOnlyList<TicketMessageDto> Hide(IReadOnlyList<TicketMessageDto> list) => list.Select(m => Hide(m)!).ToList();
}
