// Calendar page — Admin event types (#206): Cuti, Sakit, Dinas luar, WFH and custom ones in New event's Kind picker, the rail's
// "Event types" fold, their colours on chips, and Find a time's leave bands.
using IPop.Web.Components.Calendar;

namespace IPop.Web.Pages;

public partial class Calendar
{
    /// The enabled types (GET /api/calendar/event-types), in Admin's order.
    internal List<EventTypeDto> eventTypes = [];
    /// The rail's "Event types" fold: closed every time the page opens (mockup s4).
    internal bool typesOpen;

    internal async Task LoadEventTypesAsync()
    {
        try { eventTypes = await Auth.GetAsync<List<EventTypeDto>>("/api/calendar/event-types") ?? []; }
        catch { /* additive: the standard kinds still work without them */ }
    }

    /// The picker's types: the enabled ones, plus the type of the event being edited if an admin has since disabled it.
    internal List<EventTypeDto> PickerTypes
    {
        get
        {
            if (form.CustomTypeId is not { } id || eventTypes.Any(t => t.Id == id) || detail?.Type is not { } tag) return eventTypes;
            return [.. eventTypes, new EventTypeDto(id, tag.Slug, tag.Name, tag.Icon, tag.Color, tag.CountsAsBusy, detail.AllDay, false, false, int.MaxValue, false, false)];
        }
    }

    /// The type picked in the form, if any.
    internal EventTypeDto? FormType => form.CustomTypeId is { } id ? PickerTypes.FirstOrDefault(t => t.Id == id) : null;

    /// Picking an Admin type: the Event kind underneath, All day on for Cuti-like types, and no people, group or room (a type is
    /// just for the owner).
    internal void SetFormCustomType(Guid id)
    {
        form.Kind = ""; form.RoomKey = null;
        form.CustomTypeId = id;
        formError = null; roomCheck = null; fat = null;
        if (FormType is { AutoAllDay: true })
        {
            form.AllDay = true;
            if (form.Reminder is > 0 and < 1440) form.Reminder = 0;
        }
        if (form.People.Count > 0 || form.RoomIdText != "")
        {
            form.People = [];
            form.RoomIdText = "";
            SyncInvitees();
        }
    }

    /// The colour classes of every type on screen (my types, colleagues' blocks, Find a time, an open event).
    internal string EventTypeStyles => CalendarEventTypeUi.StyleSheet(
        eventTypes.Select(t => (t.Slug, t.Color))
            .Concat(items.Concat(otherItems).Select(i => i.Type).Append(detail?.Type)
                .Concat(fat?.Lanes.SelectMany(l => l.Blocks.Select(b => b.Type)) ?? [])
                .OfType<EventTypeTag>().Select(t => (t.Slug, t.Color))));

    /// Find a time: a lane's leave (a busy type it may show, e.g. Cuti) as "Rina is on Cuti · Wed 16 – Fri 18 Dec".
    internal IEnumerable<(string Who, EventTypeTag Type, DateTime From, DateTime To)> FatLeaves() =>
        fat?.Lanes.SelectMany(l => l.Blocks.Where(b => b.Type is not null && b.EndAt - b.StartAt >= TimeSpan.FromHours(20))
            .Select(b => (l.UserId == Auth.Me?.UserId ? "You" : l.Name, b.Type!, b.StartAt.ToLocalTime(), b.EndAt.ToLocalTime().AddMinutes(-1)))) ?? [];

    internal static string LeaveRange(DateTime from, DateTime to) =>
        from.Date == to.Date ? from.ToString("ddd d MMM") : $"{from:ddd d} – {to:ddd d MMM}";
}
