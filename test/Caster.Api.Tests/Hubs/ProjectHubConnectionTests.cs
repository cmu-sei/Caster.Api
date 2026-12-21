// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Caster.Api.Domain.Models;
using Caster.Api.Hubs;
using Caster.Api.Tests.Support;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Caster.Api.Tests.Hubs;

/// <summary>
/// <see cref="ProjectHub"/>'s own <c>[Authorize]</c>, the default policy (an authenticated user whose token
/// carries every scope in <c>Authorization:AuthorizationScope</c>), over a real SignalR connection to the
/// in-process server at <c>/hubs/project</c>, where <c>Startup.Configure</c> maps it.
/// </summary>
[Collection(LiveHubConnections.Name)]
public class ProjectHubConnectionTests(DatabaseFixture fixture, CasterAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string HubPath = "/hubs/project";

    /// <summary>A token scoped for another API only, the scope the default policy does not accept.</summary>
    private const string AnotherApisScope = "player";

    [Fact]
    public async Task A_member_holding_ViewProject_connects_over_WebSockets_and_joins_the_project()
    {
        var project = TestData.Project();
        await Seed(project);
        var actor = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        await using var connection = Connection(actor);

        await connection.StartAsync(Ct);
        await connection.InvokeAsync(nameof(ProjectHub.JoinProject), project.Id, Ct);

        Assert.Equal(HubConnectionState.Connected, connection.State);
    }

    /// <summary>
    /// Presence end to end: a member already in the project hears the second arrive, is in the second's
    /// answer, and hears the list without them when their connection closes without leaving, the
    /// disconnect path.
    /// </summary>
    [Fact]
    public async Task A_member_in_the_project_sees_another_arrive_and_depart_on_disconnect()
    {
        var project = TestData.Project();
        await Seed(project);
        var bob = await Actor().WithName("Bob").OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        var alice = await Actor().WithName("Alice").OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        var afterAlice = new TaskCompletionSource<PresenceState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterDeparture = new TaskCompletionSource<PresenceState>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var bobs = Connection(bob);
        bobs.On<PresenceState>(ProjectHubMethods.PresenceChanged, x =>
        {
            if (x.Users.Count == 2)
                afterAlice.TrySetResult(x);
            else if (afterAlice.Task.IsCompleted)
                afterDeparture.TrySetResult(x);
        });
        await bobs.StartAsync(Ct);
        var first = await bobs.InvokeAsync<PresenceState>(nameof(ProjectHub.JoinProject), project.Id, Ct);
        Assert.Equal([new PresentUser(bob.Id, "Bob")], first.Users);

        var alices = Connection(alice);
        await alices.StartAsync(Ct);
        var present = await alices.InvokeAsync<PresenceState>(nameof(ProjectHub.JoinProject), project.Id, Ct);

        Assert.Equal([new PresentUser(alice.Id, "Alice"), new PresentUser(bob.Id, "Bob")], present.Users);
        Assert.Equal(present.Users, (await afterAlice.Task.WaitAsync(Waits.Budget, Ct)).Users);

        await alices.DisposeAsync();

        var departed = await afterDeparture.Task.WaitAsync(Waits.Budget, Ct);
        Assert.Equal([new PresentUser(bob.Id, "Bob")], departed.Users);
        Assert.True(departed.Version > present.Version);
    }

    /// <summary>A request with no identity is answered with a 401; the anonymous client is the case under test.</summary>
    [Fact]
    public async Task Negotiate_without_an_identity_is_unauthorized()
    {
        await AssertStatus(HttpStatusCode.Unauthorized, await Client().PostAsync($"{HubPath}/negotiate?negotiateVersion=1", null, Ct));
    }

    /// <summary>
    /// The default policy refuses an actor whose token lacks the caster scope, whatever permissions it holds;
    /// <see cref="A_member_holding_ViewProject_connects_over_WebSockets_and_joins_the_project"/> is its control.
    /// </summary>
    [Fact]
    public async Task Negotiate_for_a_member_whose_token_lacks_the_caster_scope_is_forbidden()
    {
        var project = TestData.Project();
        await Seed(project);
        var actor = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{HubPath}/negotiate?negotiateVersion=1");
        request.Headers.Add(TestAuthHandler.ScopeHeader, AnotherApisScope);

        await AssertStatus(HttpStatusCode.Forbidden, await Client(actor).SendAsync(request, Ct));
    }

    // ---- CRU-3182: losing access while connected ---------------------------------------------------

    [Fact]
    public async Task A_member_removed_from_the_project_leaves_its_group_is_told_and_cannot_rejoin()
    {
        var project = TestData.Project();
        await Seed(project);
        var actor = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        await using var connection = Connection(actor);
        // As sent: the browser client reads these property names as they are.
        var revoked = new TaskCompletionSource<System.Text.Json.JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<System.Text.Json.JsonElement>(ProjectHubMethods.SubscriptionsRevoked, x => revoked.TrySetResult(x));
        await connection.StartAsync(Ct);
        await connection.InvokeAsync(nameof(ProjectHub.JoinProject), project.Id, Ct);

        await AssertStatus(HttpStatusCode.NoContent, await RootClient.DeleteAsync($"api/projects/memberships/{actor.ProjectMembership.MembershipId}", Ct));

        var sent = await revoked.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal($$$"""[{"kind":"Project","id":"{{{project.Id}}}"}]""", sent.GetRawText());
        await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync(nameof(ProjectHub.JoinProject), project.Id, Ct));
    }

    [Fact]
    public async Task A_member_still_allowed_keeps_the_project_when_another_is_removed()
    {
        var project = TestData.Project();
        await Seed(project);
        var removed = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        var staying = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        await using var connection = Connection(staying);
        var revoked = Revoked(connection);
        await connection.StartAsync(Ct);
        await connection.InvokeAsync(nameof(ProjectHub.JoinProject), project.Id, Ct);

        await AssertStatus(HttpStatusCode.NoContent, await RootClient.DeleteAsync($"api/projects/memberships/{removed.ProjectMembership.MembershipId}", Ct));

        // A connection's messages arrive in order: anything sent before this answer has arrived.
        await connection.InvokeAsync(nameof(ProjectHub.JoinProject), project.Id, Ct);
        Assert.False(revoked.Task.IsCompleted);
    }

    [Fact]
    public async Task A_member_removed_from_the_project_leaves_its_presence()
    {
        var project = TestData.Project();
        await Seed(project);
        var removed = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        var staying = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        await using var watcher = Connection(staying);
        // Only an update newer than the state with both of them counts: the watcher's own join was alone too.
        var after = long.MaxValue;
        var alone = new TaskCompletionSource<PresenceState>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.On<PresenceState>(ProjectHubMethods.PresenceChanged, x =>
        {
            if (x.Version > System.Threading.Interlocked.Read(ref after))
                alone.TrySetResult(x);
        });
        await using var leaving = Connection(removed);
        await watcher.StartAsync(Ct);
        await leaving.StartAsync(Ct);
        await watcher.InvokeAsync<PresenceState>(nameof(ProjectHub.JoinProject), project.Id, Ct);
        var both = await leaving.InvokeAsync<PresenceState>(nameof(ProjectHub.JoinProject), project.Id, Ct);
        Assert.Equal(2, both.Users.Count);
        System.Threading.Interlocked.Exchange(ref after, both.Version);

        await AssertStatus(HttpStatusCode.NoContent, await RootClient.DeleteAsync($"api/projects/memberships/{removed.ProjectMembership.MembershipId}", Ct));

        var state = await alone.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal([staying.Id], state.Users.Select(x => x.Id));
    }

    /// <summary>
    /// SignalR ends a connection's <c>ConnectionAborted</c> when it closes, which is what forgets it in
    /// <see cref="ProjectHubConnections"/> even when the hub's own disconnect can't run.
    /// </summary>
    [Fact]
    public async Task A_closed_connection_is_forgotten()
    {
        var project = TestData.Project();
        await Seed(project);
        var actor = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        var connections = Factory.Services.GetRequiredService<ProjectHubConnections>();
        var connection = Connection(actor);
        await connection.StartAsync(Ct);
        await connection.InvokeAsync(nameof(ProjectHub.JoinProject), project.Id, Ct);
        var record = connections.All().Single(x => x.UserId == actor.Id);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = record.Context.ConnectionAborted.Register(() => closed.TrySetResult());

        await connection.DisposeAsync();

        await closed.Task.WaitAsync(Waits.Budget, Ct);
        await Waits.Until(() => Task.FromResult(!connections.All().Any(x => x.UserId == actor.Id)), "the closed connection to be forgotten", Ct);
    }

    /// <summary>
    /// A connection closed for a re-check that stopped partway is one the client reconnects, with SignalR's own
    /// automatic reconnect, and rejoins: <see cref="HubCallerContext.Abort"/> would close it for good.
    /// </summary>
    [Fact]
    public async Task A_connection_dropped_for_a_re_check_reconnects()
    {
        var project = TestData.Project();
        await Seed(project);
        var actor = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        var connections = Factory.Services.GetRequiredService<ProjectHubConnections>();
        await using var connection = Connection(actor, reconnect: true);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Reconnected += _ => { reconnected.TrySetResult(); return Task.CompletedTask; };
        connection.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await connection.StartAsync(Ct);
        await connection.InvokeAsync(nameof(ProjectHub.JoinProject), project.Id, Ct);
        var dropped = connections.All().Single(x => x.UserId == actor.Id).Context;

        ProjectHubAccess.CloseForReconnect(dropped);

        var first = await Task.WhenAny(reconnected.Task, closed.Task).WaitAsync(Waits.Budget, Ct);
        Assert.True(first == reconnected.Task, "The client closed instead of reconnecting.");
        Assert.NotEqual(dropped.ConnectionId, connection.ConnectionId);
        await connection.InvokeAsync(nameof(ProjectHub.JoinProject), project.Id, Ct);
    }

    [Fact]
    public async Task A_user_removed_from_the_group_holding_the_project_loses_it()
    {
        var project = TestData.Project();
        await Seed(project);
        var actor = await Actor().OnProjectThroughNewGroup(project, ProjectPermission.ViewProject).SeedAsync();
        var groupMembership = await Db.GroupMemberships.SingleAsync(x => x.UserId == actor.Id && x.GroupId == actor.ProjectMembership.GroupId, Ct);
        await using var connection = Connection(actor);
        var revoked = Revoked(connection);
        await connection.StartAsync(Ct);
        await connection.InvokeAsync(nameof(ProjectHub.JoinProject), project.Id, Ct);

        var response = await RootClient.DeleteAsync($"api/groups/memberships/{groupMembership.Id}", Ct);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}");

        var lost = Assert.Single(await revoked.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal((HubSubscription.Project, project.Id), (lost.Kind, lost.Id));
    }

    [Fact]
    public async Task A_running_output_stream_ends_with_an_error_when_its_reader_is_removed()
    {
        var project = TestData.Project();
        var directory = TestData.Directory(project);
        var workspace = TestData.Workspace(directory);
        var run = TestData.Run(workspace);
        var plan = TestData.Plan(run);
        await Seed(project, directory, workspace, run, plan);
        var actor = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        var outputs = Factory.Services.GetRequiredService<Caster.Api.Domain.Services.IOutputService>();
        var output = outputs.GetOrAddOutput(plan.Id);
        output.AddLine("Initializing");

        try
        {
            await using var connection = Connection(actor);
            await connection.StartAsync(Ct);
            await using var stream = connection.StreamAsync<string>(nameof(ProjectHub.GetPlanOutput), plan.Id, Ct).GetAsyncEnumerator(Ct);
            Assert.True(await stream.MoveNextAsync());
            Assert.Contains("Initializing", stream.Current);

            await AssertStatus(HttpStatusCode.NoContent, await RootClient.DeleteAsync($"api/projects/memberships/{actor.ProjectMembership.MembershipId}", Ct));
            output.AddLine("secret plan line");

            var error = await Assert.ThrowsAsync<HubException>(async () =>
            {
                while (await stream.MoveNextAsync())
                    Assert.DoesNotContain("secret plan line", stream.Current);
            });
            Assert.Contains("no longer have access", error.Message);
        }
        finally
        {
            outputs.RemoveOutput(plan.Id);
        }
    }

    [Fact]
    public async Task A_member_removed_while_connected_cannot_join_another_of_the_projects_groups()
    {
        var project = TestData.Project();
        var directory = TestData.Directory(project);
        var workspace = TestData.Workspace(directory);
        await Seed(project, directory, workspace);
        var actor = await Actor().OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();
        await using var connection = Connection(actor);
        await connection.StartAsync(Ct);
        // The connection's claims are from when it connected, and it has joined nothing to re-check.
        await connection.InvokeAsync(nameof(ProjectHub.JoinWorkspace), workspace.Id, Ct);
        await connection.InvokeAsync(nameof(ProjectHub.LeaveWorkspace), workspace.Id, Ct);

        await AssertStatus(HttpStatusCode.NoContent, await RootClient.DeleteAsync($"api/projects/memberships/{actor.ProjectMembership.MembershipId}", Ct));

        await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync(nameof(ProjectHub.JoinWorkspace), workspace.Id, Ct));
    }

    private static TaskCompletionSource<HubSubscription[]> Revoked(HubConnection connection)
    {
        var revoked = new TaskCompletionSource<HubSubscription[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<HubSubscription[]>(ProjectHubMethods.SubscriptionsRevoked, x => revoked.TrySetResult(x));
        return revoked;
    }

    /// <summary>A WebSocket to the TestServer, carrying the headers every ApiTestBase client sends.</summary>
    /// <remarks>
    /// Under long polling a hub invocation runs outside any request, where no X-Test-Session header names the
    /// test's database; a WebSocket keeps the connection's own request, headers included, for every invocation.
    /// </remarks>
    private HubConnection Connection(TestActor actor, bool reconnect = false)
    {
        var session = Client().DefaultRequestHeaders.GetValues(TestDatabaseScope.HeaderName).Single();

        var builder = new HubConnectionBuilder()
            .WithUrl($"http://localhost{HubPath}", options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = async (context, ct) =>
                {
                    var client = Factory.Server.CreateWebSocketClient();
                    client.ConfigureRequest = request =>
                    {
                        request.Headers[TestAuthHandler.UserHeader] = actor.Id.ToString();
                        request.Headers[TestAuthHandler.NameHeader] = actor.Name;
                        request.Headers[TestDatabaseScope.HeaderName] = session;
                    };

                    return await client.ConnectAsync(context.Uri, ct);
                };
            });

        return (reconnect ? builder.WithAutomaticReconnect([TimeSpan.Zero, TimeSpan.FromMilliseconds(200)]) : builder).Build();
    }
}
