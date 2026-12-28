using IPop.Api.Presence;
using System.Text.Json;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Admin → Event types (#206): Cuti, Sakit, Dinas luar, WFH (built in) and custom types. Everyone signed in reads the enabled
/// ones (New event, the Calendar rail); admins add, change, enable/disable and remove them, each change audited. Built-in types
/// and types still used by an event are never removed (409: disable instead). Mapped from <see cref="CalendarEndpoints.MapCalendar"/>.
public static class CalendarEventTypeEndpoints
{
    /// EventCount: events that use the type (admin list only).
    public record EventTypeDto(Guid Id, string Slug, string Name, string Icon, string Color, bool CountsAsBusy, bool AutoAllDay,
        bool ShowLabelToColleagues, bool SetChatOnLeave, int SortOrder, bool IsBuiltIn, bool IsEnabled, int? EventCount = null);

    /// Null fields keep the current value on update; on create Name, Icon and Color are required and CountsAsBusy defaults to true.
    public record SaveEventTypeRequest(string? Name, string? Icon, string? Color, bool? CountsAsBusy = null, bool? AutoAllDay = null,
        bool? ShowLabelToColleagues = null, bool? SetChatOnLeave = null, string? Slug = null);

    public static IEndpointRouteBuilder MapCalendarEventTypes(this IEndpointRouteBuilder app)
    {
        // GET /api/calendar/event-types — the enabled types, in order (New event's Kind picker and the rail).
        app.MapGet("/api/calendar/event-types", async (IPopDbContext db, CancellationToken ct) =>
            Results.Ok(await ListAsync(db, includeDisabled: false, ct))).RequireAuthorization();

        var admin = app.MapGroup("/api/admin/calendar/event-types").RequireAuthorization("AdminOnly")
            .RefreshesLeavePresence();   // turning "On leave" or the label on/off changes presence at once
        admin.MapGet("/", async (IPopDbContext db, CancellationToken ct) => Results.Ok(await ListAsync(db, includeDisabled: true, ct)));
        admin.MapPost("/", async (SaveEventTypeRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var (error, name, icon, color) = Validate(req, null);
            if (error is not null) return error;
            var slug = string.IsNullOrWhiteSpace(req.Slug) ? CalendarEventTypes.SlugOf(name!) : req.Slug.Trim().ToLowerInvariant();
            if (!CalendarEventTypes.IsSlug(slug)) return Invalid("invalid_slug", "Use 1–32 lower-case letters, digits and dashes for the key.");
            if (await DuplicateAsync(db, null, slug, name!, ct) is { } dup) return dup;
            var type = new CalendarEventType
            {
                Id = Guid.NewGuid(), Slug = slug, Name = name!, Icon = icon!, Color = color!,
                CountsAsBusy = req.CountsAsBusy ?? true, AutoAllDay = req.AutoAllDay ?? false,
                ShowLabelToColleagues = req.ShowLabelToColleagues ?? false, SetChatOnLeave = req.SetChatOnLeave ?? false,
                SortOrder = (await db.CalendarEventTypes.MaxAsync(t => (int?)t.SortOrder, ct) ?? 0) + 1,
                IsBuiltIn = false, IsEnabled = true, CreatedAt = DateTime.UtcNow,
            };
            db.CalendarEventTypes.Add(type);
            Audit(db, http, "calendar.event_type.create", type, Snapshot(type));
            if (await SaveOrConflictAsync(db, ct) is { } conflict) return conflict;
            return Results.Ok(await ListAsync(db, includeDisabled: true, ct));
        });
        admin.MapPut("/{id:guid}", async (Guid id, SaveEventTypeRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var type = await db.CalendarEventTypes.FirstOrDefaultAsync(t => t.Id == id, ct);
            if (type is null) return Results.NotFound();
            var (error, name, icon, color) = Validate(req, type);
            if (error is not null) return error;
            if (await DuplicateAsync(db, type.Id, type.Slug, name!, ct) is { } dup) return dup;
            var before = Snapshot(type);
            type.Name = name!; type.Icon = icon!; type.Color = color!;
            type.CountsAsBusy = req.CountsAsBusy ?? type.CountsAsBusy;
            type.AutoAllDay = req.AutoAllDay ?? type.AutoAllDay;
            type.ShowLabelToColleagues = req.ShowLabelToColleagues ?? type.ShowLabelToColleagues;
            type.SetChatOnLeave = req.SetChatOnLeave ?? type.SetChatOnLeave;
            Audit(db, http, "calendar.event_type.update", type, new { before, after = Snapshot(type) });
            if (await SaveOrConflictAsync(db, ct) is { } conflict) return conflict;
            return Results.Ok(await ListAsync(db, includeDisabled: true, ct));
        });
        admin.MapPost("/{id:guid}/enable", (Guid id, HttpContext http, IPopDbContext db, CancellationToken ct) => ToggleAsync(id, true, http, db, ct));
        admin.MapPost("/{id:guid}/disable", (Guid id, HttpContext http, IPopDbContext db, CancellationToken ct) => ToggleAsync(id, false, http, db, ct));
        admin.MapDelete("/{id:guid}", async (Guid id, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var type = await db.CalendarEventTypes.FirstOrDefaultAsync(t => t.Id == id, ct);
            if (type is null) return Results.NotFound();
            if (type.IsBuiltIn)
                return Results.Json(new { code = "built_in", message = $"{type.Name} is built in and can't be removed. Disable it instead." }, statusCode: 409);
            var used = await db.CalendarEvents.CountAsync(e => e.CustomTypeId == id, ct);
            if (used > 0)
                return Results.Json(new { code = "in_use", message = $"{used} event{(used == 1 ? "" : "s")} use {type.Name}. Disable it instead so they keep their type." }, statusCode: 409);
            db.CalendarEventTypes.Remove(type);
            Audit(db, http, "calendar.event_type.delete", type, Snapshot(type));
            await db.SaveChangesAsync(ct);
            return Results.Ok(await ListAsync(db, includeDisabled: true, ct));
        });
        return app;
    }

    public static async Task<List<EventTypeDto>> ListAsync(IPopDbContext db, bool includeDisabled, CancellationToken ct)
    {
        var q = db.CalendarEventTypes.AsNoTracking().Where(t => includeDisabled || t.IsEnabled).OrderBy(t => t.SortOrder).ThenBy(t => t.Name);
        if (!includeDisabled)
            return await q.Select(t => new EventTypeDto(t.Id, t.Slug, t.Name, t.Icon, t.Color, t.CountsAsBusy, t.AutoAllDay, t.ShowLabelToColleagues,
                t.SetChatOnLeave, t.SortOrder, t.IsBuiltIn, t.IsEnabled, null)).ToListAsync(ct);
        return await q.Select(t => new EventTypeDto(t.Id, t.Slug, t.Name, t.Icon, t.Color, t.CountsAsBusy, t.AutoAllDay, t.ShowLabelToColleagues,
            t.SetChatOnLeave, t.SortOrder, t.IsBuiltIn, t.IsEnabled, db.CalendarEvents.Count(e => e.CustomTypeId == t.Id))).ToListAsync(ct);
    }

    /// The type an event save asks for. A new pick must exist and be enabled; an event keeping the type it already has saves
    /// even after the type was disabled. A type is only for a personal event: no people, chat group, meeting kind or meeting row.
    public static async Task<(CalendarEndpoints.SaveResult Result, CalendarEventType? Type)> CheckForSaveAsync(IPopDbContext db,
        CalendarEndpoints.SaveEventRequest req, CalendarEvent? current, CancellationToken ct)
    {
        if (req.CustomTypeId is not { } id) return (CalendarEndpoints.SaveResult.Ok, null);
        if (req.HasAttendees || req.RoomId is not null || req.Kind is not null || current?.MeetingId is not null
            || IPop.Application.Hall.HallBooking.RoomKey(req.Location) is not null)
            return (CalendarEndpoints.SaveResult.EventTypePersonal, null);
        var type = await db.CalendarEventTypes.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (type is null || (!type.IsEnabled && current?.CustomTypeId != id)) return (CalendarEndpoints.SaveResult.InvalidEventType, null);
        return (CalendarEndpoints.SaveResult.Ok, type);
    }

    private static async Task<IResult> ToggleAsync(Guid id, bool enabled, HttpContext http, IPopDbContext db, CancellationToken ct)
    {
        var type = await db.CalendarEventTypes.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (type is null) return Results.NotFound();
        if (type.IsEnabled != enabled)
        {
            type.IsEnabled = enabled;
            Audit(db, http, "calendar.event_type.toggle", type, new { type.Slug, type.Name, enabled });
            await db.SaveChangesAsync(ct);
        }
        return Results.Ok(await ListAsync(db, includeDisabled: true, ct));
    }

    private static (IResult? Error, string? Name, string? Icon, string? Color) Validate(SaveEventTypeRequest req, CalendarEventType? current)
    {
        var name = req.Name?.Trim() ?? current?.Name ?? "";
        if (name.Length is 0 or > 60) return (Invalid("invalid_name", "Give the event type a name (max 60 characters)."), null, null, null);
        var icon = req.Icon?.Trim() ?? current?.Icon;
        if (!CalendarEventTypes.IsIcon(icon)) return (Invalid("invalid_icon", "Pick one of the icons shown."), null, null, null);
        var color = (req.Color?.Trim() ?? current?.Color)?.ToLowerInvariant();
        if (!CalendarEventTypes.IsColor(color)) return (Invalid("invalid_color", "Pick a colour (#rrggbb)."), null, null, null);
        return (null, name, icon, color);
    }

    private static async Task<IResult?> DuplicateAsync(IPopDbContext db, Guid? self, string slug, string name, CancellationToken ct)
    {
        var lower = name.ToLower();
        var clash = await db.CalendarEventTypes.AsNoTracking()
            .AnyAsync(t => t.Id != self && (t.Slug == slug || t.Name.ToLower() == lower), ct);
        return clash ? Results.Json(new { code = "duplicate", message = $"There is already an event type called {name}." }, statusCode: 409) : null;
    }

    /// Two admins adding the same key at once: the unique index on Slug answers instead of the duplicate check, so 409 (not 500).
    private static async Task<IResult?> SaveOrConflictAsync(IPopDbContext db, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); return null; }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return Results.Json(new { code = "duplicate", message = "There is already an event type with that name or key." }, statusCode: 409);
        }
    }

    private static IResult Invalid(string code, string message) => Results.Json(new { code, message }, statusCode: 422);

    private static object Snapshot(CalendarEventType t) => new
    {
        t.Slug, t.Name, t.Icon, t.Color, t.CountsAsBusy, t.AutoAllDay, t.ShowLabelToColleagues, t.SetChatOnLeave, t.IsEnabled, t.IsBuiltIn,
    };

    private static void Audit(IPopDbContext db, HttpContext http, string action, CalendarEventType t, object detail) =>
        db.AuditLogs.Add(new AuditLog
        {
            ActorNik = http.User.FindFirst("nik")?.Value, Action = action, Entity = "CalendarEventType", EntityId = t.Id.ToString(),
            DetailJson = JsonSerializer.Serialize(detail), CreatedAt = DateTime.UtcNow,
        });
}
