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
    public static object? Apply(object value, Guid? me, string? myNik) => value switch
    {
        MessageDto m => Message(m, me, myNik),
        MessageResultDto r => r with { Message = r.Message is null ? null : Message(r.Message, me, myNik) },
        PinnedResultDto r => r with { SystemMessage = r.SystemMessage is null ? null : Message(r.SystemMessage, me, myNik) },
        PinnedChangeDto c => c with { SystemMessage = c.SystemMessage is null ? null : Message(c.SystemMessage, me, myNik) },
        PagedResult<MessageDto> p => p with { Items = p.Items.Select(m => Message(m, me, myNik)).ToList() },
        PagedResult<RoomListDto> p => p with { Items = p.Items.Select(Room).ToList() },
        IEnumerable<MessageDto> l => l.Select(m => Message(m, me, myNik)).ToList(),
        IEnumerable<RoomListDto> l => l.Select(Room).ToList(),
        IEnumerable<RoomMediaItemDto> l => l.Select(x => Media(x, me)).ToList(),
        IEnumerable<MemberDto> l => l.Select(x => Member(x, me)).ToList(),
        ChatRoomDto c => c with { Members = c.Members.Select(x => Member(x, me)).ToList(), MentionDirectory = c.MentionDirectory.Select(x => Mention(x, me)).ToList() },
        RoomListDto r => Room(r),
        TypingDto t => t with { UserNik = "" },
        // Already shaped for the caller by their own endpoint (People, directory pickers, profile drawer): the same "own only" rule once more.
        ChatUserEndpoints.SearchHit h => h with { Nik = OwnOrNull(h.Nik, h.Id, me) },
        ChatUserEndpoints.DirectoryRow d => d with { Nik = OwnOrNull(d.Nik, d.Id, me) },
        IEnumerable<ChatUserEndpoints.SearchHit> l => l.Select(h => h with { Nik = OwnOrNull(h.Nik, h.Id, me) }).ToList(),
        IEnumerable<ChatUserEndpoints.DirectoryRow> l => l.Select(d => d with { Nik = OwnOrNull(d.Nik, d.Id, me) }).ToList(),
        DirectoryEmployee e => e with { Nik = Own(e.Nik, e.UserId, me), ManagerNik = null },
        PeoplePageDto p => p with { Items = p.Items.Select(x => x with { Nik = OwnOrNull(x.Nik, x.Id, me) }).ToList() },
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

    internal static bool IsNikField(System.Reflection.PropertyInfo p) =>
        (p.PropertyType == typeof(string) && p.Name.EndsWith("Nik", StringComparison.Ordinal))
        || (p.PropertyType == typeof(IReadOnlyList<string>) && p.Name.EndsWith("Niks", StringComparison.Ordinal));

    private static bool Reaches(Type t, HashSet<Type> seen)
    {
        if (!seen.Add(t)) return false;
        if (t.IsArray) return Reaches(t.GetElementType()!, seen);
        if (t.IsGenericType && t.GetGenericArguments().Any(a => Reaches(a, seen))) return true;
        // Only DTOs and anonymous response objects are walked; framework types hold no NIK, and entities are not responses.
        if (t.IsPrimitive || t == typeof(string) || t.Namespace?.StartsWith("System") == true || t.Namespace?.StartsWith("IPop.Core") == true) return false;
        if (t.GetProperties().Any(IsNikField)) return true;
        return t.GetProperties().Any(p => Reaches(p.PropertyType, seen));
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
