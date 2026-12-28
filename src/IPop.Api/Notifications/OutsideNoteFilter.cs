using IPop.Application.Notes;

namespace IPop.Api.Notifications;

/// Comment threads: the quoted passage and every comment.
public static class OutsideNoteFilter
{
    public static ValueTask<object?> Filter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next) => OutsideText.FilterAsync(ctx, next, Hide);

    private static object? Hide(object value) => value switch
    {
        NoteThreadDto t => Hide(t),
        IEnumerable<NoteThreadDto> list => OutsideText.All(list, Hide),
        _ => null,
    };

    internal static NoteThreadDto Hide(NoteThreadDto t) => t with
    {
        Quote = OutsideText.Text(t.Quote), Comments = OutsideText.All(t.Comments, c => c with { Body = OutsideText.Text(c.Body)! }),
    };
}
