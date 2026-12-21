// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Domain.Models;
using Caster.Api.Hubs;
using Caster.Api.Infrastructure.Exceptions;
using Caster.Api.Tests.Support;
using Crucible.Common.EntityEvents.Events;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace Caster.Api.Tests.Hubs;

/// <summary>
/// <see cref="ProjectHubAccess"/> re-checking a connection's subscriptions when its user's permissions change:
/// what it ends, what it keeps, and whose connections it looks at. The end-to-end paths, from a removed
/// membership to the client, are in <see cref="ProjectHubConnectionTests"/>.
/// </summary>
public class ProjectHubAccessTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    private readonly ProjectHubConnections _connections = new();
    private readonly HubLifetimeManager<ProjectHub> _lifetime = Substitute.For<HubLifetimeManager<ProjectHub>>();
    private readonly Principals _principals = new();
    private readonly ProjectPresenceTracker _presence = new();
    private readonly Caster.Api.Infrastructure.Options.ClaimsTransformationOptions _claimsOptions = new() { EnableCaching = true, CacheExpirationSeconds = 60 };

    [Fact]
    public async Task A_subscription_still_allowed_is_kept()
    {
        var project = TestData.Project();
        await Seed(project);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject));
        await Join(access, harness, project.Id);

        await access.RevalidateUsersAsync([harness.UserId]);

        await _lifetime.DidNotReceive().RemoveFromGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _lifetime.DidNotReceive().SendConnectionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_subscription_no_longer_allowed_is_ended_and_the_client_told()
    {
        var project = TestData.Project();
        await Seed(project);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject));
        await Join(access, harness, project.Id);
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();

        await access.RevalidateUsersAsync([harness.UserId]);

        await _lifetime.Received(1).RemoveFromGroupAsync(HubHarness.ConnectionId, project.Id.ToString(), Arg.Any<CancellationToken>());
        await _lifetime.Received(1).SendConnectionAsync(HubHarness.ConnectionId, ProjectHubMethods.SubscriptionsRevoked,
            Arg.Is<object[]>(x => ((IEnumerable<HubSubscription>)x[0]).Single() == new HubSubscription(HubSubscription.Project, project.Id)),
            Arg.Any<CancellationToken>());
        await Assert.ThrowsAsync<ForbiddenException>(() => Join(access, harness, project.Id));
    }

    [Fact]
    public async Task Only_the_named_users_connections_are_re_checked()
    {
        var project = TestData.Project();
        await Seed(project);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject));
        await Join(access, harness, project.Id);
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();

        await access.RevalidateUsersAsync([Guid.NewGuid()]);

        await _lifetime.DidNotReceive().RemoveFromGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_group_left_or_a_closed_connection_is_no_longer_re_checked()
    {
        var project = TestData.Project();
        await Seed(project);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject));
        var (_, other) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject), "connection-2");
        await Join(access, harness, project.Id);
        await Join(access, other, project.Id);
        await access.LeaveAsync(harness.Context, harness.Groups, project.Id.ToString());
        _connections.Remove("connection-2");
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();
        _principals.Now[other.UserId] = new ClaimsPrincipalBuilder().WithUserId(other.UserId).Build();

        await access.RevalidateUsersAsync([harness.UserId, other.UserId]);

        await _lifetime.DidNotReceive().RemoveFromGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_check_that_fails_with_an_error_ends_the_subscription()
    {
        var (access, harness) = Connect(new ClaimsPrincipalBuilder());
        await access.JoinAsync(harness.Context, harness.Groups, "group", new HubSubscription(HubSubscription.Project, Guid.Empty),
            (_, user, _) => user == harness.User ? Task.FromResult(true) : throw new InvalidOperationException("database is down"), null);
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();

        await access.RevalidateUsersAsync([harness.UserId]);

        await _lifetime.Received(1).RemoveFromGroupAsync(HubHarness.ConnectionId, "group", Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A check cancelled by its own dependency, such as a command timeout, gives no answer: the connection is
    /// closed so the client rejoins with each join checked afresh.
    /// </summary>
    [Fact]
    public async Task A_check_cancelled_by_its_dependency_closes_the_connection()
    {
        var (access, harness) = Connect(new ClaimsPrincipalBuilder());
        await access.JoinAsync(harness.Context, harness.Groups, "group", new HubSubscription(HubSubscription.Project, Guid.Empty),
            (_, user, _) => user == harness.User ? Task.FromResult(true) : throw new TaskCanceledException("command timed out"), null);
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();

        await access.RevalidateUsersAsync([harness.UserId]);

        AssertClosedForReconnect(harness);
    }

    /// <summary>A re-check that fails partway, here taking away a group it found lost, closes the connection.</summary>
    [Fact]
    public async Task A_re_check_that_fails_partway_closes_the_connection()
    {
        var (access, harness) = Connect(new ClaimsPrincipalBuilder());
        await access.JoinAsync(harness.Context, harness.Groups, "group", new HubSubscription(HubSubscription.Project, Guid.Empty),
            (_, user, _) => Task.FromResult(user == harness.User), null);
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();
        _lifetime.RemoveFromGroupAsync(HubHarness.ConnectionId, "group", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("backplane is down")));

        await access.RevalidateUsersAsync([harness.UserId]);

        AssertClosedForReconnect(harness);
    }

    /// <summary>
    /// Closed through the lifetime feature, not <see cref="HubCallerContext.Abort"/>, which would tell the client
    /// not to reconnect.
    /// </summary>
    private void AssertClosedForReconnect(HubHarness harness)
    {
        _lifetimes[harness.Context.ConnectionId].Received(1).RequestClose();
        harness.Context.DidNotReceive().Abort();
    }

    /// <summary>
    /// A connection is forgotten when it closes, even if the hub's own disconnect never ran (it can't when the hub
    /// can't be created), so later re-checks don't keep finding it.
    /// </summary>
    [Fact]
    public async Task A_closed_connection_is_forgotten_without_its_disconnect()
    {
        using var aborted = new CancellationTokenSource();
        var harness = new HubHarness();
        harness.Context.ConnectionAborted.Returns(aborted.Token);
        _connections.Add(harness.Context);
        var access = CreateAccess(new ClaimsPrincipalBuilder().WithUserId(harness.UserId));
        await access.JoinAsync(harness.Context, harness.Groups, "group", new HubSubscription(HubSubscription.Group, Guid.Empty),
            (_, _, _) => Task.FromResult(true), null);

        await aborted.CancelAsync();
        await access.RevalidateAllAsync();

        Assert.Empty(_connections.All());
        await _lifetime.DidNotReceive().RemoveFromGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_output_stream_no_longer_allowed_is_revoked()
    {
        var project = TestData.Project();
        await Seed(project);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject));
        using var stream = await access.OpenStreamAsync(harness.Context, new HubSubscription(HubSubscription.PlanOutput, project.Id),
            (authorization, user, ct) => authorization.Authorize<Project>(user, project.Id, [SystemPermission.ViewProjects], [ProjectPermission.ViewProject], ct), project.Id, Ct);
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();

        await access.RevalidateUsersAsync([harness.UserId]);

        Assert.True(stream.Revoked);
        Assert.True(stream.Token.IsCancellationRequested);
    }

    /// <summary>
    /// A user who holds a group through their token has no membership rows, so a change to who may see a
    /// project re-checks every connection holding something of it, and a rename of a group or role a token
    /// can match re-checks every connection.
    /// </summary>
    [Theory]
    [InlineData("project membership")]
    [InlineData("project group membership")]
    [InlineData("project leaves its group")]
    [InlineData("group rename")]
    [InlineData("role rename")]
    public async Task A_change_re_checks_users_with_no_rows(string change)
    {
        var group = new ProjectGroup { Id = Guid.NewGuid(), Name = $"group-{Guid.NewGuid()}" };
        var project = TestData.Project();
        project.ProjectGroupId = group.Id;
        await Seed(group, project);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject));
        await Join(access, harness, project.Id);
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();
        var handler = new ProjectHubAccessEventHandler(access, Db);

        await (change switch
        {
            "project membership" => handler.Handle(new EntityDeleted<ProjectMembership>(
                new ProjectMembership { ProjectId = project.Id, GroupId = Guid.NewGuid() }), Ct),
            "project group membership" => handler.Handle(new EntityDeleted<ProjectGroupMembership>(
                new ProjectGroupMembership { ProjectGroupId = group.Id, GroupId = Guid.NewGuid() }), Ct),
            "project leaves its group" => handler.Handle(new EntityUpdated<Project>(project, [nameof(Project.ProjectGroupId)]), Ct),
            "group rename" => handler.Handle(new EntityUpdated<Group>(new Group { Id = Guid.NewGuid(), Name = "renamed" }, [nameof(Group.Name)]), Ct),
            _ => handler.Handle(new EntityUpdated<SystemRole>(new SystemRole { Name = "renamed" }, [nameof(SystemRole.Name)]), Ct),
        });

        await _lifetime.Received(1).RemoveFromGroupAsync(HubHarness.ConnectionId, project.Id.ToString(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_change_to_another_projects_access_re_checks_nothing()
    {
        var project = TestData.Project();
        var other = TestData.Project();
        await Seed(project, other);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject));
        await Join(access, harness, project.Id);
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();
        var handler = new ProjectHubAccessEventHandler(access, Db);

        await handler.Handle(new EntityDeleted<ProjectMembership>(new ProjectMembership { ProjectId = other.Id, GroupId = Guid.NewGuid() }), Ct);

        await _lifetime.DidNotReceive().RemoveFromGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A join that read its permissions just before access was removed, and records its subscription after
    /// the re-check chose its connections, is still re-checked: it was pending for the project meanwhile.
    /// </summary>
    [Fact]
    public async Task A_join_being_opened_when_access_changes_is_re_checked()
    {
        var project = TestData.Project();
        await Seed(project);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject));
        var gate = new TaskCompletionSource();
        _principals.Gate = gate.Task;

        var join = Join(access, harness, project.Id);
        _principals.Gate = null;
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();
        var revalidation = access.RevalidateProjectsAsync([project.Id]);
        gate.SetResult();
        await join;
        await revalidation;

        await _lifetime.Received(1).RemoveFromGroupAsync(HubHarness.ConnectionId, project.Id.ToString(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A user who holds a group through their token keeps cached permissions after the group loses a project,
    /// as nothing clears their cache. A join of that project within the cache's lifetime reads permissions
    /// afresh, even when no connection was open at the change; a join of another project uses the cache.
    /// </summary>
    [Fact]
    public async Task A_join_soon_after_a_change_to_its_project_reads_fresh_permissions()
    {
        var project = TestData.Project();
        var other = TestData.Project();
        await Seed(project, other);
        var handler = new ProjectHubAccessEventHandler(CreateAccess(new ClaimsPrincipalBuilder()), Db);

        await handler.Handle(new EntityDeleted<ProjectMembership>(new ProjectMembership { ProjectId = project.Id, GroupId = Guid.NewGuid() }), Ct);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject).WithProject(other.Id, ProjectPermission.ViewProject));
        await Join(access, harness, other.Id);
        _principals.Now[harness.UserId] = new ClaimsPrincipalBuilder().WithUserId(harness.UserId).Build();

        await Assert.ThrowsAsync<ForbiddenException>(() => Join(access, harness, project.Id));
        Assert.Equal([false, true], _principals.Bypassed);
    }

    [Fact]
    public async Task Refused_joins_leave_nothing_pending()
    {
        var (access, harness) = Connect(new ClaimsPrincipalBuilder());

        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<ForbiddenException>(() => Join(access, harness, Guid.NewGuid()));
        }

        Assert.Empty(_connections.For(harness.Context).PendingProjects);
    }

    [Fact]
    public async Task A_stream_on_a_closed_connection_is_still_checked()
    {
        var project = TestData.Project();
        await Seed(project);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder());
        _connections.Remove(HubHarness.ConnectionId);

        await Assert.ThrowsAsync<ForbiddenException>(() => access.OpenStreamAsync(harness.Context, new HubSubscription(HubSubscription.PlanOutput, project.Id),
            (authorization, user, ct) => authorization.Authorize<Project>(user, project.Id, [SystemPermission.ViewProjects], [ProjectPermission.ViewProject], ct), project.Id, Ct));
    }

    [Fact]
    public async Task A_call_after_the_connection_closed_does_not_record_it_again()
    {
        var project = TestData.Project();
        await Seed(project);
        var (access, harness) = Connect(new ClaimsPrincipalBuilder().WithProject(project.Id, ProjectPermission.ViewProject));
        _connections.Remove(HubHarness.ConnectionId);

        await Join(access, harness, project.Id);

        Assert.Empty(_connections.All());
    }

    private ProjectHubAccess CreateAccess(ClaimsPrincipalBuilder principal) =>
        new(_connections, _principals, AuthorizationHarness.CreateCasterAuthorizationService(Db, principal.Build()),
            _lifetime, _presence, _claimsOptions, Substitute.For<ILogger<ProjectHubAccess>>());

    /// <summary>Each connection's lifetime feature, through which the server asks for a close the client may reconnect after.</summary>
    private readonly Dictionary<string, IConnectionLifetimeNotificationFeature> _lifetimes = [];

    private void WithLifetime(HubHarness harness)
    {
        var lifetime = Substitute.For<IConnectionLifetimeNotificationFeature>();
        var features = new FeatureCollection();
        features.Set(lifetime);
        harness.Context.Features.Returns(features);
        _lifetimes[harness.Context.ConnectionId] = lifetime;
    }

    private (ProjectHubAccess Access, HubHarness Harness) Connect(ClaimsPrincipalBuilder principal, string connectionId = HubHarness.ConnectionId)
    {
        var user = principal.Build();
        var harness = new HubHarness(principal.UserId, user, connectionId);
        WithLifetime(harness);
        _connections.Add(harness.Context);
        var access = new ProjectHubAccess(_connections, _principals, AuthorizationHarness.CreateCasterAuthorizationService(Db, user),
            _lifetime, _presence, _claimsOptions, Substitute.For<ILogger<ProjectHubAccess>>());

        return (access, harness);
    }

    private static Task Join(ProjectHubAccess access, HubHarness harness, Guid projectId) =>
        access.JoinAsync(harness.Context, harness.Groups, projectId.ToString(), new HubSubscription(HubSubscription.Project, projectId),
            (authorization, user, ct) => authorization.Authorize<Project>(user, projectId, [SystemPermission.ViewProjects], [ProjectPermission.ViewProject], ct), projectId);

    /// <summary>
    /// Each user's permissions "now": the connection's own until a test takes them away. A refresh that
    /// doesn't bypass the cache while <see cref="Gate"/> is set waits for it, then answers with the
    /// connection's own, as permissions read just before a change would.
    /// </summary>
    private sealed class Principals : IHubPrincipalRefresher
    {
        public Dictionary<Guid, ClaimsPrincipal> Now { get; } = [];

        public Task Gate { get; set; }

        public List<bool> Bypassed { get; } = [];

        public async Task<ClaimsPrincipal> RefreshAsync(HubCallerContext context, bool bypassCache)
        {
            Bypassed.Add(bypassCache);

            if (!bypassCache && Gate is { } gate)
            {
                await gate;
                return context.User;
            }

            var userId = Guid.Parse(context.User.FindFirst("sub").Value);
            return Now.TryGetValue(userId, out var now) ? now : context.User;
        }
    }
}
