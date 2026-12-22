// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Data;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services.Inventory;
using Caster.Api.Domain.Services.Terraform;
using Caster.Api.Features.Inventory;
using Microsoft.EntityFrameworkCore;

namespace Caster.Api.Features.Designs;

/// <summary>
/// What a draft for a Directory may build on, by the rules its Terraform runs follow: the hypervisors runs have an
/// endpoint for and the provider variables they get, from the global settings and the project's Environment Sets, and
/// the inventory of the connections assigned to the project. Names only: no variable's value reaches a prompt.
/// </summary>
public class AiRunEnvironment(
    CasterContext dbContext,
    ITerraformEnvironmentBuilder environmentBuilder,
    ProjectInventoryConnections connections,
    IInventoryService inventoryService)
{
    private readonly Dictionary<Guid, IReadOnlyList<string>> _names = [];

    /// <summary>The hypervisors a run in the Directory has an endpoint for, in <see cref="Hypervisors.All"/> order.</summary>
    public async Task<string[]> HypervisorsAsync(Guid directoryId, CancellationToken cancellationToken) =>
        Hypervisors.Configured(await NamesAsync(directoryId, cancellationToken));

    /// <summary>The names of the provider variables a run in the Directory gets.</summary>
    public async Task<string[]> ProviderVariablesAsync(Guid directoryId, CancellationToken cancellationToken) =>
        Hypervisors.ProviderVariables(await NamesAsync(directoryId, cancellationToken));

    /// <summary>The inventory of the connections assigned to the Directory's project, for the caller.</summary>
    public async Task<AiInventory> InventoryAsync(Guid directoryId, IReadOnlyList<string> hypervisors, CancellationToken cancellationToken)
    {
        var projectId = await dbContext.Directories
            .AsNoTracking()
            .Where(d => d.Id == directoryId)
            .Select(d => d.ProjectId)
            .SingleAsync(cancellationToken);
        return await AiInventory.ForProject(connections, inventoryService, projectId, hypervisors, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> NamesAsync(Guid directoryId, CancellationToken cancellationToken)
    {
        if (!_names.TryGetValue(directoryId, out var names))
            _names[directoryId] = names = await environmentBuilder.GetVariableNamesAsync(directoryId, cancellationToken);
        return names;
    }
}
