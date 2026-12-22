// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Data;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services;
using Caster.Api.Domain.Services.Inventory;
using Caster.Api.Domain.Services.Modules;
using Caster.Api.Domain.Services.ModuleScopes;
using Caster.Api.Features.Designs;
using Caster.Api.Features.Shared;
using Caster.Api.Features.Shared.Services;
using Caster.Api.Infrastructure.Authorization;
using Caster.Api.Infrastructure.Exceptions;
using Caster.Api.Infrastructure.Extensions;
using Caster.Api.Infrastructure.Options;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Caster.Api.Features.Files;

public class DraftWithAi
{
    [DataContract(Name = "DraftTerraformWithAiCommand")]
    public record Command : IRequest<AiTerraformDraft>
    {
        [JsonIgnore]
        public Guid DirectoryId { get; set; }

        /// <summary>
        /// What the Terraform should do, in the designer's words.
        /// </summary>
        [DataMember]
        public string Prompt { get; init; }

        /// <summary>
        /// The Directory's file the designer has open, which the draft changes first. Empty to draft for the whole Directory.
        /// </summary>
        [DataMember]
        public Guid? FileId { get; init; }

        /// <summary>
        /// Hypervisors the Terraform builds on: Proxmox, vSphere or both, which picks the inventory the draft is grounded in.
        /// Empty means the ones the Directory's files already use, or else every hypervisor configured for Terraform runs.
        /// </summary>
        [DataMember]
        public string[] Hypervisors { get; init; } = [];
    }

    public class Validator : AbstractValidator<Command>
    {
        public Validator(IValidationService validationService)
        {
            RuleFor(x => x.DirectoryId).DirectoryExists(validationService);
            RuleFor(x => x.Prompt).NotEmpty().MaximumLength(8000);
            RuleForEach(x => x.Hypervisors)
                .Must(h => Domain.Models.Hypervisors.All.Contains(h?.Trim(), StringComparer.OrdinalIgnoreCase))
                .WithMessage($"Hypervisor must be one of {string.Join(", ", Domain.Models.Hypervisors.All)}.");
        }
    }

    public class Handler(ICasterAuthorizationService authorizationService, CasterContext dbContext, IAiModelClient aiModelClient, AiOptions aiOptions, TerraformOptions terraformOptions, AiRunEnvironment runEnvironment, IModuleAccessService moduleAccess, IAiTaskContext aiTask) : BaseHandler<Command, AiTerraformDraft>
    {
        public override async Task<bool> Authorize(Command request, CancellationToken cancellationToken) =>
            await authorizationService.Authorize<Directory>(request.DirectoryId, [SystemPermission.EditProjects], [ProjectPermission.EditProject], cancellationToken)
            // the model is sent the Directory's files and the answer returns them, so the caller must be able to read them by hand
            && await authorizationService.Authorize<Directory>(request.DirectoryId, [SystemPermission.ViewProjects], [ProjectPermission.ViewProject], cancellationToken)
            && await authorizationService.Authorize([SystemPermission.UseAI], cancellationToken);

        public override Task<AiTerraformDraft> HandleRequest(Command request, CancellationToken cancellationToken)
        {
            aiTask.Use(AiTasks.Terraform, request.DirectoryId);
            return new Drafter(dbContext, aiModelClient, aiOptions, terraformOptions, runEnvironment, moduleAccess)
                .Draft(request.DirectoryId, request.Prompt, request.FileId, request.Hypervisors, expected: null, cancellationToken);
        }
    }

    /// <summary>
    /// Drafts Terraform for a Directory from a request in words, which the free-text and brief routes both build.
    /// </summary>
    public class Drafter(CasterContext dbContext, IAiModelClient aiModelClient, AiOptions aiOptions, TerraformOptions terraformOptions, AiRunEnvironment runEnvironment, IModuleAccessService moduleAccess)
    {
        public async Task<AiTerraformDraft> Draft(Guid directoryId, string prompt, Guid? fileId, IReadOnlyList<string> requestedHypervisors, AiTopologyExpectations expected, CancellationToken cancellationToken)
        {
            if (!aiOptions.Enabled)
                throw new ConflictException("AI drafting is not enabled on this server.");

            var files = await LoadContextFiles(directoryId, cancellationToken);
            AiContextFile focus = null;
            if (fileId.HasValue)
            {
                focus = files.SingleOrDefault(f => f.Id == fileId.Value && f.Editable)
                    ?? throw new ConflictException("The file to change must belong to this Directory, not a parent or a workspace.");
            }
            if (files.Sum(f => f.Content?.Length ?? 0) > AiTerraformDraftBuilder.MaxContextCharacters)
                throw new ConflictException("This Directory and its parents hold too much Terraform to send in one draft. Draft from a smaller Directory.");

            var warnings = new List<string>();
            var configured = await runEnvironment.HypervisorsAsync(directoryId, cancellationToken);
            var hypervisors = ResolveHypervisors(files, configured, requestedHypervisors, warnings);
            var inventory = await runEnvironment.InventoryAsync(directoryId, hypervisors, cancellationToken);
            var catalog = await LoadCatalog(directoryId, hypervisors, cancellationToken);
            var input = await aiModelClient.InvokeToolAsync(
                AiTerraformDraftBuilder.BuildSystemPrompt(catalog, inventory.BuildPromptSection(), await runEnvironment.ProviderVariablesAsync(directoryId, cancellationToken)),
                AiTerraformDraftBuilder.BuildUserPrompt(prompt, files, await LoadDesigns(directoryId, cancellationToken), focus),
                AiTerraformDraftBuilder.ToolName,
                AiTerraformDraftBuilder.ToolDescription,
                AiTerraformDraftBuilder.BuildToolSchema(),
                cancellationToken);

            var draft = AiTerraformDraftBuilder.Review(input, files, inventory, hypervisors, expected);
            draft.Warnings.InsertRange(0, warnings);
            if (inventory.Grounding.Connections.Any(c => c.Truncated))
                draft.Warnings.Add("The inventory was too large to show the model in full, so it may not have seen every template or network.");
            return draft;
        }

        // the request's hypervisors, else the ones the Directory's Terraform uses, else the configured ones
        private static string[] ResolveHypervisors(IReadOnlyList<AiContextFile> files, string[] configured, IReadOnlyList<string> requested, List<string> warnings)
        {
            if (requested?.Count > 0)
                return AiDesignDraftBuilder.ResolveHypervisors(configured, requested, warnings);

            var used = AiTerraformReferences.DetectHypervisors(files.Select(f => f.Content));
            if (used.Length > 0)
                return used;

            return configured.Length > 0 ? configured : null;
        }

        // what a workspace of the Directory is built from: its own files and every parent's, but no workspace's
        private async Task<List<AiContextFile>> LoadContextFiles(Guid directoryId, CancellationToken cancellationToken)
        {
            var directory = await dbContext.Directories.AsNoTracking().SingleAsync(d => d.Id == directoryId, cancellationToken);
            var pathIds = directory.PathIds();
            var files = await dbContext.Files
                .AsNoTracking()
                .Where(f => pathIds.Contains(f.DirectoryId) && f.WorkspaceId == null)
                .Select(f => new AiContextFile(f.Id, f.Name, f.Content, f.Directory.Name, f.DirectoryId == directoryId))
                .ToListAsync(cancellationToken);
            // a file that sets a credential is shown without its value, so it cannot be replaced: the placeholder would overwrite it
            return files.Select(f => f.Editable && AiTerraformDraftBuilder.HoldsLiteralSecret(f.Content) ? f with { Editable = false, ReadOnlyReason = "sets a credential" } : f).ToList();
        }

        // the modules Terraform runs can download, as the Design draft offers them: those that build on one of the draft's
        // hypervisors, or on any. With no hypervisor known, every module.
        private async Task<List<AiCatalogModule>> LoadCatalog(Guid directoryId, string[] hypervisors, CancellationToken cancellationToken)
        {
            var modules = await dbContext.Modules
                .Include(m => m.Versions)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            // only what the project may use: another organization's modules are not named to the model, or by it
            var projectId = await dbContext.Directories.Where(d => d.Id == directoryId).Select(d => d.ProjectId).SingleAsync(cancellationToken);
            var access = await moduleAccess.ForProject(projectId, cancellationToken);
            modules = modules.Where(m => access.Allows(m.Path)).ToList();

            // Modules that match no configured source came from the legacy Gitlab group.
            var fallbackSource = terraformOptions.GitlabGroupId.HasValue ? ModuleRepositoryDispatcher.GitlabSourceName : null;
            return AiDesignDraftBuilder.SelectCatalog(modules, terraformOptions.ModuleSources, fallbackSource, hypervisors);
        }

        private async Task<List<string>> LoadDesigns(Guid directoryId, CancellationToken cancellationToken)
        {
            var directory = await dbContext.Directories.AsNoTracking().SingleAsync(d => d.Id == directoryId, cancellationToken);
            var pathIds = directory.PathIds();
            var designs = await dbContext.Designs
                .AsNoTracking()
                .Include(d => d.Modules).ThenInclude(m => m.Module)
                .Where(d => d.Enabled && pathIds.Contains(d.DirectoryId))
                .OrderBy(d => d.Name)
                .ToListAsync(cancellationToken);
            return designs
                .Select(d => $"{d.Name}: " + string.Join(", ", d.Modules.Where(m => m.Enabled).Select(m => $"module \"{m.Name}\" ({m.Module.Name})")))
                .ToList();
        }
    }
}
