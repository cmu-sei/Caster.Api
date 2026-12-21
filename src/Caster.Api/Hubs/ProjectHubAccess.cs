// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Domain.Services;
using Caster.Api.Infrastructure.Authorization;
using Caster.Api.Infrastructure.Exceptions;
using Caster.Api.Infrastructure.Extensions;
using Caster.Api.Infrastructure.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Caster.Api.Hubs;

/// <summary>Whether <paramref name="user"/> may hold a subscription, checked when it starts and whenever the user's permissions change.</summary>
public delegate Task<bool> HubAccessCheck(ICasterAuthorizationService authorization, ClaimsPrincipal user, CancellationToken cancellationToken);

/// <summary>What a connection subscribed to, as the client is told when it loses it: a hub group, or a run's output stream.</summary>
public sealed record HubSubscription(string Kind, Guid? Id)
{
    public const string Project = nameof(Project);
    public const string ProjectAdmin = nameof(ProjectAdmin);
    public const string Group = nameof(Group);
    public const string Workspace = nameof(Workspace);
    public const string Design = nameof(Design);
    public const string WorkspacesAdmin = nameof(WorkspacesAdmin);
    public const string VlansAdmin = nameof(VlansAdmin);
    public const string RolesAdmin = nameof(RolesAdmin);
    public const string EnvironmentSetsAdmin = nameof(EnvironmentSetsAdmin);
    public const string PlanOutput = nameof(PlanOutput);
    public const string ApplyOutput = nameof(ApplyOutput);
}

/// <summary>
/// Every <see cref="ProjectHub"/> connection on this API instance, with the groups it joined and the output
/// streams it reads, each with the check that let it in. SignalR only checks a permission when a group is
/// joined or a stream starts, so without this a user removed from a project kept receiving its broadcasts.
/// </summary>
public class ProjectHubConnections(PermissionChangeCounter changes = null)
{
    private readonly ConcurrentDictionary<string, HubConnectionAccess> _connections = new(StringComparer.Ordinal);

    // When access to each project, or to everything, last changed, in UTC ticks.
    private readonly ConcurrentDictionary<Guid, long> _projectChanged = new();
    private long _allChanged;

    /// <summary>
    /// Notes that who may see <paramref name="projectIds"/> just changed. Call before choosing whom to
    /// re-check. Changes older than <paramref name="keep"/> are forgotten.
    /// </summary>
    public void AccessChanged(IReadOnlySet<Guid> projectIds, TimeSpan keep)
    {
        var now = DateTime.UtcNow.Ticks;

        foreach (var projectId in projectIds)
            _projectChanged[projectId] = now;

        changes?.Changed();

        // Only an entry still holding the time read here is removed, so a change noted meanwhile stays.
        foreach (var entry in _projectChanged)
        {
            if (now - entry.Value > keep.Ticks)
                _projectChanged.TryRemove(entry);
        }
    }

    /// <summary>Notes that one user's access just changed, so permissions cached before it aren't used.</summary>
    public void UserAccessChanged() => changes?.Changed();

    /// <summary>Notes that a change that can reach any project or admin page was just made.</summary>
    public void AccessChangedEverywhere()
    {
        Interlocked.Exchange(ref _allChanged, DateTime.UtcNow.Ticks);
        changes?.Changed();
    }

    /// <summary>Whether access to <paramref name="projectId"/>, or to everything, changed within <paramref name="window"/>.</summary>
    public bool ChangedWithin(Guid? projectId, TimeSpan window)
    {
        var since = DateTime.UtcNow.Ticks - window.Ticks;

        return Interlocked.Read(ref _allChanged) >= since ||
            (projectId is { } id && _projectChanged.TryGetValue(id, out var ticks) && ticks >= since);
    }

    public bool IsEmpty => _connections.IsEmpty;

    /// <summary>Records a connection as it opens. Only this adds one, so a call that outlives the connection can't bring it back.</summary>
    public HubConnectionAccess Add(HubCallerContext context)
    {
        var connection = _connections.GetOrAdd(context.ConnectionId, _ => new HubConnectionAccess(context));

        // Forgotten when the connection closes even if OnDisconnectedAsync never runs, as when the hub can't be
        // created for it; otherwise every later re-check would find it. Only the record goes: SignalR ends the
        // connection's streams itself.
        context.ConnectionAborted.Register(() => _connections.TryRemove(context.ConnectionId, out _));
        return connection;
    }

    /// <summary>The connection's record, or null once it has closed.</summary>
    public HubConnectionAccess For(HubCallerContext context) =>
        !context.ConnectionAborted.IsCancellationRequested && _connections.TryGetValue(context.ConnectionId, out var connection)
            ? connection
            : null;

    public void Remove(string connectionId)
    {
        if (_connections.TryRemove(connectionId, out var connection))
        {
            connection.CancelStreams();
        }
    }

    public IReadOnlyList<HubConnectionAccess> OfUsers(IReadOnlySet<Guid> userIds) =>
        [.. _connections.Values.Where(x => userIds.Contains(x.UserId))];

    public IReadOnlyList<HubConnectionAccess> All() => [.. _connections.Values];

    /// <summary>The connections holding a group or stream of one of <paramref name="projectIds"/>.</summary>
    public IReadOnlyList<HubConnectionAccess> InProjects(IReadOnlySet<Guid> projectIds) =>
        [.. _connections.Values.Where(x => x.ProjectIds().Any(projectIds.Contains))];
}

/// <summary>One connection's subscriptions. Changed only under <see cref="Lock"/>, so a join and a re-check can't interleave.</summary>
public sealed class HubConnectionAccess(HubCallerContext context)
{
    public HubCallerContext Context { get; } = context;
    public string ConnectionId => Context.ConnectionId;
    public Guid UserId { get; } = context.User?.GetId() ?? Guid.Empty;

    public SemaphoreSlim Lock { get; } = new(1, 1);

    /// <summary>Each group joined, with the check that let it in and the project it belongs to, if any.</summary>
    internal ConcurrentDictionary<string, (HubSubscription Subscription, HubAccessCheck Check, Guid? ProjectId)> Groups { get; } = new(StringComparer.Ordinal);

    internal ConcurrentDictionary<HubOutputStream, byte> Streams { get; } = new();

    /// <summary>
    /// The projects of joins and streams being opened, counted from before their permissions are read until
    /// they are recorded, so a re-check of the project chosen meanwhile includes this connection.
    /// </summary>
    internal ConcurrentDictionary<Guid, int> Pending { get; } = new();

    /// <summary>The projects of joins and streams being opened now. One no longer being opened is forgotten.</summary>
    public IReadOnlyCollection<Guid> PendingProjects => [.. Pending.Keys];

    internal IReadOnlyList<Guid> ProjectIds()
    {
        // Pending first: a join is recorded before it stops being pending, so reading the recorded ones
        // second can't miss one that moved from one to the other in between.
        var pending = Pending.Where(x => x.Value > 0).Select(x => x.Key).ToList();
        var recorded = Groups.Values.Select(x => x.ProjectId).Concat(Streams.Keys.Select(x => x.ProjectId))
            .Where(x => x.HasValue).Select(x => x.Value);

        return [.. pending.Concat(recorded)];
    }

    internal IDisposable Opening(Guid? projectId)
    {
        if (projectId is not { } id)
            return null;

        Pending.AddOrUpdate(id, 1, (_, n) => n + 1);

        return new Closing(() =>
        {
            // Removed at zero, unless another join of the project has started meanwhile.
            if (Pending.AddOrUpdate(id, 0, (_, n) => n - 1) <= 0)
                Pending.TryRemove(KeyValuePair.Create(id, 0));
        });
    }

    private sealed class Closing(Action close) : IDisposable
    {
        public void Dispose() => close();
    }

    internal void CancelStreams()
    {
        foreach (var stream in Streams.Keys)
        {
            stream.Cancel();
        }
    }
}

/// <summary>A run's output stream to one connection. Revoked, it ends with an error rather than looking finished.</summary>
public sealed class HubOutputStream : IDisposable
{
    private readonly HubConnectionAccess _connection;
    private readonly CancellationTokenSource _cancellation;

    internal HubOutputStream(HubConnectionAccess connection, HubSubscription subscription, HubAccessCheck check, Guid? projectId, CancellationToken streamToken)
    {
        _connection = connection;
        Subscription = subscription;
        Check = check;
        ProjectId = projectId;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(streamToken);
    }

    public HubSubscription Subscription { get; }
    internal HubAccessCheck Check { get; }
    internal Guid? ProjectId { get; }

    public CancellationToken Token => _cancellation.Token;

    public bool Revoked { get; private set; }

    internal void Revoke()
    {
        Revoked = true;
        Cancel();
    }

    internal void Cancel()
    {
        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        _connection?.Streams.TryRemove(this, out _);
        _cancellation.Dispose();
    }
}

/// <summary>
/// Gives a hub connection the permissions its user has now. A connection's principal is the one its request
/// had when it connected, possibly hours ago; every check made through the hub uses a fresh one instead.
/// </summary>
public interface IHubPrincipalRefresher
{
    /// <param name="context">The connection.</param>
    /// <param name="bypassCache">Recompute the permissions instead of using the cached ones, which another API change may not have cleared yet.</param>
    Task<ClaimsPrincipal> RefreshAsync(HubCallerContext context, bool bypassCache);
}

public class HubPrincipalRefresher(IUserClaimsService claimsService, IMemoryCache cache) : IHubPrincipalRefresher
{
    /// <summary>The claims the claims transformer adds, so the token's own are what is left.</summary>
    private static readonly HashSet<string> PermissionClaimTypes =
    [
        AuthorizationConstants.PermissionsClaimType,
        AuthorizationConstants.ProjectPermissionsClaimType,
        AuthorizationConstants.ProjectGroupPermissionsClaimType,
        AuthorizationConstants.GroupPermissionsClaimType,
    ];

    public async Task<ClaimsPrincipal> RefreshAsync(HubCallerContext context, bool bypassCache)
    {
        var httpContext = context.GetHttpContext();
        var current = httpContext?.User ?? context.User;
        var token = new ClaimsPrincipal(current.Identities.Select(x =>
            new ClaimsIdentity(x.Claims.Where(c => !PermissionClaimTypes.Contains(c.Type)), x.AuthenticationType, x.NameClaimType, x.RoleClaimType)));

        if (bypassCache)
        {
            cache.Remove(token.GetId());
        }

        var fresh = await claimsService.AddUserClaims(token, false);

        // The identity resolver, and so everything else a hub method calls, reads the connection's request.
        if (httpContext is not null)
        {
            httpContext.User = fresh;
        }

        return fresh;
    }
}

/// <summary>
/// Joins and leaves <see cref="ProjectHub"/> groups and starts output streams, checking each with the
/// user's current permissions, and takes them away again when those permissions change.
/// </summary>
public class ProjectHubAccess(
    ProjectHubConnections connections,
    IHubPrincipalRefresher refresher,
    ICasterAuthorizationService authorization,
    HubLifetimeManager<ProjectHub> lifetimeManager,
    IProjectPresenceTracker presence,
    ClaimsTransformationOptions claimsOptions,
    ILogger<ProjectHubAccess> logger)
{
    /// <summary>
    /// Whether opening a subscription of <paramref name="projectId"/> must read permissions afresh: access to
    /// it changed recently enough that a user's cached permissions may predate the change. Users who hold a
    /// group through their token have no rows, so their cache isn't cleared by the change itself.
    /// </summary>
    private bool MustReadFresh(Guid? projectId) =>
        claimsOptions.EnableCaching && connections.ChangedWithin(projectId, FreshWindow);

    /// <summary>
    /// Twice the cache's lifetime: a cache entry expires that long after it is stored, which can be a
    /// moment after the change it predates, if its permissions were read just before it.
    /// </summary>
    private TimeSpan FreshWindow => TimeSpan.FromSeconds(2 * Math.Max(claimsOptions.CacheExpirationSeconds, 0));

    /// <summary>
    /// Adds the connection to <c>group</c> if <c>check</c> allows it now. <c>projectId</c> is the project
    /// the group belongs to, so a change to that project's access re-checks it (null for the admin pages'
    /// and user groups' groups); <c>joined</c> runs under the connection's lock once it is in the group, for
    /// what must change with it.
    /// </summary>
    public async Task JoinAsync(HubCallerContext context, IGroupManager groups, string group, HubSubscription subscription, HubAccessCheck check, Guid? projectId, Func<Task> joined = null)
    {
        var connection = connections.For(context);
        var cancellationToken = context.ConnectionAborted;

        if (connection is null)
            return;

        using var opening = connection.Opening(projectId);
        await connection.Lock.WaitAsync(cancellationToken);

        try
        {
            var user = await refresher.RefreshAsync(context, bypassCache: MustReadFresh(projectId));

            if (!await check(authorization, user, cancellationToken))
                throw new ForbiddenException();

            await groups.AddToGroupAsync(context.ConnectionId, group, cancellationToken);
            connection.Groups[group] = (subscription, check, projectId);

            if (joined is not null)
                await joined();
        }
        finally
        {
            connection.Lock.Release();
        }
    }

    public async Task LeaveAsync(HubCallerContext context, IGroupManager groups, string group)
    {
        var connection = connections.For(context);

        if (connection is null)
        {
            await groups.RemoveFromGroupAsync(context.ConnectionId, group);
            return;
        }

        await connection.Lock.WaitAsync(context.ConnectionAborted);

        try
        {
            await groups.RemoveFromGroupAsync(context.ConnectionId, group);
            connection.Groups.TryRemove(group, out _);
        }
        finally
        {
            connection.Lock.Release();
        }
    }

    /// <summary>Starts an output stream if the user may read it now. Dispose it when the stream ends.</summary>
    public async Task<HubOutputStream> OpenStreamAsync(HubCallerContext context, HubSubscription subscription, HubAccessCheck check, Guid? projectId, CancellationToken streamToken)
    {
        var connection = connections.For(context);

        // A closed connection still has its check: only the tracking is skipped.
        if (connection is null)
        {
            if (!await check(authorization, await refresher.RefreshAsync(context, bypassCache: MustReadFresh(projectId)), streamToken))
                throw new ForbiddenException();

            return new HubOutputStream(null, subscription, check, projectId, streamToken);
        }

        using var opening = connection.Opening(projectId);
        await connection.Lock.WaitAsync(streamToken);

        try
        {
            var user = await refresher.RefreshAsync(context, bypassCache: MustReadFresh(projectId));

            if (!await check(authorization, user, streamToken))
                throw new ForbiddenException();

            var stream = new HubOutputStream(connection, subscription, check, projectId, streamToken);
            connection.Streams[stream] = 0;
            return stream;
        }
        finally
        {
            connection.Lock.Release();
        }
    }

    /// <summary>
    /// Checks every subscription of <paramref name="userIds"/>' connections again, with permissions read
    /// fresh from the database, and ends those they may no longer hold: the connection leaves the group, a
    /// stream ends with an error, and the client is sent <see cref="ProjectHubMethods.SubscriptionsRevoked"/>.
    /// Only this API instance's connections are known. It runs to the end even if the request that made the
    /// change is cancelled: stopping partway would leave the rest of the users with what they lost.
    /// </summary>
    public Task RevalidateUsersAsync(IEnumerable<Guid> userIds)
    {
        var ids = userIds.ToHashSet();

        if (ids.Count == 0)
            return Task.CompletedTask;

        connections.UserAccessChanged();
        return RevalidateAsync(connections.OfUsers(ids));
    }

    /// <summary>
    /// <see cref="RevalidateUsersAsync"/> for the connections holding something of <paramref name="projectIds"/>,
    /// for a change to who may see those projects. It finds users who hold a group through their token, who
    /// have no membership rows.
    /// </summary>
    public Task RevalidateProjectsAsync(IEnumerable<Guid> projectIds)
    {
        var ids = projectIds.ToHashSet();

        if (ids.Count == 0)
            return Task.CompletedTask;

        // Noted first: a join that starts after this reads fresh permissions, and one already started is
        // pending, so it is among the connections chosen next.
        connections.AccessChanged(ids, FreshWindow > TimeSpan.FromDays(1) ? FreshWindow : TimeSpan.FromDays(1));
        return RevalidateAsync(connections.InProjects(ids));
    }

    /// <summary>
    /// <see cref="RevalidateUsersAsync"/> for every connection, for a change whose users and projects can't be
    /// listed, such as renaming a group or a role a token can match by name.
    /// </summary>
    public Task RevalidateAllAsync()
    {
        connections.AccessChangedEverywhere();
        return RevalidateAsync(connections.All());
    }

    private async Task RevalidateAsync(IReadOnlyList<HubConnectionAccess> targets)
    {
        var cancellationToken = CancellationToken.None;

        foreach (var connection in targets)
        {
            try
            {
                await RevalidateAsync(connection, cancellationToken);
            }
            catch (Exception ex)
            {
                // The re-check stopped partway, so the connection may hold subscriptions nothing checked. Closing it
                // ends them all, and the client rejoins with each join checked afresh. The other connections are
                // still checked, and the change that was made doesn't fail. Nothing cancels a re-check, so a
                // cancellation here is a dependency's own.
                logger.LogError(ex, "Could not re-check the hub subscriptions of connection {ConnectionId}; closing it.", connection.ConnectionId);
                CloseForReconnect(connection.Context);
            }
        }
    }

    /// <summary>
    /// Closes the connection so that its client reconnects. <see cref="HubCallerContext.Abort"/> would close it with
    /// reconnecting disallowed, and SignalR clients then stay disconnected; a close requested through the
    /// connection's lifetime feature, as at a graceful shutdown, allows it.
    /// </summary>
    public static void CloseForReconnect(HubCallerContext context)
    {
        if (context.Features.Get<IConnectionLifetimeNotificationFeature>() is { } lifetime)
            lifetime.RequestClose();
        else
            context.Abort();
    }

    private async Task RevalidateAsync(HubConnectionAccess connection, CancellationToken cancellationToken)
    {
        var revoked = new List<HubSubscription>();

        await connection.Lock.WaitAsync(cancellationToken);

        try
        {
            var user = await refresher.RefreshAsync(connection.Context, bypassCache: true);

            foreach (var (group, (subscription, check, _)) in connection.Groups.ToList())
            {
                if (!await Allowed(check, user, connection, cancellationToken))
                {
                    await lifetimeManager.RemoveFromGroupAsync(connection.ConnectionId, group, cancellationToken);
                    connection.Groups.TryRemove(group, out _);
                    revoked.Add(subscription);
                }
            }

            foreach (var stream in connection.Streams.Keys)
            {
                if (!await Allowed(stream.Check, user, connection, cancellationToken))
                {
                    stream.Revoke();
                    revoked.Add(stream.Subscription);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without fresh permissions nothing can be kept: end every subscription.
            logger.LogError(ex, "Could not re-check the hub subscriptions of connection {ConnectionId}; ending them.", connection.ConnectionId);

            foreach (var (group, (subscription, _, _)) in connection.Groups.ToList())
            {
                await lifetimeManager.RemoveFromGroupAsync(connection.ConnectionId, group, cancellationToken);
                connection.Groups.TryRemove(group, out _);
                revoked.Add(subscription);
            }

            foreach (var stream in connection.Streams.Keys)
            {
                stream.Revoke();
                revoked.Add(stream.Subscription);
            }
        }
        finally
        {
            connection.Lock.Release();
        }

        // A user who can't see the project any more isn't shown to the others as having it open.
        foreach (var projectId in revoked.Where(x => x.Kind == HubSubscription.Project && x.Id.HasValue).Select(x => x.Id.Value))
        {
            if (presence.Leave(projectId, connection.ConnectionId) is { Changed: true } left)
                await TrySendPresence(left.State, cancellationToken);
        }

        if (revoked.Count > 0)
        {
            await lifetimeManager.SendConnectionAsync(connection.ConnectionId, ProjectHubMethods.SubscriptionsRevoked,
                [revoked], cancellationToken);
        }
    }

    private async Task TrySendPresence(PresenceState state, CancellationToken cancellationToken)
    {
        try
        {
            await lifetimeManager.SendGroupAsync(state.ProjectId.ToString(), ProjectHubMethods.PresenceChanged, [state], cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not send presence for project {ProjectId}", state.ProjectId);
        }
    }

    /// <summary>A check that fails with an error is a refusal: a subscription stays only while it is known to be allowed.</summary>
    private async Task<bool> Allowed(HubAccessCheck check, ClaimsPrincipal user, HubConnectionAccess connection, CancellationToken cancellationToken)
    {
        try
        {
            return await check(authorization, user, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "A hub subscription check failed for connection {ConnectionId}; ending the subscription.", connection.ConnectionId);
            return false;
        }
    }
}
