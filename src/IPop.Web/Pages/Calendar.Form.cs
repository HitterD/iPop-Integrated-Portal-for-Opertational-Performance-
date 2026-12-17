// Calendar page — the New/Edit event form: times, kind tile, invitees, create/edit/save.
// _Imports.razor only reaches .razor files, so usings are restated here.
using System.Net.Http.Json;
using IPop.Web.Components;
using IPop.Web.Components.Calendar;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;

namespace IPop.Web.Pages;

public partial class Calendar
{
    /// The form's times in UTC (for the kind picker's room free/busy and timeline, and the invite picker's free/busy).
    internal DateTime FormStartUtc => form.StartDate.Date.Add(form.StartTime.ToTimeSpan()).ToUniversalTime();
    internal DateTime FormEndUtc => form.EndDate.Date.Add(form.EndTime.ToTimeSpan()).ToUniversalTime();

    /// The kind picker's room timeline moved the meeting.
    // ── Date/time pills (v3 gaps, mockup screen 6) ──

    internal (DateTime? Min, DateTime? Max) FormDateRange =>
        IPop.Web.Components.Meetings.CalendarKinds.StartDateRange(form.Id is null, form.Kind, DateTime.Today);
    internal bool FormStartDisabled(TimeOnly t) =>
        IPop.Web.Components.Meetings.CalendarKinds.StartTimeDisabled(form.Id is null, form.StartDate, t, DateTime.Now);
    internal bool FormEndDisabled(TimeOnly t) =>
        IPop.Web.Components.Meetings.CalendarKinds.EndTimeDisabled(form.Kind, form.StartDate.Date.Add(form.StartTime.ToTimeSpan()), form.EndDate, t);

    /// Moving the start keeps the length (like Apple Calendar), so the end never lands before it.
    internal void ShiftStart(DateTime newStart)
    {
        var oldStart = form.StartDate.Date.Add(form.StartTime.ToTimeSpan());
        var len = form.EndDate.Date.Add(form.EndTime.ToTimeSpan()) - oldStart;
        if (form.AllDay) len = form.EndDate.Date - form.StartDate.Date;
        if (len < TimeSpan.Zero) len = TimeSpan.FromHours(1);
        var e = newStart + len;
        form.StartDate = newStart.Date; form.StartTime = TimeOnly.FromDateTime(newStart);
        if (form.AllDay) form.EndDate = e.Date;
        else { form.EndDate = e.Date; form.EndTime = TimeOnly.FromDateTime(e); }
        roomCheck = null;
    }

    internal void SetFormStartDate(DateTime d) => ShiftStart(d.Date.Add(form.StartTime.ToTimeSpan()));
    internal void SetFormStartTime(TimeOnly t) => ShiftStart(form.StartDate.Date.Add(t.ToTimeSpan()));

    internal void SetFormEndTime(TimeOnly t)
    {
        if (FormEndDisabled(t)) return;
        // A room booking's 00:00 is the end of its day.
        if (form.Kind == IPop.Web.Components.Meetings.MeetingKinds.Room && t == TimeOnly.MinValue && form.EndDate.Date == form.StartDate.Date)
            form.EndDate = form.StartDate.Date.AddDays(1);
        form.EndTime = t;
        roomCheck = null;
    }

    internal void SetFormTimes((DateTime Start, DateTime End) t)
    {
        var s = t.Start.ToLocalTime(); var e = t.End.ToLocalTime();
        form.StartDate = s.Date; form.StartTime = TimeOnly.FromDateTime(s);
        form.EndDate = e.Date; form.EndTime = TimeOnly.FromDateTime(e);
        roomCheck = null;
    }

    /// The InvitePicker's list (kept as one instance so the picker keeps its state); mirrors form.People.
    internal List<InvitePersonDto> invitees = [];
    /// Meeting edits resend the full list (organizer stays); personal events only send when inviting.
    private bool SendPeople(Guid? roomId) => roomId is null && (form.MeetingId is not null || form.People.Count > 0);

    internal void SyncInvitees() => invitees = form.People.Select(p => new InvitePersonDto(p.Nik, p.Name, p.Department)).ToList();

    internal void SetInvitees(List<InvitePersonDto> list)
    {
        invitees = list;
        form.People = list.Select(p => new MemberSearchRow(p.Key, p.Name, null, p.Department)).ToList();
        fat = null;
        if (form.People.Count > 0 && !form.AllDay) _ = InvokeAsync(async () => { await LoadFreeBusyAsync(); StateHasChanged(); });
    }

    internal void SetFormKind(string kind)
    {
        form.Kind = kind ?? "";
        form.CustomTypeId = null;
        formError = null; roomCheck = null;
        if (!IPop.Web.Components.Meetings.CalendarKinds.AllDayAllowed(form.Kind)) form.AllDay = false;
    }

    // ── Create / edit ──

    internal sealed class EventForm
    {
        public Guid? Id { get; set; }
        public Guid? MeetingId { get; set; }
        public string Title { get; set; } = "";
        public bool AllDay { get; set; }
        public DateTime StartDate { get; set; } = DateTime.Today;
        public TimeOnly StartTime { get; set; } = new(9, 0);
        public DateTime EndDate { get; set; } = DateTime.Today;
        public TimeOnly EndTime { get; set; } = new(10, 0);
        /// "" = Event, voice, room, inperson (v3 kind tiles).
        public string Kind { get; set; } = "";
        public string? RoomKey { get; set; }
        public string? Location { get; set; }
        public string? Link { get; set; }
        public string? Notes { get; set; }
        public int Reminder { get; set; } = 15;
        public string RoomIdText { get; set; } = "";
        public List<MemberSearchRow> People { get; set; } = [];
        public string Visibility { get; set; } = "busy";
        /// An Admin event type (Cuti, Sakit, …, #206); the Kind is then "" and the event is just for the owner.
        public Guid? CustomTypeId { get; set; }
    }

    /// New event from the rail button, the phone FAB or "N": the next free hour today, or 09:00 of the day being looked at
    /// when the screen is on another day / week / month (so "New event" never lands in the past or off screen).
    internal DateTime DefaultStart() =>
        CalendarLayout.NewEventStart(DateTime.Now, view is "day" || !TodayInRange ? anchor : DateTime.Today);

    internal void OpenCreate(DateTime start, bool allDay = false)
    {
        if (!CanCreate) return; // a view delegate looking at someone else's calendar
        form = new EventForm
        {
            AllDay = allDay,
            StartDate = start.Date, StartTime = TimeOnly.FromDateTime(start),
            EndDate = start.AddHours(1).Date, EndTime = TimeOnly.FromDateTime(start.AddHours(1)),
            Reminder = allDay ? 0 : 15,
            Visibility = DefaultFormVisibility,
        };
        fat = null; prefillSource = null; roomCheck = null;
        ResetRepeat();
        SyncInvitees();
        if (form.EndDate > form.StartDate && !allDay) { form.EndDate = form.StartDate; form.EndTime = new TimeOnly(23, 59); }
        detail = null; formError = null;
        CancelDrawerExit();
        drawerOpen = true; editing = true;
    }

    internal void StartEdit()
    {
        if (detail is null) return;
        var s = detail.AllDay ? detail.StartAt.Date : detail.StartAt.ToLocalTime();
        var e = detail.AllDay ? detail.EndAt.Date.AddDays(-1) : detail.EndAt.ToLocalTime();
        form = new EventForm
        {
            Id = detail.Id, MeetingId = detail.MeetingId, Title = detail.Title, AllDay = detail.AllDay,
            StartDate = s.Date, StartTime = TimeOnly.FromDateTime(s), EndDate = e.Date < s.Date ? s.Date : e.Date, EndTime = TimeOnly.FromDateTime(e),
            Location = CallsSchedule.IsOnline(detail.Location) || IPop.Application.Hall.HallBooking.RoomKey(detail.Location) is not null ? null : detail.Location,
            Link = detail.Link, Notes = detail.Notes, Reminder = detail.ReminderMinutes ?? 0,
            RoomIdText = detail.RoomId?.ToString() ?? "",
            People = detail.Attendees.Where(a => a.Nik != (detail.OwnerNik ?? Auth.Me?.Nik)).Select(a => new MemberSearchRow(a.Nik, a.Name, null, null)).ToList(),
            Visibility = detail.Visibility == "private" ? "private" : "busy",
            CustomTypeId = detail.MeetingId is null ? detail.CustomTypeId : null,
        };
        (form.Kind, form.RoomKey) = IPop.Web.Components.Meetings.CalendarKinds.FormKind(detail.MeetingKind, detail.RoomKey, detail.Location,
            detail.Attendees.Count > 0, isMeeting: detail.MeetingId is not null);
        formError = null;
        editing = true;
        fat = null; prefillSource = null; roomCheck = null;
        ResetRepeat(detail.Recurrence);
        SyncInvitees();
        if (form.People.Count > 0 && !form.AllDay) _ = InvokeAsync(async () => { await LoadFreeBusyAsync(); StateHasChanged(); });
    }

    internal void CancelEdit()
    {
        if (form.Id is null) CloseDrawer();
        else editing = false;
    }

    internal void AddPerson(MemberSearchRow row)
    {
        if (row.Nik == Auth.Me?.Nik || form.People.Any(p => p.Nik == row.Nik)) return;
        form.People.Add(row);
        SyncInvitees();
        fat = null;
        if (!form.AllDay) _ = InvokeAsync(async () => { await LoadFreeBusyAsync(); StateHasChanged(); });
    }

    internal void RemovePerson(MemberSearchRow row)
    {
        form.People.Remove(row);
        SyncInvitees();
        fat = null;
        if (form.People.Count > 0 && !form.AllDay) _ = InvokeAsync(async () => { await LoadFreeBusyAsync(); StateHasChanged(); });
    }

    internal Components.AddressBookDialog? addressBook;

    internal async Task OpenAddressBookAsync()
    {
        if (addressBook is null) return;
        foreach (var row in await addressBook.PickAsync("Invite participants", form.People.Select(p => p.Nik)))
            AddPerson(row);
        StateHasChanged();
    }

    internal async Task SaveAsync()
    {
        formError = null;
        if (string.IsNullOrWhiteSpace(form.Title)) { formError = "Add a title."; return; }
        DateTime start, end;
        if (form.AllDay)
        {
            start = DateTime.SpecifyKind(form.StartDate.Date, DateTimeKind.Utc);
            end = DateTime.SpecifyKind(form.EndDate.Date.AddDays(1), DateTimeKind.Utc);
        }
        else
        {
            start = form.StartDate.Date.Add(form.StartTime.ToTimeSpan()).ToUniversalTime();
            end = form.EndDate.Date.Add(form.EndTime.ToTimeSpan()).ToUniversalTime();
        }
        if (end <= start) { formError = "End must be after start."; return; }
        if (IPop.Web.Components.Meetings.CalendarKinds.Validate(form.Kind, form.RoomKey, form.Location) is { } kindError) { formError = kindError; return; }
        // Event + people, a chat group or an existing meeting is saved as the "event" kind (never guessed as voice / in person).
        var asMeeting = form.People.Count > 0 || !string.IsNullOrEmpty(form.RoomIdText) || form.MeetingId is not null;
        var (place, placeLink, kind) = IPop.Web.Components.Meetings.CalendarKinds.SavePlace(form.Kind, form.RoomKey, form.Location, form.Link, asMeeting);
        // A new repeating room booking checks every date first (v3 §3): clashes are skipped or moved before saving.
        List<object>? overrides = null;
        if (form.Id is null && kind == IPop.Web.Components.Meetings.MeetingKinds.Room && RepeatRule is { } rule)
        {
            if (roomCheck is null || roomCheckKey != $"{form.RoomKey}|{start:o}|{end:o}|{rule}")
            {
                await CheckRoomSeriesAsync(start, end, rule);
                if (roomCheck is { Booked: > 0 }) return;    // the form now shows the clashes; Save again books
            }
            overrides = RoomOverrides();
        }
        Guid? roomId = Guid.TryParse(form.RoomIdText, out var rid) ? rid : null;
        var body = new
        {
            title = form.Title, startAt = start, endAt = end, allDay = form.AllDay,
            location = place, link = placeLink, notes = form.Notes, kind,
            reminderMinutes = form.Reminder > 0 ? form.Reminder : (int?)null,
            roomId, visibility = form.Visibility,
            // Managing someone's calendar: a new event belongs to them (the API records me as "on behalf").
            ownerNik = form.Id is null ? managing?.Nik : null,
            attendeeNiks = SendPeople(roomId) ? form.People.Select(p => p.Nik).Where(k => !Guid.TryParse(k, out _)).ToList() : null,
            // A person added from someone's page (non-admins never hold a NIK) is named by user id.
            attendeeIds = SendPeople(roomId) ? form.People.Select(p => Guid.TryParse(p.Nik, out var g) ? g : (Guid?)null).OfType<Guid>().ToList() : null,
            // New events only: a series is created once; later edits change it through the scope question.
            recurrence = form.Id is null ? RepeatRule : null,
            overrides,
            customTypeId = form.CustomTypeId,
        };
        var scope = "this";
        if (form.Id is not null && InSeries)
        {
            var picked = await AskScopeAsync("Change");
            if (picked is null) return;
            scope = picked;
        }
        saving = true;
        try
        {
            var res = form.Id is { } id
                ? await Auth.SendAsync(HttpMethod.Put, $"/api/calendar/events/{id}?scope={scope}", body)
                : await Auth.SendAsync(HttpMethod.Post, "/api/calendar/events", body);
            if (!res.IsSuccessStatusCode)
            {
                formError = await ErrorAsync(res);
                return;
            }
            roomCheck = null;
            var saved = await res.Content.ReadFromJsonAsync<EventDetail>();
            var repeats = form.Id is null && RepeatRule is not null;
            Toasts.Show(form.Id is null
                ? repeats ? $"{RepeatOccurrences} {(saved?.MeetingId is null ? "events" : "meetings")} created · {RepeatLabel}"
                    : saved?.Type is { } st ? $"{st.Name} added to your calendar."
                    : IPop.Web.Components.Meetings.CalendarKinds.CreatedToast(saved?.MeetingKind ?? kind, saved?.MeetingId is not null)
                : scope == "this" ? "Event updated." : scope == "all" ? "All meetings in the series updated." : "This and the following meetings updated.", ToastKind.Success);
            editing = false;
            detail = saved;
            if (saved is null) CloseDrawer();
            anchor = form.StartDate.Date;
            await LoadAsync();
            if (saved is not null) _ = InvokeAsync(() => PopSavedAsync(saved.Id));
        }
        catch (Exception ex) { formError = ex.Message; }
        finally { saving = false; }
    }
}
