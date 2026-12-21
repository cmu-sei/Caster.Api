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

    /// <summary>
    /// The plan was made with the host file written when the run was queued. Another host may have become
    /// the least used since; allocation goes to the plan's host, not to whichever is least used now.
    /// </summary>
    [Fact]
    public async Task A_resumed_plan_allocates_to_the_host_its_plan_was_made_for()
    {
        var (run, workspace) = await SeedDynamicHostRun(PlanStatus.PostPlanning);
        var planned = await Db.Hosts.SingleAsync(x => x.ProjectId == workspace.Directory.ProjectId, Ct);
        var other = TestData.Host("other-host");
        other.ProjectId = planned.ProjectId;
        var busy = TestData.Workspace(workspace.Directory, "busy");
        await Seed(other, busy, new HostMachine { Id = Guid.NewGuid(), HostId = planned.Id, WorkspaceId = busy.Id, Name = "vm" });
        WriteHostFile(workspace, planned);
        Planned(new TerraformResult { ExitCode = 0, Output = "" });

        await Handle(run);

        Assert.Equal(RunStatus.Planned, await RunStatusOf(run));
        Assert.Equal(planned.Id, await ReadBack(db => db.Workspaces.Where(x => x.Id == workspace.Id).Select(x => x.HostId).SingleAsync(Ct)));
    }

    [Fact]
    public async Task A_resumed_plan_whose_host_cannot_be_told_fails()
    {
        var (run, _) = await SeedDynamicHostRun(PlanStatus.PostPlanning);
        Planned(new TerraformResult { ExitCode = 0, Output = "" });

        await Handle(run);

        await _terraform.DidNotReceiveWithAnyArgs().GetPlanJson(default);
        Assert.Equal(RunStatus.Failed, await RunStatusOf(run));
    }

    /// <summary>
    /// The run's Terraform can replace its host file. A link, which could point at another workspace's, or a
    /// file naming a key twice, leaves the host unknown: the plan fails rather than allocating somewhere else.
    /// </summary>
    [Theory]
    [InlineData("link")]
    [InlineData("repeated key")]
    public async Task A_resumed_plan_whose_host_file_was_tampered_with_fails(string tampering)
    {
        var (run, workspace) = await SeedDynamicHostRun(PlanStatus.PostPlanning);
        var planned = await Db.Hosts.SingleAsync(x => x.ProjectId == workspace.Directory.ProjectId, Ct);
        var workingDir = workspace.GetPath(TestConfiguration.TerraformRootWorkingDirectory);
        System.IO.Directory.CreateDirectory(workingDir);
        var hostFile = System.IO.Path.Combine(workingDir, Host.HostFileName);
        var content = planned.GetHostFile().Content;

        if (tampering == "link")
        {
            var elsewhere = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"host-{System.Guid.NewGuid()}.tfvars");
            System.IO.File.WriteAllText(elsewhere, content);
            System.IO.File.CreateSymbolicLink(hostFile, elsewhere);
        }
        else
        {
            System.IO.File.WriteAllText(hostFile, content + "\nvsphere_host_name = \"other-host\"");
        }

        Planned(new TerraformResult { ExitCode = 0, Output = "" });

        await Handle(run);

        await _terraform.DidNotReceiveWithAnyArgs().GetPlanJson(default);
        Assert.Equal(RunStatus.Failed, await RunStatusOf(run));
    }

    private void Planned(TerraformResult result)
    {
        _terraform.Plan(default, default, default, default, default, default, default, default).ReturnsForAnyArgs(result);
        _terraform.GetPlanJson(default).ReturnsForAnyArgs(new TerraformResult { ExitCode = 0, Output = """{"resource_changes":[]}""" });
    }

    private static void WriteHostFile(Workspace workspace, Host host)
    {
        var workingDir = workspace.GetPath(TestConfiguration.TerraformRootWorkingDirectory);
        System.IO.Directory.CreateDirectory(workingDir);
        var file = host.GetHostFile();
        System.IO.File.WriteAllText(System.IO.Path.Combine(workingDir, file.Name), file.Content);
    }

    private Task<RunStatus> RunStatusOf(Run run) =>
        ReadBack(db => db.Runs.Where(x => x.Id == run.Id).Select(x => x.Status).SingleAsync(Ct));
}
