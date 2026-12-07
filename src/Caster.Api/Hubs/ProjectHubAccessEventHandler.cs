// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Domain.Models;
using Crucible.Common.EntityEvents.Events;
using MediatR;

namespace Caster.Api.Hubs;

/// <summary>
/// Re-checks the hub subscriptions of the users a change may have taken permissions from, so a user removed
/// from a project, a project group or a user group, or given a lesser role, stops receiving what they may no
/// longer see. Changes that only add permissions need nothing: the next join checks them.
/// </summary>
/// <remarks>
/// A change that reaches users through a group, or through a role or group name an identity provider's token
/// can match, re-checks every connection: members who hold the group or role through their token have no rows
/// to find them by. These changes are made by administrators, so they are rare.
/// </remarks>
public class ProjectHubAccessEventHandler(ProjectHubAccess access, ProjectHubConnections connections) :
    INotificationHandler<EntityUpdated<ProjectMembership>>,
    INotificationHandler<EntityDeleted<ProjectMembership>>,
    INotificationHandler<EntityUpdated<ProjectGroupMembership>>,
    INotificationHandler<EntityDeleted<ProjectGroupMembership>>,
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
        Members(notification.Entity.UserId, notification.Entity.GroupId);

    public Task Handle(EntityDeleted<ProjectMembership> notification, CancellationToken cancellationToken) =>
        Members(notification.Entity.UserId, notification.Entity.GroupId);

    public Task Handle(EntityUpdated<ProjectGroupMembership> notification, CancellationToken cancellationToken) =>
        Members(notification.Entity.UserId, notification.Entity.GroupId);

    public Task Handle(EntityDeleted<ProjectGroupMembership> notification, CancellationToken cancellationToken) =>
        Members(notification.Entity.UserId, notification.Entity.GroupId);

    public Task Handle(EntityUpdated<GroupMembership> notification, CancellationToken cancellationToken) =>
        Users(notification.Entity.UserId);

    public Task Handle(EntityDeleted<GroupMembership> notification, CancellationToken cancellationToken) =>
        Users(notification.Entity.UserId);

    /// <summary>A token matches a group by name, so a renamed group can lose members who have no rows.</summary>
    public Task Handle(EntityUpdated<Group> notification, CancellationToken cancellationToken) =>
        notification.ModifiedProperties.Contains(nameof(Group.Name)) ? All() : Task.CompletedTask;

    /// <summary>The group's memberships went with it, by cascade, so its members can't be listed any more.</summary>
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

    private Task Members(Guid? userId, Guid? groupId) =>
        groupId.HasValue ? All() : userId.HasValue ? Users(userId.Value) : Task.CompletedTask;

    private Task Users(Guid userId) =>
        connections.IsEmpty ? Task.CompletedTask : access.RevalidateUsersAsync([userId]);

    private Task All() =>
        connections.IsEmpty ? Task.CompletedTask : access.RevalidateAllAsync();
}
