using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IPop.Application.Chat;

/// Poll votes live in the message Content as "[poll]{json}", Votes: optionIndex -> [voter keys].
/// Voters used to be stored as NIK; since item 237 they are stored as user id (Guid, "D" format).
/// Old rows are never rewritten in bulk: they keep their NIK entries in the database and every read
/// goes through <see cref="Normalize"/>, so a viewer only ever sees ids (never a NIK list).
public static class PollVotes
{
    public const string Prefix = "[poll]";

    // Opaque stand-in for a NIK nobody could map to a user (account removed): stable inside one process,
    // useless as a NIK oracle because the salt is random per process.
    private static readonly byte[] Salt = RandomNumberGenerator.GetBytes(16);

    public static bool IsPoll(string? content) => content is not null && content.StartsWith(Prefix, StringComparison.Ordinal);

    /// A voter key as stored: the user id (current) or the NIK (legacy rows).
    public static bool IsId(string key) => Guid.TryParse(key, out _);

    /// Voter keys in a poll's Votes that are not user ids (legacy NIK entries), for ONE batch lookup. Empty for non-polls.
    public static IReadOnlyCollection<string> LegacyKeys(string? content)
    {
        if (!IsPoll(content) || !content!.Contains("\"Votes\"", StringComparison.Ordinal)) return [];
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (TryParse(content, out var poll) && poll["Votes"] is JsonObject votes)
            foreach (var (_, list) in votes)
                if (list is JsonArray arr)
                    foreach (var v in arr)
                        if (v?.GetValue<string>() is { Length: > 0 } key && !IsId(key)) found.Add(key);
        return found;
    }

    /// The content as a viewer may see it: every voter key is a user id. Legacy NIK entries become the id found in
    /// <paramref name="nikToId"/> (case-insensitive), or an opaque token when no user has that NIK.
    /// Not a poll, or nothing legacy in it: the SAME string comes back (no re-serialisation).
    public static string Normalize(string content, IReadOnlyDictionary<string, Guid>? nikToId)
    {
        if (!IsPoll(content) || !content.Contains("\"Votes\"", StringComparison.Ordinal)) return content;
        if (!TryParse(content, out var poll) || poll["Votes"] is not JsonObject votes) return content;
        var changed = false;
        var rebuilt = new JsonObject();
        foreach (var (option, list) in votes)
        {
            var keys = new List<string>();
            if (list is JsonArray arr)
                foreach (var v in arr)
                {
                    var key = v?.GetValue<string>();
                    if (string.IsNullOrEmpty(key)) continue;
                    var mapped = Map(key, nikToId);
                    if (!ReferenceEquals(mapped, key)) changed = true;
                    if (!keys.Contains(mapped)) keys.Add(mapped);
                }
            rebuilt[option] = JsonSerializer.SerializeToNode(keys);
        }
        if (!changed) return content;
        poll["Votes"] = rebuilt;
        return Prefix + poll.ToJsonString();
    }

    private static string Map(string key, IReadOnlyDictionary<string, Guid>? nikToId)
    {
        if (Guid.TryParse(key, out var id)) return id.ToString("D") == key ? key : id.ToString("D");
        if (nikToId is not null && nikToId.TryGetValue(key, out var userId)) return userId.ToString("D");
        return "x-" + Convert.ToHexStringLower(SHA256.HashData([.. Salt, .. Encoding.UTF8.GetBytes(key.ToUpperInvariant())]))[..16];
    }

    private static bool TryParse(string content, out JsonObject poll)
    {
        try { poll = JsonNode.Parse(content[Prefix.Length..]) as JsonObject ?? throw new JsonException(); return true; }
        catch (JsonException) { poll = null!; return false; }
    }
}
