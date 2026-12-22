namespace IPop.Application.Hris;

/// Flat employee row for bounded Directory queries (spec §6).
public record DirectoryEmployee(
    string Nik, string Name, string? Position, string? Department, string? DepartmentCode,
    string? Site, string? SiteCode, string? Manager, string Email, string? Extension,
    string? Location, string Status, string[]? Roles = null, string? PhotoPath = null,
    /// NIK pegawai yang berkorespondensi dengan pegawai ini adalah favorit pemanggil.
    bool IsFavorite = false,
    /// NIK atasan (untuk relasi bawahan di kartu profil).
    string? ManagerNik = null,
    /// Opaque key for deep links (/chat?user=…, /directory/person/…) so URLs never carry the NIK.
    Guid? UserId = null,
    /// Division name ("Section"), shown as "Department › Section" in the Directory list.
    string? Section = null,
    /// Last heartbeat (UTC), for "Last seen …" while offline. Shown to everyone by policy.
    DateTime? LastSeenAt = null,
    /// Stable actual placement identity; labels alone are not unique across units.
    string? UnitKey = null,
    string? UnitName = null,
    /// Only with Status "leave" (#206): the first working day back, serialized "yyyy-MM-dd".
    DateOnly? BackOn = null,
    /// User id of the manager (item 230): the key that replaces ManagerNik once every client has moved.
    Guid? ManagerId = null,
    /// Avatar tint derived from the NIK on the server, set only by /api/chat/users/{key} so a client without the NIK draws the same colour.
    string? AvatarColor = null,
    /// Code of the person's division, so the phone can filter its own list by the organization tree.
    string? DivisionCode = null);

public record DirectoryDepartment(string Code, string Name, string? ParentCode, int DirectMembers);
public record DirectorySite(string Code, string Name);
public record DirectoryQuery(string? Q, string? DepartmentCode, string? SiteCode,
    string? Presence, string Sort = "name", bool Desc = false, int Page = 1, int PageSize = 120);
/// InScope: with a search inside a selected site/department/section (scopeFirst), how many of the Total results are in
/// that selection; they come first. Fuzzy: nothing matched as typed, these are the closest names.
public record DirectoryPage(int Total, int Page, int PageSize, DirectoryEmployee[] Items, int? InScope = null, bool Fuzzy = false);

/// Custom directory-group tree (admin-owned folders). Read for everyone via /api/directory/dir-groups.
public record DirGroupDto(Guid Id, string Name, Guid? ParentId, int SortOrder, bool IsActive,
    DirGroupMemberDto[] Members);
public record DirGroupMemberDto(string Nik, string Name, string? Position, string? Department,
    string? Site, string Status);

/// Org-chart node tree (admin-owned positions). Read for everyone via /api/directory/org-tree.
public record OrgNodeDto(Guid Id, string Name, string? Title, Guid? ParentId, Guid? DepartmentId, int SortOrder,
    bool IsActive, OrgNodeMemberDto[] Members);
public record OrgNodeMemberDto(string Nik, string Name, string? Position, string? Department,
    string? Site, string Status);

/// Site ▸ Department ▸ Division browse tree for /api/directory/structure, plus the
/// "No Division" safety node (active users with DivisionId == null).
/// PresenceCounts carries directory-wide totals so the header tabs stay correct even
/// though the list itself is paged (counting the loaded page would show 0 for anyone
/// whose peers happen to sit on a later page).
public record DirectoryStructure(DirectorySiteNode[] Sites, int NoDivisionCount,
    DirectoryPresenceCounts? PresenceCounts = null,
    /// Admin only: how many accounts are not a person (the "Data to fix" filter).
    int? DataFix = null);
/// OnLeave (#206): people whose presence is "leave"; they are not also in Offline/Online/Busy/Away.
public record DirectoryPresenceCounts(int All, int Online, int Busy, int Away, int Offline, int OnLeave = 0);
public record DirectorySiteNode(string Code, string Name, int MemberCount, DirectoryDepartmentNode[] Departments);
/// Children are sub-departments (Department.ParentId) — the tree nests to any depth.
public record DirectoryDepartmentNode(string Code, string Name, int MemberCount, DirectoryDivisionNode[] Divisions,
    DirectoryDepartmentNode[]? Children = null);
public record DirectoryDivisionNode(string Code, string Name, int MemberCount);

/// A division matching a /api/directory/divisions?q= search, with its per-division match count.
public record DirectoryDivisionMatch(string Code, string Name, int MatchCount);
