using IPop.Web.Models;

namespace IPop.Web.Services;

/// Mirrors the API's DirectoryEmployee / DirectoryDepartment (camelCase JSON both ways).
/// Roles arrives on /api/directory/me and stays empty on the employees list.
public record DirectoryEmployeeDto(
    string Nik, string Name, string? Position, string? Department, string? DepartmentCode,
    string? Site, string? SiteCode, string? Manager, string Email, string? Extension,
    string? Location, string Status, string[]? Roles = null, string? PhotoPath = null,
    bool IsFavorite = false, string? ManagerNik = null, Guid? UserId = null, string? Section = null,
    DateTime? LastSeenAt = null, string? UnitKey = null, string? UnitName = null, Guid? ManagerId = null, string? AvatarColor = null,
    string? BackOn = null, string? DivisionCode = null);

public record DirectoryDepartmentDto(string Code, string Name, string? ParentCode, int DirectMembers);
public record DirectorySiteDto(string Code, string Name);
public record DirectoryPageDto(int Total, int Page, int PageSize, DirectoryEmployeeDto[] Items, int? InScope = null, bool Fuzzy = false);

/// Mirrors the API's DirectoryDivisionMatch (camelCase JSON both ways). MatchCount is how many
/// PEOPLE matched in that division, not how many divisions matched.
public record DirectoryDivisionMatchDto(string Code, string Name, int MatchCount);

/// Mirrors the API's DirGroupDto / DirGroupMemberDto (camelCase JSON both ways).
public record DirGroupDto(Guid Id, string Name, Guid? ParentId, int SortOrder, bool IsActive, DirGroupMemberDto[] Members);
public record DirGroupMemberDto(string Nik, string Name, string? Position, string? Department, string? Site, string Status);

/// Mirrors the API's OrgNodeDto / OrgNodeMemberDto.
public record OrgNodeDto(Guid Id, string Name, string? Title, Guid? ParentId, Guid? DepartmentId, int SortOrder,
    bool IsActive, OrgNodeMemberDto[] Members);
public record OrgNodeMemberDto(string Nik, string Name, string? Position, string? Department,
    string? Site, string Status);

/// Mirrors the API's member-search rows. Email and Site tell two people with the same name apart
/// (office rule: no NIK or position for normal users).
public record MemberSearchRow(string Nik, string Name, string? Position, string? Department, Guid? UserId = null,
    string? Email = null, string? Site = null, string? PhotoId = null)
{
    public string Initials =>
        string.Concat(Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                          .Select(w => w[0]).Take(2)).ToUpperInvariant();
    public string PositionLabel => string.IsNullOrWhiteSpace(Position)
        ? (Department ?? "Directory")
        : Position;
    public string AvatarColor => AvatarPalette.For(Nik);

    /// How the person is addressed to the API: the user id when known (what Mail sends), else the NIK.
    public string Key => MailRecipientKey.ToRequest(this);

    /// True when both rows are the same person (user id when both have one, NIK otherwise): see MailRecipientKey.Same.
    public bool Is(MemberSearchRow other) => MailRecipientKey.Same(this, other);

    /// "Department · Site" for the non-admin pickers; "Directory" when neither is known.
    public string PlacementLabel =>
        string.Join(" · ", new[] { Department, Site }.Where(x => !string.IsNullOrWhiteSpace(x))) is { Length: > 0 } s ? s : "Directory";

    /// Names that occur more than once in a result list: those rows also show their email.
    public static HashSet<string> TwinNames(IEnumerable<MemberSearchRow> rows) =>
        rows.GroupBy(r => r.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
}

/// Mirrors the API's DirectoryStructure / DirectorySiteNode / DirectoryDepartmentNode /
/// DirectoryDivisionNode (camelCase JSON both ways). Suffixed Dto*Node to avoid colliding with
/// the existing flat DirectoryDepartmentDto / DirectorySiteDto.
public record DirectoryStructureNodeDto(DirectorySiteNodeDto[] Sites, int NoDivisionCount,
    DirectoryPresenceCountsDto? PresenceCounts = null, int? DataFix = null);
public record DirectoryPresenceCountsDto(int All, int Online, int Busy, int Away, int Offline);
public record DirectorySiteNodeDto(string Code, string Name, int MemberCount, DirectoryDepartmentNodeDto[] Departments);
public record DirectoryDepartmentNodeDto(string Code, string Name, int MemberCount, DirectoryDivisionNodeDto[] Divisions,
    DirectoryDepartmentNodeDto[]? Children = null);
public record DirectoryDivisionNodeDto(string Code, string Name, int MemberCount);

public static class DirectoryEmployeeKeys
{
    /// /api/chat/users/{key} leaves Nik empty for everyone but an Admin (office rule: no NIK on the wire).
    /// A caller that asked by NIK already had it, so it keeps working with that; one that asked by user id keeps the id
    /// as the person's key (chat links, the calendar and /directory/person accept an id).
    public static DirectoryEmployeeDto WithKey(this DirectoryEmployeeDto d, string requestedKey)
        => string.IsNullOrEmpty(d.Nik) ? d with { Nik = requestedKey } : d;
}
