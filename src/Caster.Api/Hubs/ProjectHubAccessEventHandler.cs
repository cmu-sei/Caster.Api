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
/// Re-checks the hub subscriptions of the users a change may have taken permissions from, so a user removed
/// from a project, a project group or a user group, or given a lesser role, stops receiving what they may no
/// longer see. Changes that only add permissions need nothing: the next join checks them.
/// </summary>
public class ProjectHubAccessEventHandler(ProjectHubAccess access, ProjectHubConnections connections, CasterContext dbContext) :
    INotificationHandler<EntityUpdated<ProjectMembership>>,
    INotificationHandler<EntityDeleted<ProjectMembership>>,
    INotificationHandler<EntityUpdated<ProjectGroupMembership>>,
    INotificationHandler<EntityDeleted<ProjectGroupMembership>>,
    INotificationHandler<EntityUpdated<GroupMembership>>,
    INotificationHandler<EntityDeleted<GroupMembership>>,
    INotificationHandler<EntityDeleted<Group>>,
    INotificationHandler<EntityUpdated<User>>,
    INotificationHandler<EntityDeleted<User>>,
    INotificationHandler<EntityUpdated<SystemRole>>,
    INotificationHandler<EntityDeleted<SystemRole>>
{
    public Task Handle(EntityUpdated<ProjectMembership> notification, CancellationToken cancellationToken) =>
        Members(notification.Entity.UserId, notification.Entity.GroupId, cancellationToken);

    public Task Handle(EntityDeleted<ProjectMembership> notification, CancellationToken cancellationToken) =>
        Members(notification.Entity.UserId, notification.Entity.GroupId, cancellationToken);

    public Task Handle(EntityUpdated<ProjectGroupMembership> notification, CancellationToken cancellationToken) =>
        Members(notification.Entity.UserId, notification.Entity.GroupId, cancellationToken);

    public Task Handle(EntityDeleted<ProjectGroupMembership> notification, CancellationToken cancellationToken) =>
        Members(notification.Entity.UserId, notification.Entity.GroupId, cancellationToken);

    public Task Handle(EntityUpdated<GroupMembership> notification, CancellationToken cancellationToken) =>
        Users([notification.Entity.UserId], cancellationToken);

    public Task Handle(EntityDeleted<GroupMembership> notification, CancellationToken cancellationToken) =>
        Users([notification.Entity.UserId], cancellationToken);

    /// <summary>The group's memberships went with it, by cascade, so its members can't be listed any more.</summary>
    public Task Handle(EntityDeleted<Group> notification, CancellationToken cancellationToken) =>
        connections.IsEmpty ? Task.CompletedTask : access.RevalidateAllAsync(cancellationToken);

    public Task Handle(EntityUpdated<User> notification, CancellationToken cancellationToken) =>
        notification.ModifiedProperties.Contains(nameof(User.RoleId))
            ? Users([notification.Entity.Id], cancellationToken)
            : Task.CompletedTask;

    public Task Handle(EntityDeleted<User> notification, CancellationToken cancellationToken) =>
        Users([notification.Entity.Id], cancellationToken);

    /// <summary>A role's permissions reach every user holding it, and users can hold it through their token too.</summary>
    public Task Handle(EntityUpdated<SystemRole> notification, CancellationToken cancellationToken) =>
        !connections.IsEmpty && notification.ModifiedProperties.Any(x => x is nameof(SystemRole.Permissions) or nameof(SystemRole.AllPermissions))
            ? access.RevalidateAllAsync(cancellationToken)
            : Task.CompletedTask;

    public Task Handle(EntityDeleted<SystemRole> notification, CancellationToken cancellationToken) =>
        connections.IsEmpty ? Task.CompletedTask : access.RevalidateAllAsync(cancellationToken);

    private async Task Members(Guid? userId, Guid? groupId, CancellationToken cancellationToken)
    {
        if (connections.IsEmpty)
            return;

        var userIds = new List<Guid>();

        if (userId.HasValue)
            userIds.Add(userId.Value);

        if (groupId.HasValue)
        {
            userIds.AddRange(await dbContext.GroupMemberships
                .Where(x => x.GroupId == groupId.Value)
                .Select(x => x.UserId)
                .ToListAsync(cancellationToken));
        }

        await access.RevalidateUsersAsync(userIds, cancellationToken);
    }

    private Task Users(IEnumerable<Guid> userIds, CancellationToken cancellationToken) =>
        connections.IsEmpty ? Task.CompletedTask : access.RevalidateUsersAsync(userIds, cancellationToken);
}
