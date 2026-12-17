namespace IPop.Web.Components.Search;

/// A module filter chip (item 205 B): only modules with results, still searching, or failed get one. Key null = All.
public sealed record SearchChip(string? Key, string Label, int? Count, bool Searching, bool Error = false);
