using System.Collections;
using System.Reflection;
using IPop.Api.Endpoints;

namespace IPop.Tests;

/// Builds any DTO with every string set to "LEAK-n" and every list holding one element, and walks a DTO graph collecting what its NIK-named
/// properties hold: the tool for "no NIK field of any Chat DTO survives redaction", independent of which fields exist today.
internal static class NikFiller
{
    /// Only a value under a NIK-NAMED property/parameter carries it; every other string is plain text, so a leak is exactly "a NIK-named field was sent".
    public const string Marker = "NIKLEAK";
    private static int _n;

    public static object? Build(Type t, int depth = 0, string? hint = null)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        var nik = hint?.Contains("nik", StringComparison.OrdinalIgnoreCase) == true;
        if (t == typeof(string)) return $"{(nik ? Marker : "txt")}-{++_n}";
        if (t == typeof(Guid)) return Guid.NewGuid();
        if (t == typeof(bool)) return false;
        if (t == typeof(int)) return 1;
        if (t == typeof(long)) return 1L;
        if (t == typeof(double)) return 1.0;
        if (t == typeof(DateTime)) return DateTime.UtcNow;
        if (t == typeof(DateOnly)) return DateOnly.FromDateTime(DateTime.UtcNow);
        if (t == typeof(TimeSpan)) return TimeSpan.FromMinutes(1);
        if (t == typeof(CancellationToken)) return default(CancellationToken);
        if (t == typeof(object)) return $"{(nik ? Marker : "txt")}-{++_n}";
        if (t.IsEnum) return Enum.GetValues(t).GetValue(0);
        if (depth > 6) return t.IsValueType ? Activator.CreateInstance(t) : null;
        if (t.IsArray) { var a = Array.CreateInstance(t.GetElementType()!, 1); a.SetValue(Build(t.GetElementType()!, depth + 1, hint), 0); return a; }
        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition(); var args = t.GetGenericArguments();
            if (def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>))
            {
                var d = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(args))!;
                d.Add(Build(args[0], depth + 1, hint)!, Build(args[1], depth + 1, hint));
                return d;
            }
            if (def == typeof(List<>) || def == typeof(IList<>) || def == typeof(IReadOnlyList<>) || def == typeof(IEnumerable<>) || def == typeof(IReadOnlyCollection<>) || def == typeof(ICollection<>))
            {
                var l = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(args[0]))!;
                l.Add(Build(args[0], depth + 1, hint));
                return l;
            }
        }
        if (t.IsInterface || t.IsAbstract) return null;
        var ctor = t.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
        if (ctor is null) return t.IsValueType ? Activator.CreateInstance(t) : null;
        var ps = ctor.GetParameters();
        var built = ps.Select(p => Build(p.ParameterType, depth + 1, p.Name)).ToArray();
        return ctor.Invoke(built);
    }

    /// Every string held by a NIK-named property anywhere in the graph (lists included).
    public static List<string> NikValues(object? root)
    {
        var found = new List<string>();
        Walk(root, found, new HashSet<object>(ReferenceEqualityComparer.Instance));
        return found;
    }

    private static void Walk(object? o, List<string> found, HashSet<object> seen)
    {
        if (o is null || o is string || o.GetType().IsPrimitive || o is Guid || o is DateTime || o is DateOnly || o is TimeSpan || o.GetType().IsEnum) return;
        if (!seen.Add(o)) return;
        if (o is IDictionary dict) { foreach (DictionaryEntry e in dict) { Walk(e.Key, found, seen); Walk(e.Value, found, seen); } return; }
        if (o is IEnumerable en) { foreach (var x in en) Walk(x, found, seen); return; }
        foreach (var p in o.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0))
        {
            object? v; try { v = p.GetValue(o); } catch { continue; }
            if (ChatNikRedaction.IsNikField(p))
            {
                if (v is string s) found.Add(s);
                else if (v is IEnumerable items) foreach (var x in items) if (x is string xs) found.Add(xs);
            }
            else Walk(v, found, seen);
        }
    }
}
