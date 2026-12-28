using IPop.Api.Endpoints;
using IPop.Application.Notifications;

namespace IPop.Api.Notifications;

/// Meetings and calendar events. The address in the link field stays whole for "Join now"; text typed around it is masked like
/// the rest, and the room password is left out.
public static class OutsideCalendarFilter
{
    public static ValueTask<object?> Filter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next) => OutsideText.FilterAsync(ctx, next, Hide);

    private static object? Hide(object value) => value switch
    {
        MeetingEndpoints.MeetingDto m => Hide(m),
        CalendarEndpoints.CalendarEventDetailDto e => Hide(e),
        _ => null,
    };

    internal static MeetingEndpoints.MeetingDto Hide(MeetingEndpoints.MeetingDto m) => m with
    {
        Title = OutsideText.Line(m.Title), Location = OutsideText.Text(m.Location), Agenda = OutsideText.Text(m.Agenda),
        Link = PasscodeMask.JoinLink(m.Link), RoomPassword = null,
        Attendees = OutsideText.All(m.Attendees, a => a with { Note = OutsideText.Text(a.Note) }),
    };

    internal static CalendarEndpoints.CalendarEventDetailDto Hide(CalendarEndpoints.CalendarEventDetailDto e) => e with
    {
        Title = OutsideText.Line(e.Title), Location = OutsideText.Text(e.Location), Notes = OutsideText.Text(e.Notes), Link = PasscodeMask.JoinLink(e.Link),
    };
}
