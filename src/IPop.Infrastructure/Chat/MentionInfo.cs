namespace IPop.Infrastructure.Chat;

/// Who one message mentioned directly (NIKs for older clients, user ids for current ones) and whether it fanned out via @all.
internal sealed record MentionInfo(IReadOnlyList<string> Niks, IReadOnlyList<Guid> UserIds, bool All)
{
    public static readonly MentionInfo None = new([], [], false);
}
