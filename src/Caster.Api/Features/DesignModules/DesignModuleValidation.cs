// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Data;
using Caster.Api.Domain.Services.ModuleScopes;
using Caster.Api.Infrastructure.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Caster.Api.Features.DesignModules;

public static class DesignModuleValidation
{
    // Terraform block labels, such as a module instance name.
    public const string TerraformNamePattern = "^[a-zA-Z_][a-zA-Z0-9_-]*$";
    public const string TerraformNameMessage =
        "Name must start with a letter or underscore and contain only letters, digits, underscores and dashes";

    /// <summary>
    /// Refuses a Module outside the Module Scopes of the Design's project, which limit the modules it may use.
    /// </summary>
    public static async Task EnsureModuleAllowed(
        CasterContext dbContext,
        IModuleAccessService moduleAccess,
        Guid designId,
        Guid moduleId,
        CancellationToken cancellationToken)
    {
        var projectId = await dbContext.Designs
            .Where(x => x.Id == designId)
            .Select(x => x.Directory.ProjectId)
            .SingleAsync(cancellationToken);

        EnsureModuleAllowed(await moduleAccess.ForProject(projectId, cancellationToken), await ModulePath(dbContext, moduleId, cancellationToken), nameof(DesignModuleFields.ModuleId));
    }

    public static Task<string> ModulePath(CasterContext dbContext, Guid moduleId, CancellationToken cancellationToken) =>
        dbContext.Modules.Where(x => x.Id == moduleId).Select(x => x.Path).SingleAsync(cancellationToken);

    /// <summary>
    /// The same for a Design that is not saved yet, reported against <paramref name="field"/> of the request.
    /// </summary>
    public static void EnsureModuleAllowed(ModuleAccess access, string path, string field)
    {
        if (!access.Allows(path))
        {
            throw new ValidationException(new Dictionary<string, string[]>
            {
                [field] = [$"The module '{path}' is outside the Module Scopes of this project, which limit the modules it may use."]
            });
        }
    }

    /// <summary>
    /// A Design is turned straight into a Workspace file, so a DesignModule must have a
    /// name unique in its Design, name an existing version and give every required
    /// variable a value. Checked against the
    /// values as they will be saved, since Edit and AddOrUpdateValues only send changes.
    /// </summary>
    public static async Task EnsureComplete(CasterContext dbContext, Domain.Models.DesignModule designModule, CancellationToken cancellationToken)
    {
        // Each module becomes a block in the same generated file, where a repeated
        // name is a duplicate module error.
        var nameTaken = await dbContext.DesignModules
            .AnyAsync(m => m.DesignId == designModule.DesignId &&
                           m.Id != designModule.Id &&
                           m.Name == designModule.Name, cancellationToken);

        if (nameTaken)
        {
            throw new ValidationException(new Dictionary<string, string[]>
            {
                [nameof(designModule.Name)] = [$"This design already has a module named '{designModule.Name}'"]
            });
        }

        var version = await dbContext.ModuleVersions
            .Where(v => v.ModuleId == designModule.ModuleId && v.Name == designModule.ModuleVersion)
            .FirstOrDefaultAsync(cancellationToken);

        if (version == null)
        {
            throw new ValidationException(new Dictionary<string, string[]>
            {
                [nameof(designModule.ModuleVersion)] = [$"Module version '{designModule.ModuleVersion}' does not exist"]
            });
        }

        var missing = version.MissingRequiredVariables(designModule.Values);

        if (missing.Length > 0)
        {
            throw new ValidationException(new Dictionary<string, string[]>
            {
                [nameof(designModule.Values)] = [$"Required values are missing: {string.Join(", ", missing)}"]
            });
        }

        if (designModule.Enabled &&
            await dbContext.Designs.AnyAsync(d => d.Id == designModule.DesignId && d.Enabled, cancellationToken))
        {
            EnsureNoPlaceholders([designModule], "Disable the design or the module first, or");
        }
    }

    /// <summary>
    /// What an enabled Design writes into its Workspaces goes to Terraform as is, so none of
    /// its enabled modules may still hold a placeholder.
    /// </summary>
    public static async Task EnsureNoPlaceholders(CasterContext dbContext, System.Guid designId, CancellationToken cancellationToken)
    {
        var modules = await dbContext.DesignModules
            .Where(m => m.DesignId == designId && m.Enabled)
            .ToListAsync(cancellationToken);

        EnsureNoPlaceholders(modules, "Before enabling,");
    }

    public static void EnsureNoPlaceholders(IEnumerable<Domain.Models.DesignModule> modules, string advice)
    {
        var unfinished = modules
            .Select(m => (m.Name, Variables: Domain.Models.Placeholders.In(m.Values)))
            .Where(m => m.Variables.Length > 0)
            .OrderBy(m => m.Name)
            .Select(m => $"{m.Name} ({string.Join(", ", m.Variables)})")
            .ToArray();

        if (unfinished.Length > 0)
        {
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["Values"] = [$"{advice} replace the placeholder values in {string.Join("; ", unfinished)}"]
            });
        }
    }
}
