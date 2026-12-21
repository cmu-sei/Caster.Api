// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Data;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services.EnvironmentSets;
using Caster.Api.Domain.Services.ProjectGroups;
using Caster.Api.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Caster.Api.Domain.Services.Terraform;

/// <summary>The environment one Terraform command runs with.</summary>
public class TerraformEnvironment
{
    public Dictionary<string, string> Variables { get; init; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Why the environment cannot be used. A run must not start with a non-empty list:
    /// a provider missing its credential would fall back to whatever ambient credentials it finds.
    /// Names target names and sets only, never secret source names, as members read run output.
    /// </summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>
    /// Masks the run's secret values in its output. Settable, so a command that reattaches to a
    /// run started earlier can add the values that run was given.
    /// </summary>
    public OutputMasker Masker { get; set; } = OutputMasker.None;

    /// <summary>The variables whose values are secrets, by name.</summary>
    public IReadOnlySet<string> SecretNames { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// The Environment Sets that supplied the run, each with the target names it supplied, in
    /// the order applied. Names only, never values or secret sources.
    /// </summary>
    public IReadOnlyList<EnvironmentSetSource> Sources { get; init; } = [];

    public bool IsValid => Errors.Count == 0;

    /// <summary>
    /// One line naming the sets and what each supplied, for the start of a plan or apply's
    /// output, which is saved with the run. Null when no set supplied anything.
    /// </summary>
    public string DescribeSources() =>
        Sources.Count == 0
            ? null
            : "Environment Sets: " + string.Join("; ", Sources.Select(x => $"\"{x.SetName}\" ({string.Join(", ", x.TargetNames)})"));
}

/// <summary>An Environment Set and the target names it supplied to a run.</summary>
public record EnvironmentSetSource(string SetName, IReadOnlyList<string> TargetNames);

public interface ITerraformEnvironmentBuilder
{
    /// <summary>
    /// Builds the environment for a Terraform command in <paramref name="workspace"/>: the
    /// inherited and direct global variables, then the project's Environment Sets, which
    /// override same-named global ones, then Caster's own <c>TF_IN_AUTOMATION</c> and <c>TF_WORKSPACE</c>.
    /// </summary>
    /// <param name="baselineNames">
    /// API variables a run needs to work at all (a local process needs PATH and HOME),
    /// passed even when not inherited, unless they match a secret pattern.
    /// </param>
    /// <param name="includeTerraformVariables">
    /// False for commands that don't read the configuration's variables, such as an apply of a
    /// saved plan, which already holds them, or init and state commands. Their Terraform-variable
    /// entries are then neither passed nor checked, so one that isn't available doesn't block them.
    /// </param>
    Task<TerraformEnvironment> BuildAsync(Workspace workspace, IEnumerable<string> baselineNames, bool includeTerraformVariables = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// The names, never the values, of the environment variables a run in <paramref name="directoryId"/> gets: the
    /// global ones that reach runs, by the same rules as <see cref="BuildAsync"/>, and the environment-variable entries of
    /// the project's Environment Sets, its own and its groups'. Ordinal order.
    /// </summary>
    Task<IReadOnlyList<string>> GetVariableNamesAsync(Guid directoryId, CancellationToken cancellationToken = default);
}

/// <remarks>
/// Reads the sets through a context of its own, so building an environment never touches the
/// caller's change tracker, and resolving a Terraform service needs no database.
/// </remarks>
public class TerraformEnvironmentBuilder(
    IServiceScopeFactory scopeFactory,
    TerraformOptions options,
    IRegexService regexService,
    IApiEnvironment apiEnvironment,
    IEntryValues entryValues) : ITerraformEnvironmentBuilder
{
    private const string InAutomation = "TF_IN_AUTOMATION";
    private const string TerraformWorkspace = "TF_WORKSPACE";

    public async Task<TerraformEnvironment> BuildAsync(Workspace workspace, IEnumerable<string> baselineNames, bool includeTerraformVariables = true, CancellationToken cancellationToken = default)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [InAutomation] = "true"
        };

        AddGlobalVariables(variables, baselineNames);

        var errors = new List<string>();
        var secretValues = new List<string>();
        var secretNames = new HashSet<string>(StringComparer.Ordinal);
        var supplied = new List<EnvironmentSetSource>();

        var sets = await GetEnvironmentSets(workspace.Id, cancellationToken);
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var set in sets)
        {
            var targets = new List<string>();

            foreach (var entry in set.Entries.OrderBy(x => x.Kind).ThenBy(x => x.TargetName, StringComparer.Ordinal))
            {
                if (!includeTerraformVariables && entry.Kind == EnvironmentSetEntryKind.TerraformVariable)
                {
                    continue;
                }

                var described = $"{EnvironmentSetRules.Describe(entry)} (Environment Set \"{set.Name}\")";

                var nameError = EnvironmentSetRules.GetTargetNameError(entry.Kind, entry.TargetName);
                if (nameError is not null)
                {
                    errors.Add($"The {described} is not allowed: {nameError}");
                    continue;
                }

                var name = entry.EffectiveName;

                if (sources.TryGetValue(name, out var otherSet))
                {
                    errors.Add($"The {EnvironmentSetRules.Describe(entry)} is set by both Environment Set \"{otherSet}\" and \"{set.Name}\".");
                    continue;
                }

                sources[name] = set.Name;

                var value = entryValues.Resolve(entry);

                if (!value.IsAvailable)
                {
                    errors.Add($"The {described} can't be used: {value.Unavailable}");
                    continue;
                }

                variables[name] = value.Value;
                targets.Add(name);

                if (value.IsSecret)
                {
                    secretValues.Add(value.Value);
                    secretNames.Add(name);
                }
                else if (entryValues.IsSecret(entry))
                {
                    secretNames.Add(name);
                }
            }

            if (targets.Count > 0)
            {
                supplied.Add(new EnvironmentSetSource(set.Name, targets));
            }
        }

        // Last, so nothing inherited or set can point Terraform at another workspace.
        if (workspace.IsDefault)
        {
            variables.Remove(TerraformWorkspace);
        }
        else
        {
            variables[TerraformWorkspace] = workspace.Name;
        }

        return new TerraformEnvironment
        {
            Variables = variables,
            Errors = errors,
            Masker = new OutputMasker(secretValues, entryValues.MinimumMaskedLength),
            SecretNames = secretNames,
            Sources = supplied
        };
    }

    /// <summary>
    /// The API's own environment variables that never reach a run, even with InheritAll on or an
    /// Inherit pattern that matches them. Infrastructure connections hold the hypervisor
    /// credentials the inventory reads with; they reach runs only through Environment Sets.
    /// The Ai settings hold the model providers' API keys, which a run never needs.
    /// </summary>
    private static readonly string[] HeldBackPrefixes = ["Infrastructure__", "Infrastructure:", "Ai__", "Ai:"];

    /// <summary>Whether an API environment variable is kept out of runs. See <see cref="HeldBackPrefixes"/>.</summary>
    public static bool IsHeldBack(string name) =>
        HeldBackPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private void AddGlobalVariables(Dictionary<string, string> variables, IEnumerable<string> baselineNames)
    {
        var envVarOptions = options.EnvironmentVariables ?? new EnvironmentVariableOptions();
        var apiVariables = apiEnvironment.GetVariables();
        var inheritRegexes = regexService.GetEnvironmentVariableRegexes();
        var baseline = new HashSet<string>(baselineNames ?? [], StringComparer.Ordinal);

        foreach (var (key, value) in apiVariables)
        {
            if (string.IsNullOrEmpty(key) || regexService.IsSecretName(key) || IsHeldBack(key))
            {
                continue;
            }

            if (envVarOptions.InheritAll || baseline.Contains(key) || inheritRegexes.Any(x => x.IsMatch(key)))
            {
                variables[key] = value;
            }
        }

        foreach (var (key, value) in envVarOptions.Direct ?? [])
        {
            variables[key] = value;
        }
    }

    public async Task<IReadOnlyList<string>> GetVariableNamesAsync(Guid directoryId, CancellationToken cancellationToken = default)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        AddGlobalVariables(variables, []);
        var names = variables.Where(x => !string.IsNullOrWhiteSpace(x.Value)).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);

        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CasterContext>();
        var projectId = await dbContext.Directories
            .AsNoTracking()
            .Where(x => x.Id == directoryId)
            .Select(x => (Guid?)x.ProjectId)
            .FirstOrDefaultAsync(cancellationToken);

        // an entry a run would refuse is no variable it gets; a value that can't be read is still the name the run is
        // given, and the run says why it can't start
        var entries = projectId.HasValue ? (await GetProjectSets(dbContext, projectId.Value, cancellationToken)).SelectMany(x => x.Entries) : [];
        foreach (var entry in entries.Where(x => x.Kind == EnvironmentSetEntryKind.EnvironmentVariable))
        {
            if (EnvironmentSetRules.GetTargetNameError(entry.Kind, entry.TargetName) is null)
            {
                names.Add(entry.EffectiveName);
            }
        }

        return names.Order(StringComparer.Ordinal).ToArray();
    }

    private async Task<List<EnvironmentSet>> GetEnvironmentSets(Guid workspaceId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CasterContext>();

        var projectId = await dbContext.Workspaces
            .AsNoTracking()
            .Where(x => x.Id == workspaceId)
            .Select(x => (Guid?)x.Directory.ProjectId)
            .FirstOrDefaultAsync(cancellationToken);

        if (!projectId.HasValue)
        {
            return [];
        }

        return await GetProjectSets(dbContext, projectId.Value, cancellationToken);
    }

    private static async Task<List<EnvironmentSet>> GetProjectSets(CasterContext dbContext, Guid projectId, CancellationToken cancellationToken)
    {
        // The project's own sets and its group's, each once.
        var setIds = await dbContext.EffectiveSetAssignments()
            .Where(x => x.ProjectId == projectId)
            .Select(x => x.EnvironmentSetId)
            .Distinct()
            .ToListAsync(cancellationToken);

        return await dbContext.EnvironmentSets
            .AsNoTracking()
            .Where(x => setIds.Contains(x.Id))
            .Include(x => x.Entries)
            .OrderBy(x => x.Name)
            .ToListAsync(cancellationToken);
    }
}
