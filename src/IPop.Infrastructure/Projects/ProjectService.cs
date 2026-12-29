using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Core.Entities;
using static IPop.Application.UtcDates;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

public sealed partial class ProjectService(IPopDbContext db, INotificationGatewayService? notificationGateway = null,
    Microsoft.Extensions.Logging.ILogger<ProjectService>? log = null, INotificationNeeds? needs = null) : IProjectService
{
    private Task<bool> CanMutateTasksAsync(Guid actorId, Guid projectId, CancellationToken ct) =>
        db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId
            && (m.Role == "owner" || m.Role == "manager" || m.Role == "member"), ct);

    // ──────────────────────────────────────────────────────────────────────────
    // Projects
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<ProjectResultDto> CreateProjectAsync(Guid actorId, CreateProjectRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 200)
            return new ProjectResultDto(false, null, "invalid_name");
        if (req.Year < 2000 || req.Year > 2100)
            return new ProjectResultDto(false, null, "invalid_year");

        // The owner's user id wins; OwnerNik is the legacy key (older clients send OwnerId = empty with it).
        var ownerId = req.OwnerId == Guid.Empty ? actorId : req.OwnerId;
        if (req.OwnerId == Guid.Empty && !string.IsNullOrWhiteSpace(req.OwnerNik))
        {
            var owner = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Nik == req.OwnerNik.Trim() && u.IsActive, ct);
            if (owner is null) return new ProjectResultDto(false, null, "invalid_owner");
            ownerId = owner.Id;
        }
        if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == ownerId && u.IsActive, ct))
            return new ProjectResultDto(false, null, "invalid_owner");

        var now = DateTime.UtcNow;
        var validColors = new[] { "#2E9E5B", "#0A84FF", "#7657C4", "#FF9F0A", "#C0513A", "#18808A" };
        var color = validColors.FirstOrDefault(c => string.Equals(c, req.Color?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "#2E9E5B";
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = req.Name.Trim(),
            Description = req.Description?.Trim(),
            Color = color,
            Year = req.Year,
            OwnerId = ownerId,
            StartDate = AsUtcDate(req.StartDate),
            Deadline = AsUtcDate(req.Deadline),
            Status = "planning",
            Progress = 0,
            Risk = req.Risk?.Trim(),
            Obstacle = req.Obstacle?.Trim(),
            Goal = string.IsNullOrWhiteSpace(req.Goal) ? null : req.Goal.Trim()[..Math.Min(req.Goal.Trim().Length, 1000)],
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.Projects.Add(project);
        db.ProjectGroups.Add(new ProjectGroup
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, Name = "Tasks", Color = "#8E8E93", SortOrder = 0
        });

        var creatorRole = (ownerId == actorId) ? "owner" : "manager";
        db.ProjectMembers.Add(new ProjectMember
        {
            ProjectId = project.Id,
            UserId = actorId,
            Role = creatorRole,
            JoinedAt = now
        });

        if (ownerId != actorId)
        {
            db.ProjectMembers.Add(new ProjectMember
            {
                ProjectId = project.Id,
                UserId = ownerId,
                Role = "owner",
                JoinedAt = now
            });
        }

        // ipop-21 PERFECTION: dedicated chat room per project (interconnect).
        // Room is created atomically with the project so members can talk immediately.
        CreateProjectRoom(project, actorId, ownerId, now);
        foreach (var rule in ProjectAutomationCatalogue.All.Where(e => e.Kind != ProjectAutomationCatalogue.FormToIntake))
            db.ProjectAutomations.Add(new ProjectAutomation
            {
                Id = Guid.NewGuid(), ProjectId = project.Id, Kind = rule.Kind, ConfigJson = rule.DefaultConfigJson,
                IsEnabled = rule.DefaultOnForNewProjects, CreatedAt = now
            });

        await db.SaveChangesAsync(ct);

        if (notificationGateway != null && ownerId != actorId)
        {
            try
            {
                await notificationGateway.PublishInternalAsync(
                    clientSlug: "projects",
                    eventType: "project.member_added",
                    title: $"New Project: {project.Name}",
                    message: $"You have been assigned as the owner of project {project.Name}.",
                    target: new NotificationTarget(UserId: ownerId),
                    actorUserId: actorId,
                    idempotencyKey: ProjectNotifications.MemberKey(project.Id, ownerId, now),
                    priority: "normal",
                    targetUrl: $"/projects/{project.Id}",
                    ct: ct);
                await ProjectNotifications.RecheckAsync(db, project.Id, ownerId, ct);
            }
            catch
            {
                // Non-blocking notification delivery
            }
        }

        return new ProjectResultDto(true, await MapToProjectDtoAsync(project.Id, ct), null);
    }

    public async Task<ProjectDto?> GetProjectAsync(Guid projectId, Guid userId, CancellationToken ct)
    {
        if (!await CanViewAsync(projectId, userId, ct)) return null;

        return await MapToProjectDtoAsync(projectId, ct);
    }

    public async Task<PagedResult<ProjectListDto>> GetProjectsAsync(Guid userId, string? status, int? year, int page, int pageSize, CancellationToken ct)
    {
        var memberProjectIds = db.ProjectMembers
            .Where(m => m.UserId == userId)
            .Select(m => m.ProjectId);

        // Members see their projects; admins see every active project.
        var isAdmin = await IsAdminAsync(userId, ct);
        var query = db.Projects
            .AsNoTracking()
            .Where(p => (isAdmin || memberProjectIds.Contains(p.Id)) && p.IsActive);

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(p => p.Status == status);
        if (year.HasValue)
            query = query.Where(p => p.Year == year.Value);

        var totalCount = await query.CountAsync(ct);

        // Members and tasks are only counted, so count in SQL: loading both returned members x tasks rows per project.
        var dtos = await query
            .OrderByDescending(p => p.UpdatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(p => new ProjectListDto(
                p.Id, p.Name, p.Year, p.Owner.Name, p.Status, p.Progress, p.Deadline,
                p.Members.Count, p.Tasks.Count, p.IsActive, p.Color))
            .ToListAsync(ct);

        return new PagedResult<ProjectListDto>(dtos, totalCount, page, pageSize);
    }

    public async Task<ProjectResultDto> UpdateProjectAsync(Guid actorId, Guid projectId, UpdateProjectRequest req, CancellationToken ct)
    {
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is null) return new ProjectResultDto(false, null, "project_not_found");

        var isOwnerOrManager = await db.ProjectMembers
            .AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId && (m.Role == "owner" || m.Role == "manager"), ct);
        if (!isOwnerOrManager)
            return new ProjectResultDto(false, null, "forbidden");

        if (req.Name is not null)
        {
            if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 200)
                return new ProjectResultDto(false, null, "invalid_name");
            project.Name = req.Name.Trim();
        }
        if (req.Description is not null) project.Description = req.Description.Trim();
        if (req.Year.HasValue)
        {
            if (req.Year.Value < 2000 || req.Year.Value > 2100)
                return new ProjectResultDto(false, null, "invalid_year");
            project.Year = req.Year.Value;
        }
        var previousOwnerId = project.OwnerId;
        // The owner's user id wins; OwnerNik stays for older clients.
        if (req.OwnerId.HasValue)
        {
            if (req.OwnerId.Value == Guid.Empty || !await db.Users.AsNoTracking().AnyAsync(u => u.Id == req.OwnerId.Value && u.IsActive, ct))
                return new ProjectResultDto(false, null, "invalid_owner");
            project.OwnerId = req.OwnerId.Value;
        }
        else if (!string.IsNullOrWhiteSpace(req.OwnerNik))
        {
            var owner = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Nik == req.OwnerNik.Trim() && u.IsActive, ct);
            if (owner is null) return new ProjectResultDto(false, null, "invalid_owner");
            project.OwnerId = owner.Id;
        }
        if (req.StartDate.HasValue) project.StartDate = AsUtcDate(req.StartDate);
        if (req.Deadline.HasValue) project.Deadline = AsUtcDate(req.Deadline);
        if (req.Status is not null)
        {
            var valid = new[] { "planning", "active", "on_hold", "completed", "cancelled" };
            if (!valid.Contains(req.Status)) return new ProjectResultDto(false, null, "invalid_status");
            project.Status = req.Status;
        }
        if (req.Risk is not null) project.Risk = req.Risk.Trim();
        if (req.Obstacle is not null) project.Obstacle = req.Obstacle.Trim();
        if (req.Health is not null)
        {
            var health = req.Health.Trim().ToLowerInvariant();
            if (health.Length > 0 && !ProjectStatusDefaults.Healths.Contains(health))
                return new ProjectResultDto(false, null, "invalid_health");
            project.Health = health.Length == 0 ? null : health;
        }
        if (!string.IsNullOrWhiteSpace(req.Color))
        {
            var validColors = new[] { "#2E9E5B", "#0A84FF", "#7657C4", "#FF9F0A", "#C0513A", "#18808A" };
            var match = validColors.FirstOrDefault(c => string.Equals(c, req.Color.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null) project.Color = match;
        }

        if (project.OwnerId != previousOwnerId)
        {
            var former = await db.ProjectMembers.FirstOrDefaultAsync(m => m.ProjectId == projectId && m.UserId == previousOwnerId, ct);
            if (former is not null) former.Role = "member";
            var successor = await db.ProjectMembers.FirstOrDefaultAsync(m => m.ProjectId == projectId && m.UserId == project.OwnerId, ct);
            if (successor is null)
                db.ProjectMembers.Add(new ProjectMember { ProjectId = projectId, UserId = project.OwnerId, Role = "owner", JoinedAt = DateTime.UtcNow });
            else successor.Role = "owner";
            var linked = await db.ProjectRooms.FirstOrDefaultAsync(r => r.ProjectId == projectId, ct);
            if (linked is not null)
            {
                var oldChat = await db.ChatRoomMembers.FirstOrDefaultAsync(m => m.RoomId == linked.RoomId && m.UserId == previousOwnerId && m.LeftAt == null, ct);
                var successorChatRole = oldChat?.Role == "owner" ? "owner" : "admin";
                if (oldChat is not null) oldChat.Role = "member";
                var newChat = await db.ChatRoomMembers.FirstOrDefaultAsync(m => m.RoomId == linked.RoomId && m.UserId == project.OwnerId && m.LeftAt == null, ct);
                if (newChat is not null) newChat.Role = successorChatRole;
                else
                {
                    db.ChatRoomMembers.Add(new ChatRoomMember { Id = Guid.NewGuid(), RoomId = linked.RoomId, UserId = project.OwnerId, Role = successorChatRole, JoinedAt = DateTime.UtcNow });
                    await IPop.Infrastructure.Meetings.GroupEventAccess.StageBackAsync(db, linked.RoomId, project.OwnerId, ct);
                }
            }
        }
        project.UpdatedAt = DateTime.UtcNow;

        // ipop-21 PERFECTION: sync room name when project is renamed
        if (req.Name is not null)
        {
            var pr = await db.ProjectRooms.FirstOrDefaultAsync(r => r.ProjectId == projectId, ct);
            if (pr is not null)
            {
                var room = await db.ChatRooms.FirstOrDefaultAsync(r => r.Id == pr.RoomId, ct);
                if (room is not null) room.Name = NotificationText.Cut(project.Name, ProjectRoom.NameMax);
            }
        }

        await db.SaveChangesAsync(ct);

        return new ProjectResultDto(true, await MapToProjectDtoAsync(projectId, ct), null);
    }

    public async Task<MemberResultDto> DeleteProjectAsync(Guid actorId, Guid projectId, CancellationToken ct)
    {
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is null) return new MemberResultDto(false, "project_not_found");

        var isOwner = await db.ProjectMembers
            .AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId && m.Role == "owner", ct);
        if (!isOwner)
            return new MemberResultDto(false, "forbidden");

        project.IsActive = false;
        project.UpdatedAt = DateTime.UtcNow;

        // ipop-21 PERFECTION: deactivate the linked chat room too
        var pr = await db.ProjectRooms.FirstOrDefaultAsync(r => r.ProjectId == projectId, ct);
        if (pr is not null)
        {
            var room = await db.ChatRooms.FirstOrDefaultAsync(r => r.Id == pr.RoomId, ct);
            if (room is not null) room.IsActive = false;
        }

        await ProjectNotifications.StageProjectDeletedAsync(db, projectId, pr?.RoomId, ct);
        await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        return new MemberResultDto(true, null);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Groups
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ProjectGroupDto>?> GetGroupsAsync(Guid projectId, Guid userId, CancellationToken ct, DateTime? localToday = null)
    {
        if (!await CanViewAsync(projectId, userId, ct)) return null;
        // Npgsql only accepts Kind=Utc for timestamptz; the client's local date arrives Unspecified.
        var day = AsUtcDate((localToday ?? DateTime.UtcNow).Date);
        return await db.ProjectGroups.AsNoTracking().Where(g => g.ProjectId == projectId)
            .OrderBy(g => g.SortOrder).ThenBy(g => g.Id)
            .Select(g => new ProjectGroupDto(g.Id, g.ProjectId, g.Name, g.Color, g.SortOrder,
                g.Tasks.Count(t => t.ParentTaskId == null),
                g.Tasks.Count(t => t.ParentTaskId == null) == 0 ? 0 :
                    g.Tasks.Count(t => t.ParentTaskId == null && t.Status == "done") * 100 /
                    g.Tasks.Count(t => t.ParentTaskId == null),
                g.Tasks.Count(t => t.ParentTaskId == null && t.Status != "done" && t.DueDate < day)))
            .ToListAsync(ct);
    }

    private Task<bool> CanManageGroupsAsync(Guid actorId, Guid projectId, CancellationToken ct) =>
        db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId &&
            (m.Role == "owner" || m.Role == "manager"), ct);

    private static string? GroupColor(string? value) => value is null ? "#8E8E93" :
        new[] { "#8E8E93", "#0A84FF", "#FF9F0A", "#34C759", "#7657C4", "#C0513A" }
            .FirstOrDefault(c => string.Equals(c, value.Trim(), StringComparison.OrdinalIgnoreCase));

    public async Task<GroupResultDto> CreateGroupAsync(Guid actorId, Guid projectId, CreateProjectGroupRequest req, CancellationToken ct)
    {
        if (!await CanManageGroupsAsync(actorId, projectId, ct)) return new(false, null, "forbidden");
        var name = req.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100) return new(false, null, "invalid_name");
        var color = GroupColor(req.Color);
        if (color is null) return new(false, null, "invalid_color");
        var sort = await db.ProjectGroups.Where(g => g.ProjectId == projectId).Select(g => (int?)g.SortOrder).MaxAsync(ct) ?? 0;
        var group = new ProjectGroup { Id = Guid.NewGuid(), ProjectId = projectId, Name = name, Color = color, SortOrder = sort + 100 };
        db.ProjectGroups.Add(group);
        await db.SaveChangesAsync(ct);
        return new(true, new(group.Id, projectId, name, color, group.SortOrder, 0, 0, 0), null);
    }

    public async Task<GroupResultDto> UpdateGroupAsync(Guid actorId, Guid groupId, UpdateProjectGroupRequest req, CancellationToken ct)
    {
        var group = await db.ProjectGroups.FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (group is null) return new(false, null, "group_not_found");
        if (!await CanManageGroupsAsync(actorId, group.ProjectId, ct)) return new(false, null, "forbidden");
        var name = req.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100) return new(false, null, "invalid_name");
        var color = req.Color is null ? group.Color : GroupColor(req.Color);
        if (color is null) return new(false, null, "invalid_color");
        group.Name = name;
        group.Color = color;
        await db.SaveChangesAsync(ct);
        var summary = (await GetGroupsAsync(group.ProjectId, actorId, ct))!.First(g => g.Id == groupId);
        return new(true, summary, null);
    }

    public async Task<MemberResultDto> ReorderGroupsAsync(Guid actorId, Guid projectId, ReorderProjectGroupsRequest req, CancellationToken ct)
    {
        if (!await CanManageGroupsAsync(actorId, projectId, ct)) return new(false, "forbidden");
        var groups = await db.ProjectGroups.Where(g => g.ProjectId == projectId).ToListAsync(ct);
        if (req.GroupIds is null || req.GroupIds.Count != groups.Count || req.GroupIds.Distinct().Count() != groups.Count ||
            req.GroupIds.Except(groups.Select(g => g.Id)).Any()) return new(false, "invalid_groups");
        for (var i = 0; i < req.GroupIds.Count; i++) groups.First(g => g.Id == req.GroupIds[i]).SortOrder = i * 100;
        await db.SaveChangesAsync(ct);
        return new(true, null);
    }

    public async Task<DeleteGroupResultDto> DeleteGroupAsync(Guid actorId, Guid groupId, CancellationToken ct)
    {
        var group = await db.ProjectGroups.FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (group is null) return new(false, null, "group_not_found");
        if (!await CanManageGroupsAsync(actorId, group.ProjectId, ct)) return new(false, null, "forbidden");
        var others = await db.ProjectGroups.Where(g => g.ProjectId == group.ProjectId && g.Id != groupId)
            .OrderBy(g => g.SortOrder).ThenBy(g => g.Id).ToListAsync(ct);
        if (others.Count == 0) return new(false, null, "last_group");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var movedIds = await db.ProjectTasks.Where(t => t.ProjectId == group.ProjectId && t.GroupId == groupId)
            .Select(t => t.Id).ToListAsync(ct);
        await db.ProjectTasks.Where(t => t.ProjectId == group.ProjectId && t.GroupId == groupId)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.GroupId, others[0].Id), ct);
        var snapshot = new DeletedProjectGroupDto(group.Id, group.ProjectId, group.Name, group.Color, group.SortOrder, others[0].Id, movedIds);
        // ExecuteUpdate bypasses tracked entities; clear stale navigations before deleting the group.
        db.ChangeTracker.Clear();
        var deleted = await db.ProjectGroups.FirstAsync(g => g.Id == groupId, ct);
        db.ProjectGroups.Remove(deleted);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(true, snapshot, null);
    }

    public async Task<GroupResultDto> RestoreGroupAsync(Guid actorId, Guid projectId, DeletedProjectGroupDto snapshot, CancellationToken ct)
    {
        if (snapshot is null || snapshot.ProjectId != projectId) return new(false, null, "invalid_snapshot");
        if (!await CanManageGroupsAsync(actorId, projectId, ct)) return new(false, null, "forbidden");
        var name = snapshot.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100) return new(false, null, "invalid_name");
        var color = GroupColor(snapshot.Color);
        if (color is null) return new(false, null, "invalid_color");
        var taskIds = (snapshot.TaskIds ?? []).Distinct().ToList();
        if (taskIds.Count > 5000) return new(false, null, "invalid_snapshot");
        if (await db.ProjectGroups.AnyAsync(g => g.Id == snapshot.GroupId, ct)) return new(false, null, "group_exists");
        if (!await db.ProjectGroups.AnyAsync(g => g.Id == snapshot.MovedToGroupId && g.ProjectId == projectId, ct))
            return new(false, null, "invalid_group");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ProjectGroups.Add(new ProjectGroup { Id = snapshot.GroupId, ProjectId = projectId, Name = name, Color = color, SortOrder = snapshot.SortOrder });
        await db.SaveChangesAsync(ct);
        // Only tasks still sitting in the fallback group go back; anything moved since stays put.
        await db.ProjectTasks.Where(t => t.ProjectId == projectId && t.GroupId == snapshot.MovedToGroupId && taskIds.Contains(t.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.GroupId, snapshot.GroupId), ct);
        await transaction.CommitAsync(ct);
        var summary = (await GetGroupsAsync(projectId, actorId, ct))!.First(g => g.Id == snapshot.GroupId);
        return new(true, summary, null);
    }

    public async Task<TaskResultDto> MoveTaskToGroupAsync(Guid actorId, Guid taskId, MoveTaskToGroupRequest req, CancellationToken ct)
    {
        var task = await db.ProjectTasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return new(false, null, "task_not_found");
        if (!await CanMutateTasksAsync(actorId, task.ProjectId, ct))
            return new(false, null, "forbidden");
        if (!await db.ProjectGroups.AnyAsync(g => g.Id == req.GroupId && g.ProjectId == task.ProjectId, ct))
            return new(false, null, "invalid_group");
        if (task.ParentTaskId is not null) return new(false, null, "move_parent_instead");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        task.GroupId = req.GroupId;
        task.UpdatedAt = DateTime.UtcNow;
        await db.ProjectTasks.Where(t => t.ParentTaskId == taskId)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.GroupId, req.GroupId), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(true, await MapToTaskDtoAsync(taskId, ct), null);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Members
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<MemberResultDto> AddMemberAsync(Guid actorId, Guid projectId, AddProjectMemberRequest req, CancellationToken ct)
    {
        var isOwnerOrManager = await db.ProjectMembers
            .AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId && (m.Role == "owner" || m.Role == "manager"), ct);
        if (!isOwnerOrManager)
            return new MemberResultDto(false, "forbidden");

        var targetUserId = req.UserId;
        if (targetUserId == Guid.Empty && !string.IsNullOrWhiteSpace(req.Nik))
        {
            var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Nik == req.Nik.Trim() && x.IsActive, ct);
            if (u is not null) targetUserId = u.Id;
        }

        if (targetUserId == Guid.Empty || !await db.Users.AsNoTracking().AnyAsync(u => u.Id == targetUserId, ct))
            return new MemberResultDto(false, "invalid_user");

        var exists = await db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == targetUserId, ct);
        if (exists) return new MemberResultDto(true, null);

        var validRoles = new[] { "owner", "manager", "member", "viewer" };
        var role = string.IsNullOrWhiteSpace(req.Role) ? "member" : req.Role.Trim();
        if (!validRoles.Contains(role)) return new MemberResultDto(false, "invalid_role");

        var joinedAt = DateTime.UtcNow;
        db.ProjectMembers.Add(new ProjectMember
        {
            ProjectId = projectId,
            UserId = targetUserId,
            Role = role,
            JoinedAt = joinedAt
        });

        await db.SaveChangesAsync(ct);

        // ipop-21 PERFECTION: sync chat room membership
        await SyncProjectMemberToRoomAsync(projectId, targetUserId, role, ct);

        if (notificationGateway != null && targetUserId != actorId)
        {
            try
            {
                var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct);
                var projectName = project?.Name ?? "Project";

                await notificationGateway.PublishInternalAsync(
                    clientSlug: "projects",
                    eventType: "project.member_added",
                    title: $"Joined Project: {projectName}",
                    message: $"You have been added as {role} to project {projectName}.",
                    target: new NotificationTarget(UserId: targetUserId),
                    actorUserId: actorId,
                    idempotencyKey: ProjectNotifications.MemberKey(projectId, targetUserId, joinedAt),
                    priority: "normal",
                    targetUrl: $"/projects/{projectId}",
                    ct: ct);
                await ProjectNotifications.RecheckAsync(db, projectId, targetUserId, ct);
            }
            catch
            {
                // Non-blocking notification delivery
            }
        }

        return new MemberResultDto(true, null);
    }

    public async Task<MemberResultDto> RemoveMemberAsync(Guid actorId, Guid projectId, Guid userId, CancellationToken ct)
    {
        var isOwnerOrManager = await db.ProjectMembers
            .AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId && (m.Role == "owner" || m.Role == "manager"), ct);
        if (!isOwnerOrManager)
            return new MemberResultDto(false, "forbidden");

        var member = await db.ProjectMembers.FirstOrDefaultAsync(m => m.ProjectId == projectId && m.UserId == userId, ct);
        if (member is null) return new MemberResultDto(false, "member_not_found");

        if (member.Role == "owner")
        {
            var ownerCount = await db.ProjectMembers.CountAsync(m => m.ProjectId == projectId && m.Role == "owner", ct);
            if (ownerCount <= 1) return new MemberResultDto(false, "cannot_remove_last_owner");
        }

        // Stage all changes together; one SaveChanges transaction prevents a removed member
        // retaining task assignments, access to the linked room or old notifications about either.
        var assignments = await db.ProjectTaskAssignees
            .Where(a => a.UserId == userId && a.Task.ProjectId == projectId)
            .ToListAsync(ct);
        db.ProjectTaskAssignees.RemoveRange(assignments);
        db.ProjectMembers.Remove(member);
        var room = await RemoveMemberFromProjectRoomAsync(projectId, userId, ct);
        await ProjectNotifications.StageMemberRemovedAsync(db, projectId, userId, ct);
        await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        if (room is { } left)
        {
            await IPop.Infrastructure.Meetings.GroupEventAccess.RecheckLeftAsync(db, left, userId, ct);
            await IPop.Infrastructure.Notes.NoteService.ClearRoomNotificationsAsync(db, left, [userId], log);
        }

        return new MemberResultDto(true, null);
    }

    public async Task<MemberResultDto> SetMemberRoleAsync(Guid actorId, Guid projectId, Guid userId, string role, CancellationToken ct)
    {
        var isOwnerOrManager = await db.ProjectMembers
            .AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId && (m.Role == "owner" || m.Role == "manager"), ct);
        if (!isOwnerOrManager) return new MemberResultDto(false, "forbidden");

        role = (role ?? "").Trim();
        if (role is not ("member" or "viewer")) return new MemberResultDto(false, "invalid_role");

        var member = await db.ProjectMembers.FirstOrDefaultAsync(m => m.ProjectId == projectId && m.UserId == userId, ct);
        if (member is null) return new MemberResultDto(false, "member_not_found");
        // Owners and managers keep their role; only member <-> viewer is switched here.
        if (member.Role is "owner" or "manager") return new MemberResultDto(false, "forbidden");

        if (member.Role != role)
        {
            member.Role = role;
            await db.SaveChangesAsync(ct);
        }
        return new MemberResultDto(true, null);
    }

    public async Task<IReadOnlyList<ProjectMemberDto>> GetMembersAsync(Guid projectId, CancellationToken ct)
    {
        return await db.ProjectMembers
            .AsNoTracking()
            .Where(m => m.ProjectId == projectId)
            .Include(m => m.User)
            .OrderBy(m => m.JoinedAt)
            .Select(m => new ProjectMemberDto(m.UserId, m.User.Nik, m.User.Name, m.Role, m.JoinedAt))
            .ToListAsync(ct);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Tasks
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<TaskResultDto> CreateTaskAsync(Guid actorId, CreateTaskRequest req, CancellationToken ct)
    {
        var isMember = await CanMutateTasksAsync(actorId, req.ProjectId, ct);
        if (!isMember) return new TaskResultDto(false, null, "forbidden");

        if (string.IsNullOrWhiteSpace(req.Title) || req.Title.Length > 300)
            return new TaskResultDto(false, null, "invalid_title");

        var validStatus = new[] { "todo", "doing", "review", "done" };
        var status = string.IsNullOrWhiteSpace(req.Status) ? "todo" : req.Status.Trim();
        if (req.StatusOptionId is null && !validStatus.Contains(status)) return new TaskResultDto(false, null, "invalid_status");
        var resolved = await ResolveStatusAsync(req.ProjectId, status, req.StatusOptionId, null, ct);
        if (resolved.Error is not null) return new TaskResultDto(false, null, resolved.Error);
        status = resolved.Stage;

        Guid? parentGroupId = null;
        if (req.ParentTaskId.HasValue)
        {
            parentGroupId = await db.ProjectTasks.Where(t => t.Id == req.ParentTaskId.Value && t.ProjectId == req.ProjectId)
                .Select(t => (Guid?)t.GroupId).FirstOrDefaultAsync(ct);
            if (parentGroupId is null) return new TaskResultDto(false, null, "parent_not_found");
        }
        var groupId = req.GroupId ?? parentGroupId ?? await db.ProjectGroups
            .Where(g => g.ProjectId == req.ProjectId).OrderBy(g => g.SortOrder).Select(g => g.Id).FirstOrDefaultAsync(ct);
        if (groupId == Guid.Empty || !await db.ProjectGroups.AnyAsync(g => g.Id == groupId && g.ProjectId == req.ProjectId, ct))
            return new TaskResultDto(false, null, "invalid_group");
        if (parentGroupId.HasValue && parentGroupId.Value != groupId)
            return new TaskResultDto(false, null, "invalid_group");

        var now = DateTime.UtcNow;
        var maxSort = await db.ProjectTasks
            // A checklist item goes to the end of its checklist whatever the status of its neighbours.
            .Where(t => t.ProjectId == req.ProjectId && (req.ParentTaskId != null || t.Status == status) && t.ParentTaskId == req.ParentTaskId)
            .Select(t => (int?)t.SortOrder)
            .MaxAsync(ct) ?? 0;

        var task = new ProjectTask
        {
            Id = Guid.NewGuid(),
            ProjectId = req.ProjectId,
            GroupId = groupId,
            ParentTaskId = req.ParentTaskId,
            Title = req.Title.Trim(),
            Description = req.Description?.Trim(),
            Status = status,
            StatusOptionId = resolved.OptionId,
            Priority = req.Priority?.Trim(),
            StartDate = AsUtcDate(req.StartDate),
            DueDate = AsUtcDate(req.DueDate),
            EstimatedHours = req.EstimatedHours,
            SortOrder = maxSort + 100,
            Tags = req.Tags?.Trim(),
            CreatedById = actorId,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = status == "done" ? now : null
        };

        db.ProjectTasks.Add(task);
        await AddCreateTimeDependenciesAsync(task, req.Dependencies, ct);
        await db.SaveChangesAsync(ct);

        await RecalculateProgressAsync(req.ProjectId, ct);

        return new TaskResultDto(true, await MapToTaskDtoAsync(task.Id, ct), null);
    }

    public async Task<ProjectTaskDto?> GetTaskAsync(Guid taskId, Guid userId, CancellationToken ct)
    {
        var task = await db.ProjectTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return null;

        if (!await CanViewAsync(task.ProjectId, userId, ct)) return null;

        return await MapToTaskDtoAsync(taskId, ct);
    }

    public async Task<IReadOnlyList<ProjectTaskDto>> GetTasksAsync(Guid projectId, Guid? parentTaskId, CancellationToken ct)
    {
        var tasks = await db.ProjectTasks
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId && t.ParentTaskId == parentTaskId)
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.CreatedAt)
            .Include(t => t.CreatedBy)
            .Include(t => t.Assignees).ThenInclude(a => a.User)
            .Include(t => t.Subtasks)
            .ToListAsync(ct);

        var result = new List<ProjectTaskDto>();
        // Agregasi penanda per halaman (bukan per baris) — 3 query untuk seluruh daftar.
        var taskIds = tasks.Select(t => t.Id).ToList();
        var commentCounts = await db.ProjectTaskComments.Where(c => taskIds.Contains(c.TaskId) && !c.IsDeleted)
            .GroupBy(c => c.TaskId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var attachmentCounts = await db.ProjectTaskAttachments.Where(a => taskIds.Contains(a.TaskId) && !a.IsDeleted)
            .GroupBy(a => a.TaskId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var reminderTaskIds = (await db.ProjectTaskReminders.Where(r => taskIds.Contains(r.TaskId) && r.SentAt == null)
            .Select(r => r.TaskId).Distinct().ToListAsync(ct)).ToHashSet();
        foreach (var t in tasks)
        {
            var assignees = t.Assignees.Select(a => new ProjectTaskAssigneeDto(a.UserId, a.User.Nik, a.User.Name, a.Role, a.AssignedAt)).ToList();
            var subCount = t.Subtasks.Count;
            var subDone = t.Subtasks.Count(s => s.Status == "done");
            result.Add(new ProjectTaskDto(
                t.Id, t.ProjectId, t.ParentTaskId, t.Title, t.Description, t.Status, t.Priority,
                t.StartDate, t.DueDate, t.EstimatedHours, t.ActualHours, t.SortOrder,
                t.Dependencies, t.IsRecurring, t.RecurrenceRule, t.IsTemplate,
                t.Tags,
                t.CreatedById, t.CreatedBy?.Name ?? "Unknown",
                assignees, subCount, subDone, t.CreatedAt, t.UpdatedAt,
                commentCounts.GetValueOrDefault(t.Id), attachmentCounts.GetValueOrDefault(t.Id), reminderTaskIds.Contains(t.Id), t.GroupId,
                CompletedAt: t.CompletedAt, StatusOptionId: t.StatusOptionId,
                DeadlineDate: t.DeadlineDate, ConstraintType: t.ConstraintType, ConstraintDate: t.ConstraintDate));
        }
        return await WithDependenciesAsync(result, ct);
    }

    public async Task<TaskResultDto> UpdateTaskAsync(Guid actorId, Guid taskId, UpdateTaskRequest req, CancellationToken ct)
    {
        var task = await db.ProjectTasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return new TaskResultDto(false, null, "task_not_found");

        var isMember = await CanMutateTasksAsync(actorId, task.ProjectId, ct);
        if (!isMember) return new TaskResultDto(false, null, "forbidden");

        // Diskusi Tugas (Fase 2): catat perubahan penting ke riwayat aktivitas.
        var activityRows = new List<ProjectTaskActivity>();
        Guid? nextRecurringId = null;
        string? hookOldStage = null;
        Guid? hookOldOption = null;
        void Track(string action, string? oldVal, string? newVal)
            => activityRows.Add(new ProjectTaskActivity
            {
                Id = Guid.NewGuid(), TaskId = taskId, ActorId = actorId,
                Action = action, OldValue = oldVal, NewValue = newVal, CreatedAt = DateTime.UtcNow
            });

        if (req.Title is not null)
        {
            if (string.IsNullOrWhiteSpace(req.Title) || req.Title.Length > 300)
                return new TaskResultDto(false, null, "invalid_title");
            if (task.Title != req.Title.Trim()) Track("title_changed", task.Title, req.Title.Trim());
            task.Title = req.Title.Trim();
        }
        if (req.Description is not null) task.Description = req.Description.Trim();
        if (req.Priority is not null)
        {
            if (task.Priority != req.Priority.Trim()) Track("priority_changed", task.Priority, req.Priority.Trim());
            task.Priority = req.Priority.Trim();
        }
        if (req.ClearStartDate) task.StartDate = null;
        else if (req.StartDate.HasValue) task.StartDate = AsUtcDate(req.StartDate);
        if (req.ClearDueDate)
        {
            if (task.DueDate is not null) Track("due_changed", task.DueDate.Value.ToString("yyyy-MM-dd"), null);
            task.DueDate = null;
        }
        else if (req.DueDate.HasValue)
        {
            var due = AsUtcDate(req.DueDate.Value);
            if (task.DueDate != due) Track("due_changed", task.DueDate?.ToString("yyyy-MM-dd"), due.ToString("yyyy-MM-dd"));
            task.DueDate = due;
        }
        if (req.ClearEstimatedHours) task.EstimatedHours = null;
        else if (req.EstimatedHours.HasValue) task.EstimatedHours = req.EstimatedHours;
        // ActualHours is the sum of time entries (Phase 3); a typed value is ignored.
        if (req.SortOrder.HasValue) task.SortOrder = req.SortOrder.Value;
        // Dependencies are rows now (PUT /tasks/{id}/dependencies); the legacy string is ignored.
        if (req.IsRecurring.HasValue || req.RecurrenceRule is not null)
        {
            var wasRecurring = task.IsRecurring;
            var oldRule = task.RecurrenceRule;
            if (ApplyRecurrence(task, req.IsRecurring, req.RecurrenceRule) is { } recurrenceError)
                return new TaskResultDto(false, null, recurrenceError);
            if (wasRecurring != task.IsRecurring || oldRule != task.RecurrenceRule)
                Track("recurrence_changed", wasRecurring ? oldRule : null, task.IsRecurring ? task.RecurrenceRule : null);
        }
        if (req.IsTemplate.HasValue) task.IsTemplate = req.IsTemplate.Value;
        if (req.Tags is not null) task.Tags = req.Tags.Trim();

        if (req.ClearDeadline) task.DeadlineDate = null;
        else if (req.DeadlineDate.HasValue) task.DeadlineDate = AsUtcDate(req.DeadlineDate.Value).Date;
        if (req.ClearConstraint) { task.ConstraintType = null; task.ConstraintDate = null; }
        else if (req.ConstraintType is not null || req.ConstraintDate.HasValue)
        {
            var ctype = (req.ConstraintType ?? task.ConstraintType)?.Trim().ToLowerInvariant();
            var cdate = req.ConstraintDate.HasValue ? AsUtcDate(req.ConstraintDate.Value).Date : task.ConstraintDate;
            if (!GanttScheduler.IsValidConstraintType(ctype) || cdate is null
                || cdate < GanttService.MinImportDate || cdate > GanttService.MaxImportDate)
                return new TaskResultDto(false, null, "invalid_constraint");
            if (ctype == "mso" && (task.StartDate is null || task.StartDate.Value.Date != cdate.Value))
            {
                // A must-start-on constraint pins the task: move its start (keeping duration) onto the date.
                var span = task.StartDate.HasValue && task.DueDate.HasValue ? task.DueDate.Value.Date - task.StartDate.Value.Date : TimeSpan.Zero;
                task.StartDate = AsUtcDate(cdate.Value);
                if (task.DueDate.HasValue || span > TimeSpan.Zero) task.DueDate = AsUtcDate(cdate.Value + span);
            }
            task.ConstraintType = ctype;
            task.ConstraintDate = cdate;
        }

        if (req.Status is not null || req.StatusOptionId is not null)
        {
            var valid = new[] { "todo", "doing", "review", "done" };
            if (req.StatusOptionId is null && !valid.Contains(req.Status)) return new TaskResultDto(false, null, "invalid_status");
            var resolved = await ResolveStatusAsync(task.ProjectId, req.Status ?? task.Status, req.StatusOptionId, task, ct);
            if (resolved.Error is not null) return new TaskResultDto(false, null, resolved.Error);
            var newStatus = resolved.Stage;
            hookOldStage = task.Status;
            hookOldOption = task.StatusOptionId;

            if (newStatus == "done" && task.Status != "done"
                && (await UnmetDependenciesAsync([taskId], ct)).Count > 0)
                return new TaskResultDto(false, null, "unmet_dependencies");

            if (newStatus != task.Status)
            {
                if (newStatus == "done") nextRecurringId = await QueueNextRecurrenceAsync(task, actorId, ct);
                Track("status_changed", task.Status, newStatus);
                var maxSort = await db.ProjectTasks
                    .Where(t => t.ProjectId == task.ProjectId && t.Status == newStatus && t.ParentTaskId == task.ParentTaskId)
                    .Select(t => (int?)t.SortOrder)
                    .MaxAsync(ct) ?? 0;
                task.SortOrder = maxSort + 100;
            }
            SetStatus(task, newStatus, DateTime.UtcNow);
            task.StatusOptionId = resolved.OptionId;
        }

        task.UpdatedAt = DateTime.UtcNow;

        if (activityRows.Count > 0) db.ProjectTaskActivities.AddRange(activityRows);
        var settled = ProjectNeeds.Before(db);
        await db.SaveChangesAsync(ct);
        await ProjectNeeds.ResolveAsync(db, needs, settled, log);
        await RecalculateProgressAsync(task.ProjectId, ct);
        if (hookOldStage is not null) await ProjectTaskHooks.AfterStatusChangeAsync(db, notificationGateway, task, hookOldStage, hookOldOption, actorId, ct);

        return new TaskResultDto(true, (await MapToTaskDtoAsync(taskId, ct))! with { NextRecurringTaskId = nextRecurringId }, null);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Assignees
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<MemberResultDto> AssignUserAsync(Guid actorId, Guid taskId, Guid userId, string? role, CancellationToken ct)
    {
        var task = await db.ProjectTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return new MemberResultDto(false, "task_not_found");

        var isMember = await CanMutateTasksAsync(actorId, task.ProjectId, ct);
        if (!isMember) return new MemberResultDto(false, "forbidden");

        if (!await db.ProjectMembers.AnyAsync(m => m.ProjectId == task.ProjectId && m.UserId == userId
            && (m.Role == "owner" || m.Role == "manager" || m.Role == "member") && m.User.IsActive, ct))
            return new MemberResultDto(false, "invalid_assignee");

        var already = await db.ProjectTaskAssignees.AnyAsync(a => a.TaskId == taskId && a.UserId == userId, ct);
        if (already) return new MemberResultDto(true, null);

        var assignedAt = DateTime.UtcNow;
        db.ProjectTaskAssignees.Add(new ProjectTaskAssignee
        {
            TaskId = taskId,
            UserId = userId,
            Role = role?.Trim(),
            AssignedAt = assignedAt
        });
        db.ProjectTaskActivities.Add(new ProjectTaskActivity
        {
            Id = Guid.NewGuid(), TaskId = taskId, ActorId = actorId,
            Action = "assignee_added", NewValue = (await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Name).FirstOrDefaultAsync(ct)) ?? userId.ToString(),
            CreatedAt = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);

        if (notificationGateway != null && userId != actorId)
        {
            try
            {
                var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == task.ProjectId, ct);
                var projectName = project?.Name ?? "Project";

                await notificationGateway.PublishInternalAsync(
                    clientSlug: "projects",
                    eventType: "project.task_assigned",
                    title: $"Task Assignment: {task.Title}",
                    message: $"You have been assigned to task \"{task.Title}\" in {projectName}.",
                    target: new NotificationTarget(UserId: userId),
                    actorUserId: actorId,
                    idempotencyKey: ProjectNotifications.AssignKey(task.Id, userId, assignedAt),
                    priority: "normal",
                    targetUrl: $"/projects/{task.ProjectId}?task={task.Id}",
                    ct: ct);
                await ProjectNotifications.RecheckAsync(db, task.ProjectId, userId, ct);
            }
            catch
            {
                // Non-blocking notification delivery
            }
        }

        return new MemberResultDto(true, null);
    }

    public async Task<MemberResultDto> UnassignUserAsync(Guid actorId, Guid taskId, Guid userId, CancellationToken ct)
    {
        var task = await db.ProjectTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return new MemberResultDto(false, "task_not_found");

        var isMember = await CanMutateTasksAsync(actorId, task.ProjectId, ct);
        if (!isMember) return new MemberResultDto(false, "forbidden");

        var link = await db.ProjectTaskAssignees.FirstOrDefaultAsync(a => a.TaskId == taskId && a.UserId == userId, ct);
        if (link is null) return new MemberResultDto(true, null);

        db.ProjectTaskAssignees.Remove(link);
        db.ProjectTaskActivities.Add(new ProjectTaskActivity
        {
            Id = Guid.NewGuid(), TaskId = taskId, ActorId = actorId,
            Action = "assignee_removed", OldValue = (await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Name).FirstOrDefaultAsync(ct)) ?? userId.ToString(),
            CreatedAt = DateTime.UtcNow
        });
        var settled = ProjectNeeds.Before(db);
        await db.SaveChangesAsync(ct);
        await ProjectNeeds.ResolveAsync(db, needs, settled, log);
        return new MemberResultDto(true, null);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Kanban + List + Timeline
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<KanbanBoardDto?> GetKanbanAsync(Guid projectId, Guid userId, CancellationToken ct, Guid? groupId = null)
    {
        if (!await CanViewAsync(projectId, userId, ct)) return null;

        var all = await db.ProjectTasks
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId && t.ParentTaskId == null && (!groupId.HasValue || t.GroupId == groupId.Value))
            .Include(t => t.CreatedBy)
            .Include(t => t.Assignees).ThenInclude(a => a.User)
            .Include(t => t.Subtasks)
            .OrderBy(t => t.SortOrder).ThenBy(t => t.CreatedAt)
            .ToListAsync(ct);

        // Penanda diskusi per papan (3 query untuk semua kartu).
        var boardTaskIds = all.Select(t => t.Id).ToList();
        var boardCommentCounts = await db.ProjectTaskComments.Where(c => boardTaskIds.Contains(c.TaskId) && !c.IsDeleted)
            .GroupBy(c => c.TaskId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var boardAttachmentCounts = await db.ProjectTaskAttachments.Where(a => boardTaskIds.Contains(a.TaskId) && !a.IsDeleted)
            .GroupBy(a => a.TaskId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var boardReminderTaskIds = (await db.ProjectTaskReminders.Where(r => boardTaskIds.Contains(r.TaskId) && r.SentAt == null)
            .Select(r => r.TaskId).Distinct().ToListAsync(ct)).ToHashSet();

        ProjectTaskDto Map(ProjectTask t)
        {
            var ass = t.Assignees.Select(a => new ProjectTaskAssigneeDto(a.UserId, a.User.Nik, a.User.Name, a.Role, a.AssignedAt)).ToList();
            var subCount = t.Subtasks.Count;
            var subDone = t.Subtasks.Count(s => s.Status == "done");
            return new ProjectTaskDto(t.Id, t.ProjectId, t.ParentTaskId, t.Title, t.Description, t.Status, t.Priority,
                t.StartDate, t.DueDate, t.EstimatedHours, t.ActualHours, t.SortOrder,
                t.Dependencies, t.IsRecurring, t.RecurrenceRule, t.IsTemplate,
                t.Tags,
                t.CreatedById, t.CreatedBy?.Name ?? "Unknown", ass, subCount, subDone, t.CreatedAt, t.UpdatedAt,
                boardCommentCounts.GetValueOrDefault(t.Id), boardAttachmentCounts.GetValueOrDefault(t.Id), boardReminderTaskIds.Contains(t.Id), t.GroupId,
                CompletedAt: t.CompletedAt, StatusOptionId: t.StatusOptionId,
                DeadlineDate: t.DeadlineDate, ConstraintType: t.ConstraintType, ConstraintDate: t.ConstraintDate);
        }

        var mapped = await WithDependenciesAsync(all.Select(Map).ToList(), ct);
        return new KanbanBoardDto(
            projectId,
            mapped.Where(t => t.Status == "todo").ToList(),
            mapped.Where(t => t.Status == "doing").ToList(),
            mapped.Where(t => t.Status == "done").ToList(),
            mapped.Where(t => t.Status == "review").ToList()
        );
    }

    public async Task<TaskResultDto> MoveTaskAsync(Guid actorId, Guid taskId, TaskMoveRequest req, CancellationToken ct)
    {
        var task = await db.ProjectTasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return new TaskResultDto(false, null, "task_not_found");

        var isMember = await CanMutateTasksAsync(actorId, task.ProjectId, ct);
        if (!isMember) return new TaskResultDto(false, null, "forbidden");

        var valid = new[] { "todo", "doing", "review", "done" };
        if (req.StatusOptionId is null && !valid.Contains(req.Status)) return new TaskResultDto(false, null, "invalid_status");
        var resolved = await ResolveStatusAsync(task.ProjectId, req.Status, req.StatusOptionId, task, ct);
        if (resolved.Error is not null) return new TaskResultDto(false, null, resolved.Error);
        var newStatus = resolved.Stage;

        // DETAIL MAX: dependency guard — cannot move to "done" unless all listed dependencies are "done"
        if (newStatus == "done" && task.Status != "done"
            && (await UnmetDependenciesAsync([taskId], ct)).Count > 0)
            return new TaskResultDto(false, null, "unmet_dependencies");

        Guid? nextRecurringId = null;
        var moveOldStage = task.Status;
        var moveOldOption = task.StatusOptionId;
        task.StatusOptionId = resolved.OptionId;
        if (newStatus != task.Status)
        {
            var maxSort = await db.ProjectTasks
                .Where(t => t.ProjectId == task.ProjectId && t.Status == newStatus && t.ParentTaskId == task.ParentTaskId)
                .Select(t => (int?)t.SortOrder)
                .MaxAsync(ct) ?? 0;
            // Ticking a checklist item must not reshuffle the checklist: it keeps its place.
            if (req.SortOrder.HasValue || task.ParentTaskId is null) task.SortOrder = req.SortOrder ?? (maxSort + 100);
            if (newStatus == "done") nextRecurringId = await QueueNextRecurrenceAsync(task, actorId, ct);
            SetStatus(task, newStatus, DateTime.UtcNow);
        }
        else if (req.SortOrder.HasValue)
        {
            task.SortOrder = req.SortOrder.Value;
        }

        task.UpdatedAt = DateTime.UtcNow;
        var settled = ProjectNeeds.Before(db);
        await db.SaveChangesAsync(ct);
        await ProjectNeeds.ResolveAsync(db, needs, settled, log);
        await RecalculateProgressAsync(task.ProjectId, ct);

        await ProjectTaskHooks.AfterStatusChangeAsync(db, notificationGateway, task, moveOldStage, moveOldOption, actorId, ct);

        return new TaskResultDto(true, (await MapToTaskDtoAsync(taskId, ct))! with { NextRecurringTaskId = nextRecurringId }, null);
    }

    public async Task<PagedResult<ProjectTaskDto>> GetTaskListAsync(Guid projectId, Guid userId, string? status, int page, int pageSize, CancellationToken ct, Guid? assigneeId = null, bool unassigned = false, Guid? groupId = null)
    {
        if (!await CanViewAsync(projectId, userId, ct)) return new PagedResult<ProjectTaskDto>([], 0, page, pageSize);

        var q = db.ProjectTasks.AsNoTracking().Where(t => t.ProjectId == projectId);
        if (groupId.HasValue) q = q.Where(t => t.GroupId == groupId.Value);
        if (!string.IsNullOrWhiteSpace(status))
            q = q.Where(t => t.Status == status);
        if (unassigned)
            q = q.Where(t => !t.Assignees.Any());
        else if (assigneeId.HasValue)
            q = q.Where(t => t.Assignees.Any(a => a.UserId == assigneeId.Value));

        var total = await q.CountAsync(ct);

        var tasks = await q
            .OrderByDescending(t => t.UpdatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Include(t => t.CreatedBy)
            .Include(t => t.Assignees).ThenInclude(a => a.User)
            .Include(t => t.Subtasks)
            .ToListAsync(ct);

        var dtos = tasks.Select(t =>
        {
            var ass = t.Assignees.Select(a => new ProjectTaskAssigneeDto(a.UserId, a.User.Nik, a.User.Name, a.Role, a.AssignedAt)).ToList();
            var subCount = t.Subtasks.Count;
            var subDone = t.Subtasks.Count(s => s.Status == "done");
            return new ProjectTaskDto(t.Id, t.ProjectId, t.ParentTaskId, t.Title, t.Description, t.Status, t.Priority,
                t.StartDate, t.DueDate, t.EstimatedHours, t.ActualHours, t.SortOrder,
                t.Dependencies, t.IsRecurring, t.RecurrenceRule, t.IsTemplate,
                t.Tags,
                t.CreatedById, t.CreatedBy?.Name ?? "Unknown", ass, subCount, subDone, t.CreatedAt, t.UpdatedAt,
                GroupId: t.GroupId, CompletedAt: t.CompletedAt, StatusOptionId: t.StatusOptionId,
                DeadlineDate: t.DeadlineDate, ConstraintType: t.ConstraintType, ConstraintDate: t.ConstraintDate);
        }).ToList();

        return new PagedResult<ProjectTaskDto>(await WithDependenciesAsync(dtos, ct), total, page, pageSize);
    }

    public async Task<ProjectTimelineDto?> GetTimelineAsync(Guid projectId, Guid userId, CancellationToken ct, Guid? groupId = null)
    {
        if (!await CanViewAsync(projectId, userId, ct)) return null;

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is null) return null;

        var tasks = await db.ProjectTasks
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId && (!groupId.HasValue || t.GroupId == groupId.Value))
            .Include(t => t.Assignees)
            .Include(t => t.Subtasks)
            .OrderBy(t => t.StartDate).ThenBy(t => t.DueDate).ThenBy(t => t.SortOrder)
            .ToListAsync(ct);

        var timelineRefs = await DependencyRefsAsync(tasks.Select(t => t.Id).ToList(), ct);
        var dtos = tasks.Select(t =>
        {
            var deps = timelineRefs.GetValueOrDefault(t.Id) ?? [];
            return new TimelineTaskDto(
                t.Id, t.Title, t.ParentTaskId, t.Status, t.Priority,
                t.StartDate, t.DueDate, t.EstimatedHours, t.ActualHours,
                t.Assignees.Select(a => a.UserId).ToList(),
                t.Subtasks.Count, t.Subtasks.Count(s => s.Status == "done"),
                t.Tags, t.GroupId,
                deps.Select(d => d.Id).ToList(), t.Status != "done" && deps.Any(d => d.Status != "done"));
        }).ToList();

        return new ProjectTimelineDto(project.Id, project.Name, project.StartDate, project.Deadline, dtos);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // DETAIL MAX: Workload, Export, Recurring Preview, Dependency Validation
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<ProjectWorkloadDto?> GetProjectWorkloadAsync(Guid projectId, Guid userId, CancellationToken ct, DateTime? localToday = null, Guid? groupId = null)
    {
        if (!await CanViewAsync(projectId, userId, ct)) return null;

        var cutoff = (localToday ?? DateTime.Today).Date;
        var members = await db.ProjectMembers.AsNoTracking()
            .Where(m => m.ProjectId == projectId)
            .Select(m => new { m.UserId, m.User.Name, m.User.Position, m.User.Nik })
            .ToListAsync(ct);
        var tasks = await db.ProjectTasks
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId && (!groupId.HasValue || t.GroupId == groupId.Value))
            .Include(t => t.Assignees)
            .ToListAsync(ct);

        int todo = tasks.Count(t => t.Status == "todo");
        int doing = tasks.Count(t => t.Status == "doing");
        int review = tasks.Count(t => t.Status == "review");
        int done = tasks.Count(t => t.Status == "done");

        decimal totalEst = tasks.Sum(t => t.EstimatedHours ?? 0);
        decimal todoEst = tasks.Where(t => t.Status == "todo").Sum(t => t.EstimatedHours ?? 0);
        decimal doingEst = tasks.Where(t => t.Status == "doing").Sum(t => t.EstimatedHours ?? 0);
        decimal reviewEst = tasks.Where(t => t.Status == "review").Sum(t => t.EstimatedHours ?? 0);
        decimal doneEst = tasks.Where(t => t.Status == "done").Sum(t => t.EstimatedHours ?? 0);

        AssigneeWorkloadDto Summarize(Guid id, string name, string? position, IEnumerable<ProjectTask> assigned, bool isUnassigned = false, string? nik = null)
        {
            var rows = assigned.ToList();
            return new AssigneeWorkloadDto(id, name, rows.Count, rows.Sum(t => t.EstimatedHours ?? 0),
                position, rows.Count(t => t.Status == "todo"), rows.Count(t => t.Status == "doing"),
                rows.Count(t => t.Status == "review"), rows.Count(t => t.Status == "done"),
                rows.Count(t => t.Status != "done" && t.DueDate.HasValue && t.DueDate.Value.Date < cutoff), isUnassigned, nik);
        }

        var byAssignee = members.Select(m => Summarize(m.UserId, m.Name, null,
                tasks.Where(t => t.Assignees.Any(a => a.UserId == m.UserId)), nik: m.Nik))
            .OrderByDescending(x => x.EstimatedHours).ThenBy(x => x.Name).ToList();
        var unassigned = tasks.Where(t => !t.Assignees.Any()).ToList();
        if (unassigned.Count > 0)
            byAssignee.Add(Summarize(Guid.Empty, "Unassigned", null, unassigned, true));

        return new ProjectWorkloadDto(
            tasks.Count, todo, doing, done,
            totalEst, todoEst, doingEst, doneEst,
            byAssignee, review, reviewEst);
    }

    public async Task<ProjectExportDto?> GetProjectExportDataAsync(Guid projectId, Guid userId, CancellationToken ct)
    {
        var projectDto = await GetProjectAsync(projectId, userId, ct);
        if (projectDto is null) return null;

        var tasks = await GetTasksAsync(projectId, null, ct); // top-level; callers can also request full tree via other calls
        // For export, also gather all tasks (flat) to avoid missing subtasks
        var allTasks = await db.ProjectTasks
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId)
            .Include(t => t.CreatedBy)
            .Include(t => t.Assignees).ThenInclude(a => a.User)
            .Include(t => t.Subtasks)
            .OrderBy(t => t.SortOrder)
            .ToListAsync(ct);

        var taskDtos = allTasks.Select(t =>
        {
            var ass = t.Assignees.Select(a => new ProjectTaskAssigneeDto(a.UserId, a.User.Nik, a.User.Name, a.Role, a.AssignedAt)).ToList();
            var subCount = t.Subtasks.Count;
            var subDone = t.Subtasks.Count(s => s.Status == "done");
            return new ProjectTaskDto(
                t.Id, t.ProjectId, t.ParentTaskId, t.Title, t.Description, t.Status, t.Priority,
                t.StartDate, t.DueDate, t.EstimatedHours, t.ActualHours, t.SortOrder,
                t.Dependencies, t.IsRecurring, t.RecurrenceRule, t.IsTemplate,
                t.Tags,
                t.CreatedById, t.CreatedBy?.Name ?? "Unknown",
                ass, subCount, subDone, t.CreatedAt, t.UpdatedAt, GroupId: t.GroupId, CompletedAt: t.CompletedAt, StatusOptionId: t.StatusOptionId,
                DeadlineDate: t.DeadlineDate, ConstraintType: t.ConstraintType, ConstraintDate: t.ConstraintDate);
        }).ToList();
        taskDtos = await WithDependenciesAsync(taskDtos, ct);

        var members = await GetMembersAsync(projectId, ct);

        return new ProjectExportDto(projectDto, taskDtos, members);
    }

    public async Task<RecurringPreviewDto?> GetRecurringPreviewAsync(Guid taskId, Guid userId, int count, CancellationToken ct)
    {
        var task = await db.ProjectTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return null;

        var isMember = await db.ProjectMembers.AnyAsync(m => m.ProjectId == task.ProjectId && m.UserId == userId, ct);
        if (!isMember) return null;

        if (!task.IsRecurring || string.IsNullOrWhiteSpace(task.RecurrenceRule))
        {
            // Fallback: if not configured, preview based on DueDate (weekly x count as a stub)
            if (task.DueDate is null)
                return new RecurringPreviewDto(task.Id, task.Title, null, []);

            var upcoming = new List<DateTime>();
            var baseDue = task.DueDate.Value.Date;
            for (int i = 1; i <= Math.Max(1, Math.Min(count, 52)); i++)
            {
                upcoming.Add(baseDue.AddDays(7 * i));
            }
            return new RecurringPreviewDto(task.Id, task.Title, baseDue, upcoming);
        }

        var baseDate = task.DueDate?.Date ?? task.StartDate?.Date ?? DateTime.UtcNow.Date;
        if (TaskRecurrence.Parse(task.RecurrenceRule) is { } parsedRule)
            return new RecurringPreviewDto(task.Id, task.Title, task.DueDate, parsedRule.Upcoming(baseDate, Math.Max(1, Math.Min(count, 104))));
        var rule = task.RecurrenceRule!.Trim().ToUpperInvariant();

        var upcomingDates = new List<DateTime>();
        int n = Math.Max(1, Math.Min(count, 104));

        if (rule.Contains("WEEKLY"))
        {
            int interval = 1;
            var m = System.Text.RegularExpressions.Regex.Match(rule, @"INTERVAL=(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var iv)) interval = Math.Max(1, iv);
            for (int i = 1; i <= n; i++)
                upcomingDates.Add(baseDate.AddDays(7 * interval * i));
        }
        else if (rule.Contains("MONTHLY"))
        {
            int interval = 1;
            var m = System.Text.RegularExpressions.Regex.Match(rule, @"INTERVAL=(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var iv)) interval = Math.Max(1, iv);
            for (int i = 1; i <= n; i++)
                upcomingDates.Add(baseDate.AddMonths(interval * i));
        }
        else if (rule.Contains("DAILY"))
        {
            int interval = 1;
            var m = System.Text.RegularExpressions.Regex.Match(rule, @"INTERVAL=(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var iv)) interval = Math.Max(1, iv);
            for (int i = 1; i <= n; i++)
                upcomingDates.Add(baseDate.AddDays(interval * i));
        }
        else
        {
            // Unknown rule -> weekly fallback
            for (int i = 1; i <= n; i++)
                upcomingDates.Add(baseDate.AddDays(7 * i));
        }

        return new RecurringPreviewDto(task.Id, task.Title, task.DueDate, upcomingDates);
    }

    public async Task<IReadOnlyList<RecurringInstanceDto>?> GetRecurringInstancesPreviewAsync(Guid taskId, Guid userId, int count, CancellationToken ct)
    {
        var task = await db.ProjectTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return null;

        var isMember = await db.ProjectMembers.AnyAsync(m => m.ProjectId == task.ProjectId && m.UserId == userId, ct);
        if (!isMember) return null;

        var dates = GenerateUpcomingDates(
            baseDate: task.DueDate?.Date ?? task.StartDate?.Date ?? DateTime.UtcNow.Date,
            rule: task.IsRecurring ? task.RecurrenceRule : null,
            count: Math.Max(1, Math.Min(count, 104)));

        if (dates.Count == 0 && task.DueDate is null)
        {
            // no usable base -> empty
            return [];
        }

        // If not recurring and no rule, still generate from DueDate (weekly fallback)
        if (!task.IsRecurring && string.IsNullOrWhiteSpace(task.RecurrenceRule) && task.DueDate is not null && dates.Count == 0)
        {
            var baseDue = task.DueDate.Value.Date;
            for (int i = 1; i <= Math.Max(1, Math.Min(count, 52)); i++)
                dates.Add(baseDue.AddDays(7 * i));
        }

        var instances = dates.Select(d => new RecurringInstanceDto(
            TemplateTaskId: task.Id,
            Title: task.Title,
            Description: task.Description,
            Priority: task.Priority,
            EstimatedHours: task.EstimatedHours,
            DueDate: d,
            Tags: task.Tags,
            Status: "todo"
        )).ToList();

        return instances;
    }

    // Shared generator for recurring previews/instances
    private static List<DateTime> GenerateUpcomingDates(DateTime baseDate, string? rule, int count)
    {
        var list = new List<DateTime>();
        if (string.IsNullOrWhiteSpace(rule))
            return list;

        var r = rule.Trim().ToUpperInvariant();
        int n = Math.Max(1, Math.Min(count, 104));

        if (r.Contains("WEEKLY"))
        {
            int interval = 1;
            var m = System.Text.RegularExpressions.Regex.Match(r, @"INTERVAL=(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var iv)) interval = Math.Max(1, iv);
            for (int i = 1; i <= n; i++)
                list.Add(baseDate.AddDays(7 * interval * i));
        }
        else if (r.Contains("MONTHLY"))
        {
            int interval = 1;
            var m = System.Text.RegularExpressions.Regex.Match(r, @"INTERVAL=(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var iv)) interval = Math.Max(1, iv);
            for (int i = 1; i <= n; i++)
                list.Add(baseDate.AddMonths(interval * i));
        }
        else if (r.Contains("DAILY"))
        {
            int interval = 1;
            var m = System.Text.RegularExpressions.Regex.Match(r, @"INTERVAL=(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var iv)) interval = Math.Max(1, iv);
            for (int i = 1; i <= n; i++)
                list.Add(baseDate.AddDays(interval * i));
        }
        else
        {
            for (int i = 1; i <= n; i++)
                list.Add(baseDate.AddDays(7 * i));
        }

        return list;
    }

    public async Task<(bool CanComplete, IReadOnlyList<Guid> UnmetDependencyIds)> ValidateTaskDependenciesAsync(Guid taskId, Guid userId, CancellationToken ct)
    {
        var task = await db.ProjectTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return (false, []);

        var isMember = await db.ProjectMembers.AnyAsync(m => m.ProjectId == task.ProjectId && m.UserId == userId, ct);
        if (!isMember) return (false, []);

        var unmet = (await UnmetDependenciesAsync([taskId], ct)).GetValueOrDefault(taskId) ?? [];
        return (unmet.Count == 0, unmet);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Progress
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<int> RecalculateProgressAsync(Guid projectId, CancellationToken ct)
    {
        // Top-level tasks only. Counted in SQL: this runs on every move and save, so no task is loaded.
        var count = await db.ProjectTasks
            .Where(t => t.ProjectId == projectId && t.ParentTaskId == null)
            .GroupBy(t => t.ProjectId)
            .Select(g => new { Total = g.Count(), Done = g.Count(t => t.Status == "done") })
            .FirstOrDefaultAsync(ct);
        var progress = count is null ? 0 : Math.Clamp((int)Math.Round(count.Done * 100.0 / count.Total), 0, 100);

        // UpdatedAt moves with it: the project list is ordered by that.
        var now = DateTime.UtcNow;
        var found = await db.Projects.Where(p => p.Id == projectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Progress, progress).SetProperty(p => p.UpdatedAt, now), ct);
        return found == 0 ? 0 : progress;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Mapping
    // ──────────────────────────────────────────────────────────────────────────

    private async Task<ProjectDto?> MapToProjectDtoAsync(Guid projectId, CancellationToken ct)
    {
        var row = await db.Projects
            .AsNoTracking()
            .Where(x => x.Id == projectId)
            .Select(x => new
            {
                Project = x,
                OwnerName = x.Owner.Name,
                OwnerNik = x.Owner.Nik,
                Members = x.Members.Count,
                Tasks = x.Tasks.Count,
                Todo = x.Tasks.Count(t => t.Status == "todo"),
                Doing = x.Tasks.Count(t => t.Status == "doing"),
                Review = x.Tasks.Count(t => t.Status == "review"),
                Done = x.Tasks.Count(t => t.Status == "done"),
            })
            .FirstOrDefaultAsync(ct);
        if (row is null) return null;
        var p = row.Project;

        return new ProjectDto(
            p.Id, p.Name, p.Description, p.Year, p.OwnerId,
            row.OwnerName ?? "Unknown", row.OwnerNik ?? "Unknown",
            p.StartDate, p.Deadline, p.Status, p.Progress, p.Risk, p.Obstacle, p.IsActive,
            row.Members, row.Tasks, row.Todo, row.Doing, row.Review, row.Done,
            p.CreatedAt, p.UpdatedAt, p.Color, p.Health, ParseTabs(p.TabsJson), p.Goal);
    }

    /// The only way a task's status changes: CompletedAt follows the "done" lane (set on entering,
    /// kept while staying, cleared on leaving) so reports read a real completion date.
    internal static void SetStatus(ProjectTask task, string status, DateTime now)
    {
        if (status == "done") { if (task.Status != "done" || task.CompletedAt is null) task.CompletedAt = now; }
        else task.CompletedAt = null;
        task.Status = status;
    }

    private static IReadOnlyList<string>? ParseTabs(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// Turns a requested status into (stage, custom option). An option id wins and must belong to the
    /// project; a bare stage keeps the task's current option when it already has that stage, otherwise
    /// takes the first option of the stage (null when the project has no option rows yet).
    private async Task<(string Stage, Guid? OptionId, string? Error)> ResolveStatusAsync(
        Guid projectId, string? stage, Guid? optionId, ProjectTask? task, CancellationToken ct)
    {
        if (optionId is { } id)
        {
            var option = await db.ProjectStatusOptions.AsNoTracking()
                .Where(o => o.Id == id && o.ProjectId == projectId).Select(o => new { o.Id, o.Stage }).FirstOrDefaultAsync(ct);
            return option is null ? ("", null, "invalid_status_option") : (option.Stage, option.Id, null);
        }
        var target = stage!.Trim();
        if (task is not null && task.Status == target && task.StatusOptionId is { } current
            && await db.ProjectStatusOptions.AnyAsync(o => o.Id == current && o.ProjectId == projectId && o.Stage == target, ct))
            return (target, current, null);
        var first = await db.ProjectStatusOptions.AsNoTracking()
            .Where(o => o.ProjectId == projectId && o.Stage == target)
            .OrderBy(o => o.SortOrder).ThenBy(o => o.CreatedAt).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct);
        return (target, first, null);
    }

    private async Task<ProjectTaskDto?> MapToTaskDtoAsync(Guid taskId, CancellationToken ct)
    {
        var t = await db.ProjectTasks
            .AsNoTracking()
            .Include(x => x.CreatedBy)
            .Include(x => x.Assignees).ThenInclude(a => a.User)
            .Include(x => x.Subtasks)
            .FirstOrDefaultAsync(x => x.Id == taskId, ct);
        if (t is null) return null;

        var ass = t.Assignees.Select(a => new ProjectTaskAssigneeDto(a.UserId, a.User.Nik, a.User.Name, a.Role, a.AssignedAt)).ToList();
        var subCount = t.Subtasks.Count;
        var subDone = t.Subtasks.Count(s => s.Status == "done");

        // Fase 2 — Diskusi Tugas: penanda jumlah komentar, lampiran, pengingat aktif.
        var marks = await db.ProjectTasks.Where(x => x.Id == taskId).Select(x => new
        {
            Comments = db.ProjectTaskComments.Count(c => c.TaskId == x.Id && !c.IsDeleted),
            Attachments = db.ProjectTaskAttachments.Count(a => a.TaskId == x.Id && !a.IsDeleted),
            Reminder = db.ProjectTaskReminders.Any(r => r.TaskId == x.Id && r.SentAt == null),
        }).FirstAsync(ct);

        var deps = (await DependencyRefsAsync([taskId], ct)).GetValueOrDefault(taskId) ?? [];

        return new ProjectTaskDto(
            t.Id, t.ProjectId, t.ParentTaskId, t.Title, t.Description, t.Status, t.Priority,
            t.StartDate, t.DueDate, t.EstimatedHours, t.ActualHours, t.SortOrder,
            t.Dependencies, t.IsRecurring, t.RecurrenceRule, t.IsTemplate,
            t.Tags,
            t.CreatedById, t.CreatedBy?.Name ?? "Unknown",
            ass, subCount, subDone, t.CreatedAt, t.UpdatedAt,
            marks.Comments, marks.Attachments, marks.Reminder, t.GroupId,
            deps, t.Status != "done" && deps.Any(d => d.Status != "done"), CompletedAt: t.CompletedAt, StatusOptionId: t.StatusOptionId,
                DeadlineDate: t.DeadlineDate, ConstraintType: t.ConstraintType, ConstraintDate: t.ConstraintDate);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // ipop-21 PERFECTION: Chat room per project (interconnect)
    // ──────────────────────────────────────────────────────────────────────────

    /// Adds the ChatRoom + ProjectRoom + initial members in the same transaction as project creation.
    private void CreateProjectRoom(Project project, Guid actorId, Guid ownerId, DateTime now)
    {
        var room = new ChatRoom
        {
            Id = Guid.NewGuid(),
            Type = "group",
            Name = NotificationText.Cut(project.Name, ProjectRoom.NameMax),
            Description = $"Project room: {project.Name}",
            IsActive = true,
            CreatedAt = now,
            LastMessageAt = now
        };

        db.ChatRooms.Add(room);
        db.ProjectRooms.Add(new ProjectRoom
        {
            ProjectId = project.Id,
            RoomId = room.Id,
            CreatedAt = now
        });

        // Creator is owner of the chat room; project owner joins as admin when different
        db.ChatRoomMembers.Add(new ChatRoomMember
        {
            Id = Guid.NewGuid(), RoomId = room.Id, UserId = actorId, Role = "owner", JoinedAt = now
        });
        if (ownerId != actorId)
        {
            db.ChatRoomMembers.Add(new ChatRoomMember
            {
                Id = Guid.NewGuid(), RoomId = room.Id, UserId = ownerId, Role = "admin", JoinedAt = now
            });
        }
    }

    /// Syncs a newly added project member into the linked chat room (no-op if room missing).
    private async Task SyncProjectMemberToRoomAsync(Guid projectId, Guid userId, string projectRole, CancellationToken ct)
    {
        var pr = await db.ProjectRooms.FirstOrDefaultAsync(r => r.ProjectId == projectId, ct);
        if (pr is null) return;

        var exists = await db.ChatRoomMembers.AnyAsync(m => m.RoomId == pr.RoomId && m.UserId == userId && m.LeftAt == null, ct);
        if (exists) return;

        var chatRole = projectRole switch
        {
            "owner" => "admin",
            "manager" => "admin",
            _ => "member"
        };

        db.ChatRoomMembers.Add(new ChatRoomMember
        {
            Id = Guid.NewGuid(), RoomId = pr.RoomId, UserId = userId, Role = chatRole, JoinedAt = DateTime.UtcNow
        });
        await IPop.Infrastructure.Meetings.GroupEventAccess.StageBackAsync(db, pr.RoomId, userId, ct);
        await db.SaveChangesAsync(ct);
    }

    /// Removes a member from the linked chat room (soft-leave, no-op if room missing).
    /// Returns the project's room, if it has one.
    private async Task<Guid?> RemoveMemberFromProjectRoomAsync(Guid projectId, Guid userId, CancellationToken ct)
    {
        var pr = await db.ProjectRooms.FirstOrDefaultAsync(r => r.ProjectId == projectId, ct);
        if (pr is null) return null;

        await ChatNotificationCleanup.StageRoomLeftAsync(db, pr.RoomId, userId, ct);
        await IPop.Infrastructure.Meetings.GroupEventAccess.StageLeftAsync(db, pr.RoomId, userId, ct);
        var link = await db.ChatRoomMembers
            .FirstOrDefaultAsync(m => m.RoomId == pr.RoomId && m.UserId == userId && m.LeftAt == null, ct);
        if (link is not null) link.LeftAt = DateTime.UtcNow;
        return pr.RoomId;
    }

    public async Task<ProjectChatRoomDto?> GetProjectChatRoomAsync(Guid projectId, Guid userId, CancellationToken ct)
    {
        var isMember = await db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == userId, ct);
        if (!isMember) return null;

        // Backward compat: pre-existing projects (created before ipop-21) have no linked room.
        // Lazily create one on first access so every project gains its interconnect room.
        var pr = await db.ProjectRooms.AsNoTracking().FirstOrDefaultAsync(r => r.ProjectId == projectId, ct);
        if (pr is null)
        {
            pr = await EnsureProjectRoomAsync(projectId, ct);
            if (pr is null) return null;
        }

        var room = await db.ChatRooms.AsNoTracking().FirstOrDefaultAsync(r => r.Id == pr.RoomId, ct);
        if (room is null) return null;

        var memberCount = await db.ChatRoomMembers.CountAsync(m => m.RoomId == room.Id && m.LeftAt == null, ct);

        return new ProjectChatRoomDto(room.Id, room.Name ?? room.Id.ToString(), memberCount, room.IsActive);
    }

    /// Creates the linked chat room for a project if missing (idempotent), seeding all current members.
    private async Task<ProjectRoom?> EnsureProjectRoomAsync(Guid projectId, CancellationToken ct)
    {
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.IsActive, ct);
        if (project is null) return null;

        var members = await db.ProjectMembers.Where(m => m.ProjectId == projectId).ToListAsync(ct);
        if (members.Count == 0) return null;

        var now = DateTime.UtcNow;
        var room = new ChatRoom
        {
            Id = Guid.NewGuid(),
            Type = "group",
            Name = NotificationText.Cut(project.Name, ProjectRoom.NameMax),
            Description = $"Project room: {project.Name}",
            IsActive = true,
            CreatedAt = now,
            LastMessageAt = now
        };
        db.ChatRooms.Add(room);

        var link = new ProjectRoom { ProjectId = projectId, RoomId = room.Id, CreatedAt = now };
        db.ProjectRooms.Add(link);

        foreach (var m in members)
        {
            var chatRole = m.Role switch
            {
                "owner" => "admin",
                "manager" => "admin",
                _ => "member"
            };
            db.ChatRoomMembers.Add(new ChatRoomMember
            {
                Id = Guid.NewGuid(), RoomId = room.Id, UserId = m.UserId, Role = chatRole, JoinedAt = now
            });
        }

        await db.SaveChangesAsync(ct);
        return link;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // ipop-21 PERFECTION: Gantt date-mapping + critical path
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<ProjectGanttDto?> GetGanttAsync(Guid projectId, Guid userId, CancellationToken ct, Guid? groupId = null)
    {
        if (!await CanViewAsync(projectId, userId, ct)) return null;

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is null) return null;

        var tasks = await db.ProjectTasks
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId && (!groupId.HasValue || t.GroupId == groupId.Value))
            .Include(t => t.Assignees)
            .Include(t => t.Subtasks)
            .ToListAsync(ct);

        if (tasks.Count == 0)
        {
            return new ProjectGanttDto(project.Id, project.Name, project.StartDate, project.Deadline,
                0, [], []);
        }

        // Chart window = min start .. max end across project and dated tasks
        var starts = tasks.Where(t => t.StartDate.HasValue).Select(t => t.StartDate!.Value).ToList();
        var ends = tasks.Where(t => t.DueDate.HasValue).Select(t => t.DueDate!.Value).ToList();
        if (project.StartDate.HasValue) starts.Add(project.StartDate.Value);
        if (project.Deadline.HasValue) ends.Add(project.Deadline.Value);

        if (starts.Count == 0 || ends.Count == 0)
        {
            // No dates anywhere: return empty chart window with the tasks but no positions
            var undated = tasks.Select(t => new GanttTaskDto(
                t.Id, t.Title, t.ParentTaskId, t.Status, t.Priority,
                t.StartDate, t.DueDate, t.EstimatedHours, t.ActualHours,
                t.Assignees.Select(a => a.UserId).ToList(),
                t.Subtasks.Count, t.Subtasks.Count(s => s.Status == "done"), t.Tags,
                null, null, false, [])).ToList();
            return new ProjectGanttDto(project.Id, project.Name, null, null, 0, undated, []);
        }

        var windowStart = starts.Min().Date;
        var windowEnd = ends.Max().Date;
        var totalDays = Math.Max(1, (int)(windowEnd - windowStart).TotalDays + 1);

        // Day-index positions for dated tasks
        var dayIndexes = new Dictionary<Guid, (int Start, int Duration)>();
        foreach (var t in tasks.Where(t => t.StartDate.HasValue && t.DueDate.HasValue))
        {
            var s = Math.Max(0, (int)(t.StartDate!.Value.Date - windowStart).TotalDays);
            var e = Math.Max(s, (int)(t.DueDate!.Value.Date - windowStart).TotalDays);
            dayIndexes[t.Id] = (s, e - s + 1);
        }

        // Critical path: forward + backward pass over link types/lag in working days (weekends/holidays skipped
        // via GanttScheduler; the v1 chart keeps calendar-day positions).
        var ganttEdges = await ProjectDependencyEdgesAsync(projectId, ct);
        var critical = ComputeCriticalPath(tasks, ganttEdges, await LoadScheduleInputsAsync(projectId, ct));

        var ganttTasks = tasks.Select(t =>
        {
            var hasPos = dayIndexes.TryGetValue(t.Id, out var pos);
            return new GanttTaskDto(
                t.Id, t.Title, t.ParentTaskId, t.Status, t.Priority,
                t.StartDate, t.DueDate, t.EstimatedHours, t.ActualHours,
                t.Assignees.Select(a => a.UserId).ToList(),
                t.Subtasks.Count, t.Subtasks.Count(s => s.Status == "done"), t.Tags,
                hasPos ? pos.Start : (int?)null,
                hasPos ? pos.Duration : (int?)null,
                critical.Contains(t.Id),
                ganttEdges.GetValueOrDefault(t.Id) ?? []);
        }).ToList();

        return new ProjectGanttDto(project.Id, project.Name, windowStart, windowEnd, totalDays, ganttTasks, critical);
    }

    /// Zero-slack task ids ordered by start, from GanttScheduler. Undated tasks and tasks outside the
    /// (group-filtered) set are ignored.
    private static IReadOnlyList<Guid> ComputeCriticalPath(
        IReadOnlyList<ProjectTask> tasks, IReadOnlyDictionary<Guid, List<Guid>> dependsOn, ScheduleInputs inputs)
    {
        var ids = tasks.Select(t => t.Id).ToHashSet();
        var links = inputs.Links.Where(l => ids.Contains(l.PredecessorId) && ids.Contains(l.SuccessorId)).ToList();
        var analysis = GanttScheduler.Analyze(tasks.Select(ToSched), links, inputs.Holidays, skipWeekends: false);
        return analysis.CriticalPath;
    }

    internal static SchedTask ToSched(ProjectTask t) =>
        new(t.Id, t.StartDate, t.DueDate, t.ConstraintType, t.ConstraintDate, t.Status == "done");

    internal sealed record ScheduleInputs(IReadOnlyList<SchedLink> Links, IReadOnlyList<DateTime> Holidays);

    internal async Task<ScheduleInputs> LoadScheduleInputsAsync(Guid projectId, CancellationToken ct)
    {
        var links = await db.ProjectTaskDependencies.AsNoTracking()
            .Where(d => d.Task.ProjectId == projectId)
            .Select(d => new { d.TaskId, d.DependsOnTaskId, d.LinkType, d.LagDays }).ToListAsync(ct);
        var holidays = await db.WorkCalendarEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && (e.Kind == "holiday" || e.Kind == "offday"))
            .Select(e => e.Date).ToListAsync(ct);
        return new ScheduleInputs(links.Select(l => new SchedLink(l.DependsOnTaskId, l.TaskId, l.LinkType, l.LagDays)).ToList(), holidays);
    }

    private static IEnumerable<Guid> ParseDependencyIds(string? dependencies)
    {
        if (string.IsNullOrWhiteSpace(dependencies)) yield break;
        foreach (var part in dependencies.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(part, out var g)) yield return g;
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // ipop-21 PERFECTION: WorkCalendar
    // ──────────────────────────────────────────────────────────────────────────

    public async Task<ProjectWorkCalendarDto?> GetWorkCalendarAsync(Guid projectId, Guid userId, DateTime from, DateTime to, CancellationToken ct)
    {
        if (!await CanViewAsync(projectId, userId, ct)) return null;

        from = AsUtcDate(from.Date);
        to = AsUtcDate(to.Date);
        if (to < from) (from, to) = (to, from);
        if ((to - from).TotalDays > 366) to = from.AddDays(366);

        var entries = await db.WorkCalendarEntries
            .AsNoTracking()
            .Where(e => e.ProjectId == projectId && e.Date >= from && e.Date <= to)
            .Include(e => e.CreatedBy)
            .OrderBy(e => e.Date)
            .Select(e => new CalendarEntryDto(
                e.Id, e.Date, e.Kind, e.Title, e.Note,
                e.CreatedById, e.CreatedBy.Name, e.CreatedAt, e.UpdatedAt))
            .ToListAsync(ct);

        // Tasks that fall on each day within the range
        var tasks = await db.ProjectTasks
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId &&
                        ((t.StartDate.HasValue && t.StartDate.Value.Date <= to) ||
                         (t.DueDate.HasValue && t.DueDate.Value.Date >= from)))
            .Include(t => t.Assignees)
            .ToListAsync(ct);

        var dayTasks = new List<CalendarDayTaskDto>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            var onDay = tasks.Where(t =>
                (!t.StartDate.HasValue || t.StartDate.Value.Date <= d) &&
                (!t.DueDate.HasValue || t.DueDate.Value.Date >= d)).ToList();

            if (onDay.Count == 0) continue;
            dayTasks.Add(new CalendarDayTaskDto(
                d, onDay.Count,
                onDay.Count(t => t.Status == "todo"),
                onDay.Count(t => t.Status == "doing"),
                onDay.Count(t => t.Status == "done"),
                onDay.Sum(t => t.EstimatedHours ?? 0),
                onDay.Sum(t => t.ActualHours ?? 0),
                onDay.Select(t => t.Id).ToList(),
                onDay.Count(t => t.Status == "review")));
        }

        return new ProjectWorkCalendarDto(projectId, entries.Count, entries, dayTasks);
    }

    public async Task<MemberResultDto> UpsertCalendarEntryAsync(Guid actorId, Guid projectId, UpsertCalendarEntryRequest req, CancellationToken ct)
    {
        var isOwnerOrManager = await db.ProjectMembers
            .AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId && (m.Role == "owner" || m.Role == "manager"), ct);
        if (!isOwnerOrManager) return new MemberResultDto(false, "forbidden");

        var validKinds = new[] { "workday", "holiday", "offday" };
        if (!validKinds.Contains(req.Kind)) return new MemberResultDto(false, "invalid_kind");

        var date = AsUtcDate(req.Date.Date);
        var now = DateTime.UtcNow;
        var existing = await db.WorkCalendarEntries.FirstOrDefaultAsync(e => e.ProjectId == projectId && e.Date == date, ct);

        if (existing is null)
        {
            db.WorkCalendarEntries.Add(new WorkCalendarEntry
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                Date = date,
                Kind = req.Kind,
                Title = string.IsNullOrWhiteSpace(req.Title) ? null : req.Title.Trim(),
                Note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim(),
                CreatedById = actorId,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        else
        {
            existing.Kind = req.Kind;
            existing.Title = string.IsNullOrWhiteSpace(req.Title) ? null : req.Title.Trim();
            existing.Note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim();
            existing.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return new MemberResultDto(true, null);
    }

    public async Task<MemberResultDto> DeleteCalendarEntryAsync(Guid actorId, Guid projectId, DateTime date, CancellationToken ct)
    {
        var isOwnerOrManager = await db.ProjectMembers
            .AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId && (m.Role == "owner" || m.Role == "manager"), ct);
        if (!isOwnerOrManager) return new MemberResultDto(false, "forbidden");

        var day = AsUtcDate(date.Date);
        var entry = await db.WorkCalendarEntries.FirstOrDefaultAsync(e => e.ProjectId == projectId && e.Date == day, ct);
        if (entry is null) return new MemberResultDto(true, null); // idempotent

        db.WorkCalendarEntries.Remove(entry);
        await db.SaveChangesAsync(ct);
        return new MemberResultDto(true, null);
    }
    private Task<bool> IsAdminAsync(Guid userId, CancellationToken ct) =>
        db.UserRoles.AnyAsync(ur => ur.UserId == userId && ur.Role.Name == "Admin", ct);

    /// Read access: project members, or any admin (decision: admins see all projects).
    private async Task<bool> CanViewAsync(Guid projectId, Guid userId, CancellationToken ct) =>
        await db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == userId, ct)
        || await IsAdminAsync(userId, ct);
}
