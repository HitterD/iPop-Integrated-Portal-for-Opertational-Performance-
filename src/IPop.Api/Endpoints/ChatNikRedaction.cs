using IPop.Application.Chat;
using IPop.Application.Hris;
using IPop.Application.Search;

namespace IPop.Api.Endpoints;

/// What an ordinary user may see of a colleague's identity in Chat responses and realtime events: the NIK only for themselves
/// (office rule: NIK is admin-only). The pure rules, separate from the endpoint filter so tests can state them per DTO. Admins skip
/// all of it. A blank is "" (or an empty list) and never a removed property, so an older client that still reads the field does not crash.
internal static class ChatNikRedaction
{
    /// The response with every foreign NIK blanked, or the same object when it carries none. me/myNik = the caller. Null = FAIL CLOSED: the
    /// response type reaches a NIK field but has no rule here (a new DTO), so it must not go out as it is.
    public static object? Apply(object value, Guid? me, string? myNik)
    {
        try { return Rules(value, me, myNik); }
        catch (NotRuledException) { return null; }          // a subtype of a ruled DTO with fields of its own: refused, never half-blanked
    }

    private sealed class NotRuledException : Exception;

    /// A rule is written for exactly one DTO type: a record DERIVED from it (a `with` copy keeps the derived type and its extra fields) has no rule.
    private static T E<T>(T x) where T : class => x.GetType() == typeof(T) ? x : throw new NotRuledException();

    private static object? Rules(object value, Guid? me, string? myNik) => value switch
    {
        MessageDto m => Message(E(m), me, myNik),
        MessageResultDto r => E(r) with { Message = r.Message is null ? null : Message(E(r.Message), me, myNik) },
        PinnedResultDto r => E(r) with { SystemMessage = r.SystemMessage is null ? null : Message(E(r.SystemMessage), me, myNik) },
        PinnedChangeDto c => E(c) with { SystemMessage = c.SystemMessage is null ? null : Message(E(c.SystemMessage), me, myNik) },
        PagedResult<MessageDto> p => E(p) with { Items = p.Items.Select(m => Message(E(m), me, myNik)).ToList() },
        PagedResult<RoomListDto> p => E(p) with { Items = p.Items.Select(r => Room(E(r))).ToList() },
        IEnumerable<MessageDto> l => l.Select(m => Message(E(m), me, myNik)).ToList(),
        IEnumerable<RoomListDto> l => l.Select(r => Room(E(r))).ToList(),
        IEnumerable<RoomMediaItemDto> l => l.Select(x => Media(E(x), me)).ToList(),
        IEnumerable<MemberDto> l => l.Select(x => Member(E(x), me)).ToList(),
        IEnumerable<MentionUserDto> l => l.Select(x => Mention(E(x), me)).ToList(),
        MemberDto x => Member(E(x), me),
        MentionUserDto x => Mention(E(x), me),
        RoomMediaItemDto x => Media(E(x), me),
        ChatRoomDto c => E(c) with { Members = c.Members.Select(x => Member(E(x), me)).ToList(), MentionDirectory = c.MentionDirectory.Select(x => Mention(E(x), me)).ToList() },
        RoomListDto r => Room(E(r)),
        TypingDto t => E(t) with { UserNik = "" },
        // Already shaped for the caller by their own endpoint (People, directory pickers, profile drawer): the same "own only" rule once more.
        ChatUserEndpoints.SearchHit h => E(h) with { Nik = OwnOrNull(h.Nik, h.Id, me) },
        ChatUserEndpoints.DirectoryRow d => E(d) with { Nik = OwnOrNull(d.Nik, d.Id, me) },
        IEnumerable<ChatUserEndpoints.SearchHit> l => l.Select(h => E(h) with { Nik = OwnOrNull(h.Nik, h.Id, me) }).ToList(),
        IEnumerable<ChatUserEndpoints.DirectoryRow> l => l.Select(d => E(d) with { Nik = OwnOrNull(d.Nik, d.Id, me) }).ToList(),
        DirectoryEmployee e => E(e) with { Nik = Own(e.Nik, e.UserId, me), ManagerNik = null },
        PeoplePageDto p => E(p) with { Items = p.Items.Select(x => E(x) with { Nik = OwnOrNull(x.Nik, x.Id, me) }).ToList() },
        _ => CarriesNik(value.GetType()) ? null : value,
    };

    /// The same rules for a realtime event that goes to a whole room: there is no "caller", so nobody's NIK goes out.
    public static MessageDto ForBroadcast(MessageDto m) => Message(m, null, null);

    /// The DTOs with a NIK field that Apply has a rule for. A test keeps this in step with the real DTOs (a new NIK field must get a rule).
    internal static readonly Type[] RuledNikDtos =
    [
        typeof(MessageDto), typeof(RoomListDto), typeof(RoomMediaItemDto), typeof(MemberDto), typeof(MentionUserDto), typeof(TypingDto),
        typeof(ChatUserEndpoints.SearchHit), typeof(ChatUserEndpoints.DirectoryRow), typeof(DirectoryEmployee), typeof(PeoplePersonDto),
    ];

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> Carries = new();

    /// True when the type, or anything it holds (properties, list and generic arguments, nested), has a NIK field.
    internal static bool CarriesNik(Type t) => Carries.GetOrAdd(t, x => Reaches(x, []));

    /// A property that can hold a NIK, by NAME (case-insensitive, so a lowercase `nik` of an anonymous object counts) and by shape: a string, or
    /// any collection of strings (list, array, set). `ManagerNik`, `SenderNik`, `MentionedNiks`, `nik`, `niks`.
    internal static bool IsNikField(System.Reflection.PropertyInfo p) =>
        p.Name.Contains("nik", StringComparison.OrdinalIgnoreCase) && (p.PropertyType == typeof(string) || IsStringCollection(p.PropertyType));

    private static bool IsStringCollection(Type t)
        => t != typeof(string) && (t == typeof(string[]) || t.GetInterfaces().Append(t).Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>) && i.GetGenericArguments()[0] == typeof(string)));

    /// A declared type that says nothing about what it holds, so it cannot be shown to be NIK-free: object (alone or as an element/argument of a list,
    /// array, tuple), System.Text.Json values, dictionaries and key/value pairs and tuples with a string or object in them (a NIK may be the key),
    /// non-generic collections. A response with one is refused unless somebody wrote a rule for its type.
    internal static bool IsOpaqueType(Type t)
    {
        if (t == typeof(string)) return false;
        if (t == typeof(object)) return true;
        if (t.Namespace is { } ns && (ns == "System.Text.Json" || ns.StartsWith("System.Text.Json.", StringComparison.Ordinal))) return true;
        if (t.IsArray) return IsOpaqueType(t.GetElementType()!);
        if (t.IsGenericType)
        {
            var args = t.GetGenericArguments();
            if (args.Any(a => a == typeof(object))) return true;
            var def = t.GetGenericTypeDefinition();
            if (t.GetInterfaces().Append(t).Any(i => i.IsGenericType
                && (i.GetGenericTypeDefinition() == typeof(IDictionary<,>) || i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>))
                && i.GetGenericArguments().Any(a => a == typeof(string)))) return true;
            if ((def == typeof(KeyValuePair<,>) || def.FullName!.StartsWith("System.Tuple`") || def.FullName.StartsWith("System.ValueTuple`")) && args.Any(a => a == typeof(string))) return true;
            return false;
        }
        // A non-generic collection says nothing about its items.
        return typeof(System.Collections.IEnumerable).IsAssignableFrom(t);
    }

    internal static bool IsOpaque(System.Reflection.PropertyInfo p) => IsOpaqueType(p.PropertyType);

    private static bool Reaches(Type t, HashSet<Type> seen)
    {
        if (!seen.Add(t)) return false;
        if (IsOpaqueType(t)) return true;
        if (t.IsArray) return Reaches(t.GetElementType()!, seen);
        if (t.IsGenericType && t.GetGenericArguments().Any(a => Reaches(a, seen))) return true;
        // Only DTOs and anonymous response objects are walked; framework types hold no NIK, and entities are not responses.
        if (t.IsPrimitive || t == typeof(string) || t.Namespace?.StartsWith("System") == true || t.Namespace?.StartsWith("IPop.Core") == true) return false;
        var props = t.GetProperties().Where(p => p.GetIndexParameters().Length == 0).ToList();
        if (props.Any(p => IsNikField(p) || IsOpaque(p))) return true;
        return props.Any(p => Reaches(p.PropertyType, seen));
    }

    private static string Own(string? nik, Guid? owner, Guid? me) => owner is { } o && o != Guid.Empty && o == me ? nik ?? "" : "";

    /// For the nullable NIK fields of the People/picker rows: null stays null (that was already their "no NIK" shape).
    private static string? OwnOrNull(string? nik, Guid? owner, Guid? me) => nik is null ? null : Own(nik, owner, me);

    private static MessageDto Message(MessageDto m, Guid? me, string? myNik) => m with
    {
        SenderNik = Own(m.SenderNik, m.SenderId, me),
        // Of the NIKs mentioned, only my own (the older clients ring "mentions me" by it).
        MentionedNiks = string.IsNullOrEmpty(myNik) || me is null ? [] : m.MentionedNiks.Where(n => string.Equals(n, myNik, StringComparison.OrdinalIgnoreCase)).ToList(),
    };

    /// The partner of a DM is never the caller, so the NIK is always blank.
    private static RoomListDto Room(RoomListDto r) => r with { RecipientNik = "" };

    private static RoomMediaItemDto Media(RoomMediaItemDto x, Guid? me) => x with { SenderNik = Own(x.SenderNik, x.SenderId, me) };

    private static MemberDto Member(MemberDto m, Guid? me) => m with { Nik = Own(m.Nik, m.UserId, me) };

    private static MentionUserDto Mention(MentionUserDto m, Guid? me) => m with { Nik = Own(m.Nik, m.UserId, me) };
}
