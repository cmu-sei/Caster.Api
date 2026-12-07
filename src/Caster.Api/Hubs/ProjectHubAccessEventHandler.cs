// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Data;
using Caster.Api.Domain.Models;
using Crucible.Common.EntityEvents.Events;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Caster.Api.Hubs;

/// <summary>
/// Re-checks the hub subscriptions a change may have taken away, so a user removed from a project, a project
/// group or a user group, or given a lesser role, stops receiving what they may no longer see. Changes that
/// only add permissions need nothing: the next join checks them.
/// </summary>
/// <remarks>
/// A change to who may see a project re-checks the connections holding something of that project, whoever
/// they are: users who hold a group through their identity provider's token have no rows to find them by. A
/// change to a user group's name or a system role, which a token can match by name and which can reach any
/// project or admin page, re-checks every connection; only system administrators can make those.
/// </remarks>
public class ProjectHubAccessEventHandler(ProjectHubAccess access, CasterContext dbContext) :
    INotificationHandler<EntityUpdated<ProjectMembership>>,
    INotificationHandler<EntityDeleted<ProjectMembership>>,
    INotificationHandler<EntityUpdated<ProjectGroupMembership>>,
    INotificationHandler<EntityDeleted<ProjectGroupMembership>>,
    INotificationHandler<EntityUpdated<Project>>,
    INotificationHandler<EntityUpdated<GroupMembership>>,
    INotificationHandler<EntityDeleted<GroupMembership>>,
    INotificationHandler<EntityUpdated<Group>>,
    INotificationHandler<EntityDeleted<Group>>,
    INotificationHandler<EntityUpdated<User>>,
    INotificationHandler<EntityDeleted<User>>,
    INotificationHandler<EntityUpdated<SystemRole>>,
    INotificationHandler<EntityDeleted<SystemRole>>
{
    public Task Handle(EntityUpdated<ProjectMembership> notification, CancellationToken cancellationToken) =>
        Projects([notification.Entity.ProjectId]);

    public Task Handle(EntityDeleted<ProjectMembership> notification, CancellationToken cancellationToken) =>
        Projects([notification.Entity.ProjectId]);

    public Task Handle(EntityUpdated<ProjectGroupMembership> notification, CancellationToken cancellationToken) =>
        ProjectGroup(notification.Entity.ProjectGroupId);

    public Task Handle(EntityDeleted<ProjectGroupMembership> notification, CancellationToken cancellationToken) =>
        ProjectGroup(notification.Entity.ProjectGroupId);

    /// <summary>A project moved out of, or between, project groups loses the old group's members.</summary>
    public Task Handle(EntityUpdated<Project> notification, CancellationToken cancellationToken) =>
        notification.ModifiedProperties.Contains(nameof(Project.ProjectGroupId))
            ? Projects([notification.Entity.Id])
            : Task.CompletedTask;

    public Task Handle(EntityUpdated<GroupMembership> notification, CancellationToken cancellationToken) =>
        Users(notification.Entity.UserId);

    public Task Handle(EntityDeleted<GroupMembership> notification, CancellationToken cancellationToken) =>
        Users(notification.Entity.UserId);

    /// <summary>A token matches a group by name, so a renamed group can lose members who have no rows.</summary>
    public Task Handle(EntityUpdated<Group> notification, CancellationToken cancellationToken) =>
        notification.ModifiedProperties.Contains(nameof(Group.Name)) ? All() : Task.CompletedTask;

    /// <summary>The group's memberships went with it, by cascade, so its members and projects can't be listed any more.</summary>
    public Task Handle(EntityDeleted<Group> notification, CancellationToken cancellationToken) => All();

    public Task Handle(EntityUpdated<User> notification, CancellationToken cancellationToken) =>
        notification.ModifiedProperties.Contains(nameof(User.RoleId))
            ? Users(notification.Entity.Id)
            : Task.CompletedTask;

    public Task Handle(EntityDeleted<User> notification, CancellationToken cancellationToken) =>
        Users(notification.Entity.Id);

    /// <summary>
    /// A role's permissions reach every user holding it, and a token matches a role by name, so a rename
    /// can take the role away from users who hold it that way.
    /// </summary>
    public Task Handle(EntityUpdated<SystemRole> notification, CancellationToken cancellationToken) =>
        notification.ModifiedProperties.Any(x => x is nameof(SystemRole.Permissions) or nameof(SystemRole.AllPermissions) or nameof(SystemRole.Name))
            ? All()
            : Task.CompletedTask;

    public Task Handle(EntityDeleted<SystemRole> notification, CancellationToken cancellationToken) => All();

    /// <summary>
    /// The group's projects as they are now. A group being deleted has already let its projects go; each of
    /// them is re-checked through its own update.
    /// </summary>
    private async Task ProjectGroup(Guid projectGroupId)
    {
        var projectIds = await dbContext.Projects
            .Where(x => x.ProjectGroupId == projectGroupId)
            .Select(x => x.Id)
            .ToListAsync(CancellationToken.None);

        await Projects(projectIds);
    }

    // Projects and All always run, even with no connection open: they note the change, so a connection
    // opened soon after reads fresh permissions rather than ones cached before it.

    private Task Projects(IEnumerable<Guid> projectIds) => access.RevalidateProjectsAsync(projectIds);

    // Always runs too: the change is noted, so permissions read before it aren't cached after it.
    private Task Users(Guid userId) => access.RevalidateUsersAsync([userId]);

    private Task All() => access.RevalidateAllAsync();
}
