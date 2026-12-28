namespace IPop.Infrastructure.Chat;

/// Message search matches on the stored Content. A poll keeps its voters in that Content, and rows written before item 237 hold their NIKs, so a
/// search for a NIK would find the poll: a "does this NIK exist and vote" oracle. A message whose Content carries a non-empty vote list is left out
/// of text search for everybody (an unvoted poll, and every other message, is searchable as before). Covers "[poll]{...}" and the legacy
/// "[forwarded][poll]{...}". Old rows are not rewritten.
internal static class ChatSearchPrivacy
{
    public const string VoteListMarker = "\"Votes\":{\"";
}
