// Copyright 2021 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Data;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services;
using Caster.Api.Infrastructure.Authorization;
using Caster.Api.Infrastructure.Exceptions;
using Caster.Api.Infrastructure.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Caster.Api.Hubs;

[Authorize]
public class ProjectHub : Hub
{
    private readonly IOutputService _outputService;
    private readonly CasterContext _db;
    private readonly ProjectHubAccess _access;
    private readonly ProjectHubConnections _connections;
    private readonly IProjectPresenceTracker _presence;
    private readonly ILogger<ProjectHub> _logger;

    public ProjectHub(
        IOutputService outputService,
        CasterContext db,
        ProjectHubAccess access,
        ProjectHubConnections connections,
        IProjectPresenceTracker presence,
        ILogger<ProjectHub> logger)
    {
        _outputService = outputService;
        _db = db;
        _access = access;
        _connections = connections;
        _presence = presence;
        _logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        _connections.Add(Context);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception exception)
    {
        _connections.Remove(Context.ConnectionId);

        // Forget the connection first, so that a send that fails can't leave it listed.
        foreach (var change in _presence.LeaveAll(Context.ConnectionId).Where(x => x.Changed))
        {
            await TrySendPresence(change.State);
        }

        await base.OnDisconnectedAsync(exception);
    }

    // Each check is kept with the subscription and run again when the user's permissions change.

    private static HubAccessCheck ProjectCheck<T>(Guid id, SystemPermission[] system, ProjectPermission[] project) where T : IEntity =>
        (authorization, user, ct) => authorization.Authorize<T>(user, id, system, project, ct);

    private static HubAccessCheck SystemCheck(params SystemPermission[] system) =>
        (authorization, user, ct) => authorization.Authorize(user, system, ct);

    private Task Join(string group, HubSubscription subscription, HubAccessCheck check, Guid? projectId = null) =>
        _access.JoinAsync(Context, Groups, group, subscription, check, projectId);

    // The project a subscription belongs to, so a change to who may see that project re-checks it.

    private Task<Guid?> ProjectOf(IQueryable<Guid?> projectIds) => projectIds.FirstOrDefaultAsync(Context.ConnectionAborted);

    private Task Leave(string group) => _access.LeaveAsync(Context, Groups, group);

    /// <summary>
    /// Adds the connection to the project's group and to the project's presence, telling the group who is
    /// there when this is the caller's first connection to it.
    /// </summary>
    /// <returns>
    /// Everyone with the project open, the caller included, as of a version. An update can reach the caller
    /// before this answer does, so the caller keeps whichever has the higher version.
    /// </returns>
    public async Task<PresenceState> JoinProject(Guid projectId)
    {
        PresenceChange change = null;

        // Joined under the connection's lock with the group, so a re-check of the user's access that
        // takes the project away also takes them out of its presence.
        await _access.JoinAsync(Context, Groups, projectId.ToString(), new(HubSubscription.Project, projectId),
            ProjectCheck<Project>(projectId, [SystemPermission.ViewProjects], [ProjectPermission.ViewProject]), projectId,
            async () => change = _presence.Join(projectId, Context.ConnectionId, await GetPresentUser()));

        // The connection can have closed while this was waiting. Its disconnect has then already looked for
        // what it had open and may have found nothing, so a join that registered it now must not leave it
        // registered.
        if (change is null || Context.ConnectionAborted.IsCancellationRequested)
        {
            var left = _presence.Leave(projectId, Context.ConnectionId);

            if (left is { Changed: true })
                await TrySendPresence(left.State);

            return left?.State ?? change?.State ?? new PresenceState(projectId, 0, []);
        }

        if (change.Changed)
            await TrySendPresence(change.State);

        return change.State;
    }

    public async Task LeaveProject(Guid projectId)
    {
        await Leave(projectId.ToString());

        var change = _presence.Leave(projectId, Context.ConnectionId);

        if (change is { Changed: true })
            await TrySendPresence(change.State);
    }

    public Task JoinProjectAdmin(Guid projectId) =>
        Join(ProjectHubMethods.GetProjectAdminGroup(projectId), new(HubSubscription.ProjectAdmin, projectId),
            ProjectCheck<Project>(projectId, [SystemPermission.ViewProjects], [ProjectPermission.ManageProject]), projectId);

    public Task LeaveProjectAdmin(Guid projectId) => Leave(ProjectHubMethods.GetProjectAdminGroup(projectId));

    public Task JoinGroup(Guid groupId) =>
        Join(groupId.ToString(), new(HubSubscription.Group, groupId),
            (authorization, user, ct) => authorization.Authorize<Group>(user, groupId, [SystemPermission.ViewGroups], [GroupPermission.ManageMembership], ct));

    public Task LeaveGroup(Guid groupId) => Leave(groupId.ToString());

    public async Task JoinWorkspace(Guid workspaceId) =>
        await Join(workspaceId.ToString(), new(HubSubscription.Workspace, workspaceId),
            ProjectCheck<Workspace>(workspaceId, [SystemPermission.ViewProjects], [ProjectPermission.ViewProject]),
            await ProjectOf(_db.Workspaces.Where(x => x.Id == workspaceId).Select(x => (Guid?)x.Directory.ProjectId)));

    public Task LeaveWorkspace(Guid workspaceId) => Leave(workspaceId.ToString());

    public async Task JoinDesign(Guid designId) =>
        await Join(designId.ToString(), new(HubSubscription.Design, designId),
            ProjectCheck<Design>(designId, [SystemPermission.ViewProjects], [ProjectPermission.ViewProject]),
            await ProjectOf(_db.Designs.Where(x => x.Id == designId).Select(x => (Guid?)x.Directory.ProjectId)));

    public Task LeaveDesign(Guid designId) => Leave(designId.ToString());

    public Task JoinWorkspacesAdmin() =>
        Join(nameof(HubGroups.WorkspacesAdmin), new(HubSubscription.WorkspacesAdmin, null), SystemCheck(SystemPermission.ViewWorkspaces));

    public Task LeaveWorkspacesAdmin() => Leave(nameof(HubGroups.WorkspacesAdmin));

    public Task JoinVlansAdmin() =>
        Join(nameof(HubGroups.VlansAdmin), new(HubSubscription.VlansAdmin, null), SystemCheck(SystemPermission.ViewVLANs));

    public Task LeaveVlansAdmin() => Leave(nameof(HubGroups.VlansAdmin));

    public Task JoinRolesAdmin() =>
        Join(nameof(HubGroups.RolesAdmin), new(HubSubscription.RolesAdmin, null), SystemCheck(SystemPermission.ViewRoles));

    public Task LeaveRolesAdmin() => Leave(nameof(HubGroups.RolesAdmin));

    public Task JoinEnvironmentSetsAdmin() =>
        Join(nameof(HubGroups.EnvironmentSetsAdmin), new(HubSubscription.EnvironmentSetsAdmin, null), SystemCheck(SystemPermission.ViewEnvironmentSets));

    public Task LeaveEnvironmentSetsAdmin() => Leave(nameof(HubGroups.EnvironmentSetsAdmin));

    private Task SendPresence(PresenceState state) =>
        Clients.Group(state.ProjectId.ToString()).SendAsync(ProjectHubMethods.PresenceChanged, state);

    // A send that fails only costs the others one update. The tracker has already changed by then, so it
    // must not fail the caller's join or leave, or stop the sends after it.
    private async Task TrySendPresence(PresenceState state)
    {
        try
        {
            await SendPresence(state);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not send presence for project {ProjectId}", state.ProjectId);
        }
    }

    /// <summary>
    /// The caller as the others see them: the token's name, else the name Caster stored for the user, else
    /// their id.
    /// </summary>
    private async Task<PresentUser> GetPresentUser()
    {
        var id = Context.User.GetId();
        var name = Context.User.FindFirst("name")?.Value;

        if (string.IsNullOrWhiteSpace(name))
        {
            name = await _db.Users
                .Where(x => x.Id == id)
                .Select(x => x.Name)
                .FirstOrDefaultAsync(Context.ConnectionAborted);
        }

        return new PresentUser(id, string.IsNullOrWhiteSpace(name) ? id.ToString() : name);
    }

    #region RunOutput

    enum OutputType
    {
        Plan,
        Apply
    }

    private async IAsyncEnumerable<string> GetOutput(Guid id, OutputType type, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var output = _outputService.GetOutput(id);

        if (output == null)
        {
            string dbOutput = await this.GetDbOutput(id, type, cancellationToken);

            if (dbOutput != null)
            {
                yield return dbOutput;
            }

            yield break;
        }

        var resetEvent = output.Subscribe();
        var sent = string.Empty;
        bool done = false;

        do
        {
            if (output.Complete)
            {
                done = true;
            }

            var newContent = output.Content.Substring(sent.Length);

            yield return newContent;
            sent += newContent;

            if (!done)
            {
                try
                {
                    await resetEvent.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    done = true;
                }
            }
        }
        while (!done);

        output.Unsubscribe(resetEvent);
    }

    private async Task<string> GetDbOutput(Guid id, OutputType type, CancellationToken cancellationToken)
    {
        string dbOutput = string.Empty;

        if (type == OutputType.Plan)
        {
            dbOutput = await _db.Plans
                .Where(p => p.Id == id)
                .Select(p => p.Output)
                .FirstOrDefaultAsync(cancellationToken);
        }
        else if (type == OutputType.Apply)
        {
            dbOutput = await _db.Applies
                .Where(p => p.Id == id)
                .Select(p => p.Output)
                .FirstOrDefaultAsync(cancellationToken);
        }

        return dbOutput;
    }

    public IAsyncEnumerable<string> GetPlanOutput(Guid id, CancellationToken cancellationToken) =>
        StreamOutput(id, OutputType.Plan, new(HubSubscription.PlanOutput, id),
            ProjectCheck<Plan>(id, [SystemPermission.ViewProjects, SystemPermission.ViewWorkspaces], [ProjectPermission.ViewProject]),
            cancellationToken);

    public IAsyncEnumerable<string> GetApplyOutput(Guid id, CancellationToken cancellationToken) =>
        StreamOutput(id, OutputType.Apply, new(HubSubscription.ApplyOutput, id),
            ProjectCheck<Apply>(id, [SystemPermission.ViewProjects, SystemPermission.ViewWorkspaces], [ProjectPermission.ViewProject]),
            cancellationToken);

    /// <summary>
    /// A run's output while the caller may read it. A stream whose reader loses access ends with an error,
    /// so the client doesn't take what it got for the whole output.
    /// </summary>
    private async IAsyncEnumerable<string> StreamOutput(Guid id, OutputType type, HubSubscription subscription, HubAccessCheck check,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var projectId = type == OutputType.Plan
            ? await ProjectOf(_db.Plans.Where(x => x.Id == id).Select(x => (Guid?)x.Run.Workspace.Directory.ProjectId))
            : await ProjectOf(_db.Applies.Where(x => x.Id == id).Select(x => (Guid?)x.Run.Workspace.Directory.ProjectId));

        using var stream = await _access.OpenStreamAsync(Context, subscription, check, projectId, cancellationToken);

        await foreach (var output in this.GetOutput(id, type, stream.Token))
        {
            if (stream.Revoked)
                break;

            yield return output;
        }

        if (stream.Revoked)
            throw new HubException("You no longer have access to this output.");
    }

    #endregion
}

public static class ProjectHubMethods
{
    public const string DesignCreated = "DesignCreated";
    public const string DesignUpdated = "DesignUpdated";
    public const string DesignDeleted = "DesignDeleted";

    public const string VariableCreated = "VariableCreated";
    public const string VariableUpdated = "VariableUpdated";
    public const string VariableDeleted = "VariableDeleted";

    public const string GroupMembershipCreated = nameof(GroupMembershipCreated);
    public const string GroupMembershipUpdated = nameof(GroupMembershipUpdated);
    public const string GroupMembershipDeleted = nameof(GroupMembershipDeleted);

    public const string ProjectMembershipCreated = nameof(ProjectMembershipCreated);
    public const string ProjectMembershipUpdated = nameof(ProjectMembershipUpdated);
    public const string ProjectMembershipDeleted = nameof(ProjectMembershipDeleted);

    public const string PresenceChanged = nameof(PresenceChanged);

    /// <summary>
    /// Sent to a connection that lost subscriptions because its user's permissions changed, with the
    /// <see cref="HubSubscription"/>s it lost. It has left their groups; rejoining them is refused.
    /// </summary>
    public const string SubscriptionsRevoked = nameof(SubscriptionsRevoked);

    private const string GroupSeparator = "-";

    public static string GetProjectAdminGroup(Guid projectId)
    {
        return $"{HubGroups.ProjectsAdmin}{GroupSeparator}{projectId}";
    }
}
