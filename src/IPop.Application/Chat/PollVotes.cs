using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IPop.Application.Chat;

/// Poll votes live in the message Content as "[poll]{json}", Votes: optionIndex -> [voter keys].
/// Voters used to be stored as NIK; since item 237 they are stored as user id (Guid, "D" format).
/// Old rows are never rewritten in bulk: they keep their NIK entries in the database and every read
/// goes through <see cref="ParsedPoll.Render"/>, so a viewer only ever sees ids (never a NIK list).
///
/// The Content is user-supplied JSON: nothing in here may throw for ANY payload (a number, an object, null or a nested
/// array where a voter string belongs, a Votes that is not an object, depth bombs). Unreadable entries are dropped.
public static class PollVotes
{
    public const string Prefix = "[poll]";

    // Opaque stand-in for a NIK nobody could map to a user (account removed): stable inside one process,
    // useless as a NIK oracle because the salt is random per process.
    private static readonly byte[] Salt = RandomNumberGenerator.GetBytes(16);

    public static bool IsPoll(string? content) => content is not null && content.StartsWith(Prefix, StringComparison.Ordinal);

    /// A voter key as stored: the user id (current) or the NIK (legacy rows).
    public static bool IsId(string key) => Guid.TryParse(key, out _);

    /// Parses ONE poll message (one parse serves both the batch NIK lookup and the render). Null for non-polls, polls without
    /// a Votes object, and anything that is not valid JSON: those are shown untouched.
    public static ParsedPoll? Parse(string? content)
    {
        if (!IsPoll(content) || !content!.Contains("\"Votes\"", StringComparison.Ordinal)) return null;
        try
        {
            if (JsonNode.Parse(content[Prefix.Length..]) is not JsonObject poll || poll["Votes"] is not JsonObject votes) return null;
            var read = new List<(string Option, List<string> Keys)>();
            var dropped = false;
            foreach (var (option, list) in votes)
            {
                var keys = new List<string>();
                if (list is JsonArray arr)
                    foreach (var v in arr)
                    {
                        if (v is JsonValue jv && jv.TryGetValue<string>(out var key) && !string.IsNullOrEmpty(key)) keys.Add(key);
                        else dropped = true;                      // number, object, null, nested array: ignored
                    }
                else dropped = true;                              // an option whose voters are not a list
                read.Add((option, keys));
            }
            return new ParsedPoll(poll, read, dropped);
        }
        catch (Exception) { return null; }                         // JsonException, depth, InvalidOperation...: never fatal
    }

    /// Voter keys in a poll's Votes that are not user ids (legacy NIK entries), for ONE batch lookup. Empty for non-polls.
    public static IReadOnlyCollection<string> LegacyKeys(string? content) => Parse(content)?.LegacyKeys ?? [];

    /// The content as a viewer may see it (see <see cref="ParsedPoll.Render"/>). Not a poll, or nothing to change: the SAME string.
    public static string Normalize(string content, IReadOnlyDictionary<string, Guid>? nikToId)
        => Parse(content)?.Render(content, nikToId) ?? content;

    /// A NEW poll as a sender may post it: an object with a Question, at least two Options (strings), AllowMultiple absent or
    /// a bool, and NO votes yet (an empty or absent Votes): a sender can never plant a voter list. Not a poll: true.
    /// <paramref name="allowVotes"/> is for an exact copy of a poll that already exists (forward): same shape, any (already stored) Votes.
    public static bool IsValidNew(string? content, bool allowVotes = false)
    {
        if (!IsPoll(content)) return true;
        try
        {
            if (JsonNode.Parse(content![Prefix.Length..]) is not JsonObject poll) return false;
            if (poll["Question"] is not JsonValue q || !q.TryGetValue<string>(out var question) || string.IsNullOrWhiteSpace(question)) return false;
            if (poll["Options"] is not JsonArray options || options.Count < 2) return false;
            foreach (var o in options)
                if (o is not JsonValue ov || !ov.TryGetValue<string>(out _)) return false;
            if (poll["AllowMultiple"] is { } am && !(am is JsonValue av && av.TryGetValue<bool>(out _))) return false;
            if (!allowVotes && poll["Votes"] is { } votes && !(votes is JsonObject vo && vo.Count == 0)) return false;
            return true;
        }
        catch (Exception) { return false; }
    }

    internal static string Map(string key, IReadOnlyDictionary<string, Guid>? nikToId)
    {
        if (Guid.TryParse(key, out var id)) return id.ToString("D") == key ? key : id.ToString("D");
        if (nikToId is not null && nikToId.TryGetValue(key, out var userId)) return userId.ToString("D");
        return "x-" + Convert.ToHexStringLower(SHA256.HashData([.. Salt, .. Encoding.UTF8.GetBytes(key.ToUpperInvariant())]))[..16];
    }

    public sealed class ParsedPoll
    {
        private readonly JsonObject _poll;
        private readonly List<(string Option, List<string> Keys)> _votes;
        private readonly bool _dropped;

        internal ParsedPoll(JsonObject poll, List<(string Option, List<string> Keys)> votes, bool dropped)
        {
            _poll = poll; _votes = votes; _dropped = dropped;
            LegacyKeys = votes.SelectMany(v => v.Keys).Where(k => !IsId(k)).ToHashSet(StringComparer.Ordinal);
        }

        /// Voter keys that are not user ids.
        public IReadOnlyCollection<string> LegacyKeys { get; }

        /// Every voter key rewritten to a user id: a legacy NIK becomes the id in <paramref name="nikToId"/> (case-insensitive) or an
        /// opaque token when no user has it; unreadable entries are gone. Nothing to change: the SAME string (no re-serialisation).
        public string Render(string content, IReadOnlyDictionary<string, Guid>? nikToId)
        {
            if (LegacyKeys.Count == 0 && !_dropped && _votes.All(v => v.Keys.All(k => Guid.TryParse(k, out var g) && g.ToString("D") == k)
                                                                    && v.Keys.Distinct().Count() == v.Keys.Count)) return content;
            try
            {
                var rebuilt = new JsonObject();
                foreach (var (option, keys) in _votes)
                {
                    var mapped = new List<string>();
                    foreach (var k in keys)
                    {
                        var m = Map(k, nikToId);
                        if (!mapped.Contains(m)) mapped.Add(m);
                    }
                    rebuilt[option] = JsonSerializer.SerializeToNode(mapped);
                }
                _poll["Votes"] = rebuilt;
                return Prefix + _poll.ToJsonString();
            }
            catch (Exception) { return Prefix + "{}"; }            // cannot happen for parsed input; never leak the raw list if it does
        }
    }
}
