// Copyright 2021 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using Caster.Api.Data;
using Caster.Api.Domain.Services.ProjectGroups;
using Caster.Api.Domain.Events;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services;
using Caster.Api.Domain.Services.Topology;
using Caster.Api.Infrastructure.Options;
using Caster.Api.Infrastructure.Serialization;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Caster.Api.Features.Runs.EventHandlers
{
    public class RunAddedHandler : INotificationHandler<RunAdded>
    {
        private readonly CasterContext _db;
        private readonly DbContextOptions<CasterContext> _dbOptions;
        private readonly ILogger<RunAddedHandler> _logger;
        private readonly ITerraformService _terraformService;
        private readonly TerraformOptions _options;
        private readonly ILockService _lockService;
        private readonly IOutputService _outputService;
        private readonly IMediator _mediator;

        private System.Timers.Timer _timer;
        private Domain.Models.Plan _plan;
        private bool _timerComplete = false;
        private Output _output = null;

        const string AZURERM_RESOURCE_GROUP = "azurerm_resource_group";
        const string AZURERM = "azurerm";
        const string RESOURCE_GROUP_NAME = "resource_group_name";

        public RunAddedHandler(
            CasterContext db,
            DbContextOptions<CasterContext> dbOptions,
            ILogger<RunAddedHandler> logger,
            ITerraformService terraformService,
            TerraformOptions options,
            ILockService lockService,
            IOutputService outputService,
            IMediator mediator)
        {
            _db = db;
            _dbOptions = dbOptions;
            _logger = logger;
            _terraformService = terraformService;
            _options = options;
            _lockService = lockService;
            _outputService = outputService;
            _mediator = mediator;
        }

        public async Task Handle(RunAdded notification, CancellationToken cancellationToken)
        {
            var run = await _db.Runs
                .Include(r => r.Workspace)
                    .ThenInclude(w => w.Directory)
                .Include(r => r.Workspace)
                    .ThenInclude(w => w.Host)
                .Include(r => r.Plan)
                .SingleOrDefaultAsync(x => x.Id == notification.RunId);

            try
            {
                var isError = await DoWork(run);

                _plan.Output = _output.Content;
                _plan.Status = !isError ? PlanStatus.Planned : PlanStatus.Failed;
                run.Status = !isError ? RunStatus.Planned : RunStatus.Failed;

                _output.SetCompleted();
                await _db.SaveChangesAsync();
                _outputService.RemoveOutput(_plan.Id);
                await _mediator.Publish(new RunUpdated(run.Id));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error in {nameof(RunAddedHandler)}.Handle");
                run.Status = Domain.Models.RunStatus.Failed;
                await _db.SaveChangesAsync();
                await _mediator.Publish(new RunUpdated(run.Id));
            }
        }

        private async Task<bool> DoWork(Domain.Models.Run run)
        {
            var projectId = run.Workspace.Directory.ProjectId;
            var dynamicHost = run.Workspace.DynamicHost;

            Host host = null;

            _plan = await CreatePlan(run);

            var workspace = run.Workspace;
            var workingDir = workspace.GetPath(_options.RootWorkingDirectory);

            if (_plan.Status == PlanStatus.Queued)
            {
                var files = await _db.GetWorkspaceFiles(workspace, workspace.Directory);

                if (dynamicHost)
                {
                    host = await SelectHost(workspace, projectId);

                    if (host == null)
                    {
                        _output.AddLine("No Host could be found to use for this Plan");
                        return true;
                    }
                    else
                    {
                        _output.AddLine($"Attempting to use Host {host.Name} for this Plan");
                    }

                    files.Add(host.GetHostFile());
                }

                await workspace.PrepareFileSystem(workingDir, files);

                _plan.Status = PlanStatus.Initializing;
                await _db.SaveChangesAsync();
            }

            if (_terraformService.EnableOutputTimer)
            {
                _timer = new System.Timers.Timer(_options.OutputSaveInterval);
                _timer.Elapsed += OnTimedEvent;
                _timer.Start();
            }

            bool isError = false;
            string initOutput = string.Empty;

            if (_plan.Status == PlanStatus.Initializing)
            {
                // Init
                var initResult = await _terraformService.InitializeWorkspace(workspace, OutputHandler);
                initOutput = initResult.Output;
                isError = initResult.IsError;

                if (!isError)
                {
                    _plan.Status = PlanStatus.PrePlanning;
                    _plan.Output = initOutput;
                    await _db.SaveChangesAsync();
                }
            }
            else
            {
                initOutput = _plan.Output;
                _output.SetContent(_plan.Output ?? string.Empty);
            }

            if (!isError)
            {
                if (_plan.Status == PlanStatus.PrePlanning)
                {
                    if (run.IsDestroy && (run.Targets == null || !run.Targets.Any()) && initOutput.Contains(AZURERM))
                    {
                        await HandleAzureDestroy(workspace, workingDir);
                    }

                    _plan.Status = PlanStatus.Planning;
                    _plan.Output = _output.Content;
                    await _db.SaveChangesAsync();
                }

                // Plan, and keep its JSON for the host allocation and topology below
                var writePlanJson = dynamicHost || _options.GenerateTopology;
                var planResult = await _terraformService.Plan(workspace, run.IsDestroy, run.Targets, run.ReplaceAddresses, _plan.Status == PlanStatus.PostPlanning, OutputHandler, async (string output) =>
                {
                    _plan.Status = PlanStatus.PostPlanning;
                    _plan.Output = output;
                    await _db.SaveChangesAsync();
                }, writePlanJson);

                isError = planResult.IsError;
            }

            lock (_plan)
            {
                _timerComplete = true;
                _timer?.Stop();
            }

            TerraformResult showResult = null;

            // A failed plan has nothing to allocate, and reading its JSON would replace its error.
            if (dynamicHost && !isError)
            {
                // A resumed run didn't select its host in this call: its plan was made for the host
                // written into its host file when it was queued, which may no longer be the least used.
                host ??= workspace.HostId.HasValue ? workspace.Host : await HostOfPlan(workingDir, projectId);

                if (host == null)
                {
                    _output.AddLine("Could not tell which Host this Plan was made for");
                    return true;
                }

                var result = showResult = await _terraformService.GetPlanJson(workspace);
                isError = result.IsError;

                if (!isError)
                {
                    var planOutput = JsonSerializer.Deserialize<PlanOutput>(result.Output, DefaultJsonSettings.Settings);
                    var addedMachines = planOutput.GetAddedMachines();

                    var hostLock = _lockService.GetHostLock(host.Id);

                    lock (hostLock)
                    {
                        var existingMachines = _db.HostMachines.Where(x => x.HostId == host.Id).ToList();
                        var addedCount = addedMachines.Count();

                        if (addedCount + existingMachines.Count < host.MaximumMachines)
                        {
                            List<HostMachine> newMachines = new List<HostMachine>();

                            foreach (var addedMachine in addedMachines)
                            {
                                var name = addedMachine.Address;

                                if (existingMachines.Any(m => m.WorkspaceId == workspace.Id && m.Name == name))
                                    continue;

                                newMachines.Add(new HostMachine
                                {
                                    HostId = host.Id,
                                    WorkspaceId = workspace.Id,
                                    Name = name
                                });
                            }

                            _db.HostMachines.AddRange(newMachines);
                            workspace.HostId = host.Id;
                            _db.SaveChanges();

                            _output.AddLine($"Allocated {addedCount} new machines to Host {host.Name}");
                        }
                        else
                        {
                            _output.AddLine($"{addedCount} new machines exceeds the maximum assigned to Host {host.Name}");
                            isError = true;
                        }
                    }
                }
            }

            if (!isError && _options.GenerateTopology)
            {
                await ReadTopology(workspace, showResult);
            }

            return isError;
        }

        /// <summary>
        /// Best effort: a topology that cannot be read is one output line, never
        /// a failed plan. Reuses the dynamic host step's plan JSON when there
        /// is one.
        /// </summary>
        private async Task ReadTopology(Workspace workspace, TerraformResult showResult)
        {
            try
            {
                showResult ??= await _terraformService.GetPlanJson(workspace);

                if (showResult.IsError)
                {
                    _output.AddLine("Topology unavailable: terraform show did not succeed.");
                    return;
                }

                var topology = PlanTopologyParser.Parse(showResult.Output, _options.Topology);
                _plan.Topology = JsonSerializer.Serialize(topology, DefaultJsonSettings.Settings);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the topology of plan {PlanId}.", _plan.Id);
                _output.AddLine($"Topology unavailable: {ex.Message}");
                return;
            }

            // Only the latest plan's topology is ever read, so drop the older
            // copies. Left behind, they cost space and nothing else.
            try
            {
                await _db.Plans
                    .Where(x => x.Run.WorkspaceId == workspace.Id && x.Id != _plan.Id && x.Topology != null)
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.Topology, (string)null));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not clear the older topologies of workspace {WorkspaceId}.", workspace.Id);
            }
        }

        /// <summary>
        /// The host named in the plan's host file, if exactly one of the project's hosts has its name and
        /// datastore.
        /// </summary>
        private async Task<Host> HostOfPlan(string workingDir, Guid projectId)
        {
            // Read through WorkspaceFolder: the run's Terraform could have left a link in place of the file. It
            // could have rewritten it too, so a repeated or odd line makes the host unknown rather than failing.
            var text = await WorkspaceFolder.ReadAllTextAsync(workingDir, Host.HostFileName);

            if (text is null)
            {
                return null;
            }

            var values = text.Split('\n')
                .Select(x => x.Split('=', 2))
                .Where(x => x.Length == 2)
                .GroupBy(x => x[0].Trim(), StringComparer.Ordinal)
                .Where(x => x.Count() == 1)
                .ToDictionary(x => x.Key, x => x.Single()[1].Trim().Trim('"'), StringComparer.Ordinal);

            if (!values.TryGetValue("vsphere_host_name", out var name) || !values.TryGetValue("vsphere_datastore", out var datastore))
            {
                return null;
            }

            var hosts = await _db.ProjectHosts(projectId)
                .Where(h => h.Name == name && h.Datastore == datastore)
                .Take(2)
                .ToListAsync();

            return hosts.Count == 1 ? hosts[0] : null;
        }

        /// <summary>The workspace's host if it has one, else the least used enabled host of its project and the project's group.</summary>
        private async Task<Host> SelectHost(Workspace workspace, Guid projectId)
        {
            if (workspace.HostId.HasValue)
            {
                return workspace.Host;
            }

            // multiply by 1.0 to cast as double
            return await _db.ProjectHosts(projectId)
                .Where(h => h.Enabled && !h.Development)
                .OrderBy(h => (h.Machines.Count * 1.0 / h.MaximumMachines * 1.0) * 100.0).FirstOrDefaultAsync();
        }

        private async Task<Domain.Models.Plan> CreatePlan(Domain.Models.Run run)
        {
            Plan plan;

            if (run.Plan != null)
            {
                plan = run.Plan;
            }
            else
            {
                plan = new Domain.Models.Plan
                {
                    RunId = run.Id,
                    Status = Domain.Models.PlanStatus.Queued
                };

                run.Plan = plan;
                run.Status = Domain.Models.RunStatus.Planning;

                _db.Add(plan);
                await _db.SaveChangesAsync();
                await _mediator.Publish(new RunUpdated(run.Id));
            }

            _output = _outputService.GetOrAddOutput(plan.Id);

            return plan;
        }

        private void OutputHandler(string data)
        {
            if (data is not null && _output is not null)
            {
                _output.AddLine(data);
            }
        }

        private void OnTimedEvent(Object source, ElapsedEventArgs e)
        {
            lock (_plan)
            {
                _timer.Stop();

                if (_timerComplete)
                {
                    return;
                }

                try
                {
                    using (var dbContext = new CasterContext(_dbOptions))
                    {
                        // Only update the Output field
                        dbContext.Plans.Attach(_plan);
                        _plan.Output = _output.Content;
                        dbContext.SaveChanges();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in Timer");
                }
                finally
                {
                    _timer.Start();
                }
            }
        }

        /// <summary>
        /// Attempts to mitigate common issues with destroying Azure workspaces.
        /// If previous destroys failed, remove from the state any resources that exist within an
        /// azurerm_resource_group managed by this workspace. They will be destroyed implicitly when destroying the workspace and
        /// can avoid errors with destroying those resources directly.
        /// </summary>
        /// <param name="workspace">The terraform Workspace to operate on</param>
        /// <param name="workingDirectory">The location of the Workspace's current working directory</param>
        /// <returns></returns>
        private async Task HandleAzureDestroy(Workspace workspace, string workingDirectory)
        {
            try
            {
                if (!workspace.AzureDestroyFailureThreshold.HasValue)
                    return;

                var recentRuns = await _db.Runs
                               .Where(x => x.WorkspaceId == workspace.Id)
                               .OrderByDescending(x => x.CreatedAt)
                               .Skip(1)
                               .Take(workspace.AzureDestroyFailureThreshold.Value)
                               .ToListAsync();

                if (recentRuns.Count == workspace.AzureDestroyFailureThreshold.Value &&
                    recentRuns.Where(x => x.Status == RunStatus.Failed && x.IsDestroy).ToList().Count == workspace.AzureDestroyFailureThreshold.Value)
                {
                    var resources = workspace.GetState().GetResources();

                    if (resources.Any(x => x.Type == AZURERM_RESOURCE_GROUP))
                    {
                        List<string> resourceGroupNames = resources
                            .Where(x => x.Type == AZURERM_RESOURCE_GROUP)
                            .Select(x => x.Name)
                            .ToList();

                        List<string> targetAddresses = new List<string>();
                        var targetResources = resources.Where(x => x.Type.StartsWith(AZURERM) && x.Type != AZURERM_RESOURCE_GROUP).ToArray();

                        // find resources that reside in a resource group managed by this workspace
                        foreach (var targetResource in targetResources)
                        {
                            JsonElement resourceGroup;
                            if (targetResource.Attributes.TryGetProperty(RESOURCE_GROUP_NAME, out resourceGroup))
                            {
                                if (resourceGroup.ValueKind == JsonValueKind.String && resourceGroupNames.Contains(resourceGroup.ToString()))
                                {
                                    targetAddresses.Add(targetResource.Address);
                                }
                            }
                        }

                        await _terraformService.RemoveResourcesAsync(workspace, targetAddresses.ToArray());

                        _output.AddLine("");
                        _output.AddLine($"Azure workspace errors detected. Removed the following resources from state to attempt to recover:");

                        foreach (var targetAddress in targetAddresses)
                        {
                            _output.AddLine(targetAddress);
                        }

                        _output.AddLine("");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking azure destroy state. No changes were made.");
            }
        }
    }
}
