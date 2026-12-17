// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Threading.Tasks;
using Caster.Api.Domain.Models;
using Caster.Api.Features.Runs.EventHandlers;
using Caster.Api.Hubs;
using Caster.Api.Tests.Support;
using Crucible.Common.EntityEvents.Events;
using RunView = Caster.Api.Features.Runs.Run;

namespace Caster.Api.Tests.Features.Runs.EventHandlers;

/// <summary>
/// The run broadcasts go to two audiences at once, the workspace's group and the workspaces admin group,
/// through one <c>Clients.Groups(...)</c> call. These drive the handlers directly over a
/// <see cref="HubRecorder{THub}"/> the test owns, so <see cref="HubRecorder{THub}.Calls"/> holds only this
/// test's sends and shows the call's shape: one call naming both groups.
/// </summary>
public class RunSignalRHandlerTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task A_created_run_is_sent_to_its_workspace_and_the_workspaces_admin_group()
    {
        var (run, hub) = await SeedRunAndHub();

        await new RunCreatedSignalRHandler(Db, hub).Handle(new EntityCreated<Run>(run), Ct);

        var sent = AssertSentToWorkspaceAndAdmins(hub, run);
        Assert.Equal("RunCreated", sent.Method);
        Assert.Equal(run.Id, Assert.IsType<RunView>(sent.Arguments[0]).Id);
    }

    /// <summary>The broadcast run carries its plan and apply ids and its creator's and modifier's names, but not the plan and apply.</summary>
    [Fact]
    public async Task A_broadcast_run_carries_the_plan_and_apply_ids_but_not_the_plan_and_apply()
    {
        var (run, hub) = await SeedRunAndHub();
        var creator = TestData.User(name: "Run Creator");
        var modifier = TestData.User(name: "Run Modifier");
        await Seed(creator, modifier);
        run.CreatedById = creator.Id;
        run.ModifiedById = modifier.Id;
        var plan = TestData.Plan(run);
        var apply = TestData.Apply(run);
        // The run is tracked, so its creator and modifier are saved with the plan and apply.
        await Seed(plan, apply);

        await new RunCreatedSignalRHandler(Db, hub).Handle(new EntityCreated<Run>(run), Ct);

        var sent = Assert.IsType<RunView>(Assert.Single(hub.Calls).Arguments[0]);
        Assert.Equal((plan.Id, apply.Id), (sent.PlanId, sent.ApplyId));
        Assert.Equal(("Run Creator", "Run Modifier"), (sent.CreatedBy, sent.ModifiedBy));
        Assert.Null(sent.Plan);
        Assert.Null(sent.Apply);
    }

    [Fact]
    public async Task A_deleted_run_sends_its_id_to_its_workspace_and_the_workspaces_admin_group()
    {
        var (run, hub) = await SeedRunAndHub();

        await new RunDeletedSignalRHandler(hub).Handle(new EntityDeleted<Run>(run), Ct);

        var sent = AssertSentToWorkspaceAndAdmins(hub, run);
        Assert.Equal("RunDeleted", sent.Method);
        Assert.Equal(run.Id, sent.Argument);
    }

    /// <summary>The handler's one send: a single <c>Clients.Groups</c> call naming the workspace and the admins.</summary>
    private static HubCall AssertSentToWorkspaceAndAdmins(HubRecorder<ProjectHub> hub, Run run)
    {
        var sent = Assert.Single(hub.Calls);
        Assert.Equal(HubAudience.Groups, sent.Audience);
        Assert.Equal([run.WorkspaceId.ToString(), nameof(HubGroups.WorkspacesAdmin)], sent.Names);

        return sent;
    }

    private async Task<(Run Run, HubRecorder<ProjectHub> Hub)> SeedRunAndHub()
    {
        var project = TestData.Project();
        var directory = TestData.Directory(project);
        var workspace = TestData.Workspace(directory);
        var run = TestData.Run(workspace);
        await Seed(project, directory, workspace, run);

        return (run, new HubRecorder<ProjectHub>());
    }
}
