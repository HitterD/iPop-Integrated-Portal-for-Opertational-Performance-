using IPop.Application.Chat;
using IPop.Application.Notifications;

namespace IPop.Api.Notifications;

/// The iPop Notifier shows chat through the chat API. Outside iPop (InAppClient) typed passcodes are hidden there as in its
/// toasts; the web app and the Android app get every message as it was written.
public sealed class OutsidePasscodeFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var result = await next(ctx);
        if (InAppClient.Is(ctx.HttpContext)) return result;
        return (result as IValueHttpResult)?.Value switch
        {
            PagedResult<MessageDto> p => Results.Ok(p with { Items = p.Items.Select(Hide).ToList() }),
            PagedResult<RoomListDto> p => Results.Ok(p with { Items = p.Items.Select(r => r with { LastMessage = r.LastMessage is null ? null : PasscodeMask.Message(r.LastMessage) }).ToList() }),
            _ => result,
        };
    }

    internal static MessageDto Hide(MessageDto m) => m with
    {
        Content = PasscodeMask.Message(m.Content),
        ReplyPreview = m.ReplyPreview is { } r ? r with { Content = PasscodeMask.Message(r.Content) } : null,
    };
}
