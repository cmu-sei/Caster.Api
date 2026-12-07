// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Threading.Tasks;
using Caster.Api.Domain.Events;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services;
using Caster.Api.Features.Runs.EventHandlers;
using Caster.Api.Infrastructure.Options;
using Caster.Api.Tests.Support;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Caster.Api.Tests.Features.Runs.EventHandlers;

/// <summary>
/// A dynamic-host plan: its JSON is read for the host allocation only when the plan succeeded, and a
/// resumed plan selects its host again.
/// </summary>
public class RunAddedHandlerTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    private readonly ITerraformService _terraform = Substitute.For<ITerraformService>();

    private async Task<(Run Run, Workspace Workspace)> SeedDynamicHostRun(PlanStatus? planStatus = null)
    {
        var project = TestData.Project();
        var directory = TestData.Directory(project);
        var workspace = TestData.Workspace(directory);
        workspace.DynamicHost = true;
        var host = TestData.Host();
        host.ProjectId = project.Id;
        var run = TestData.Run(workspace, planStatus is null ? RunStatus.Queued : RunStatus.Planning);
        await Seed(project, directory, workspace, host, run);

        if (planStatus is { } status)
        {
            await Seed(TestData.Plan(run, status, output: "earlier output"));
        }

        return (run, workspace);
    }

    private Task Handle(Run run) =>
        new RunAddedHandler(Db, null, Substitute.For<ILogger<RunAddedHandler>>(), _terraform,
                new TerraformOptions { RootWorkingDirectory = TestConfiguration.TerraformRootWorkingDirectory, GenerateTopology = false },
                new LockService(), new OutputService(), Substitute.For<IMediator>())
            .Handle(new RunAdded { RunId = run.Id, WorkspaceId = run.WorkspaceId }, Ct);

    [Fact]
    public async Task A_failed_plan_is_not_read_for_allocation_and_stays_failed()
    {
        var (run, _) = await SeedDynamicHostRun();
        _terraform.InitializeWorkspace(default, default).ReturnsForAnyArgs(new TerraformResult { ExitCode = 0, Output = "" });
        _terraform.Plan(default, default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(new TerraformResult { ExitCode = 1, Output = "Error: bad config" });
        _terraform.GetPlanJson(default).ReturnsForAnyArgs(new TerraformResult { ExitCode = 0, Output = """{"resource_changes":[]}""" });

        await Handle(run);

        await _terraform.DidNotReceiveWithAnyArgs().GetPlanJson(default);
        Assert.Equal(RunStatus.Failed, await ReadBack(db => db.Runs.Where(x => x.Id == run.Id).Select(x => x.Status).SingleAsync(Ct)));
    }

    [Fact]
    public async Task A_resumed_plan_selects_its_host_for_allocation()
    {
        var (run, _) = await SeedDynamicHostRun(PlanStatus.PostPlanning);
        _terraform.Plan(default, default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(new TerraformResult { ExitCode = 0, Output = "" });
        _terraform.GetPlanJson(default).ReturnsForAnyArgs(new TerraformResult { ExitCode = 0, Output = """{"resource_changes":[]}""" });

        await Handle(run);

        await _terraform.ReceivedWithAnyArgs(1).GetPlanJson(default);
        Assert.Equal(RunStatus.Planned, await ReadBack(db => db.Runs.Where(x => x.Id == run.Id).Select(x => x.Status).SingleAsync(Ct)));
    }
}
