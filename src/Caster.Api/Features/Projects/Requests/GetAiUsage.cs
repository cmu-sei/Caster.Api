// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Data;
using Caster.Api.Domain.Models;
using Caster.Api.Features.Shared;
using Caster.Api.Infrastructure.Authorization;
using Caster.Api.Infrastructure.Exceptions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Caster.Api.Features.Projects;

public class GetAiUsage
{
    [DataContract(Name = "GetProjectAiUsageQuery")]
    public class Query : IRequest<ProjectAiUsage>
    {
        /// <summary>
        /// The Id of the Project
        /// </summary>
        [DataMember]
        public Guid Id { get; set; }
    }

    public class Handler(ICasterAuthorizationService authorizationService, CasterContext dbContext) : BaseHandler<Query, ProjectAiUsage>
    {
        public override async Task<bool> Authorize(Query request, CancellationToken cancellationToken) =>
            await authorizationService.Authorize<Domain.Models.Project>(request.Id, [SystemPermission.ViewProjects], [ProjectPermission.ViewProject], cancellationToken);

        public override async Task<ProjectAiUsage> HandleRequest(Query request, CancellationToken cancellationToken)
        {
            var project = await dbContext.Projects
                .AsNoTracking()
                .Where(p => p.Id == request.Id)
                .Select(p => new { p.Id, p.Name })
                .SingleOrDefaultAsync(cancellationToken)
                ?? throw new EntityNotFoundException<Project>();

            // totalled in the database, one bucket per task and model, so a read loads one row per model a task used
            // instead of every call ever recorded; each call carries the cost it was recorded with
            var rows = await dbContext.AiUsages
                .AsNoTracking()
                .Where(u => u.ProjectId == request.Id)
                .GroupBy(u => new { u.Task, u.Model })
                .Select(g => new AiUsageBucket
                {
                    Task = g.Key.Task,
                    Model = g.Key.Model,
                    Calls = g.Count(),
                    Refused = g.Count(u => u.StopReason == "refusal"),
                    InputTokens = g.Sum(u => (long)u.InputTokens),
                    OutputTokens = g.Sum(u => (long)u.OutputTokens),
                    CacheReadTokens = g.Sum(u => (long)u.CacheReadTokens),
                    CacheWriteTokens = g.Sum(u => (long)u.CacheWriteTokens),
                    Priced = g.Count(u => u.EstimatedCostMicros != null),
                    EstimatedCostMicros = g.Sum(u => u.EstimatedCostMicros ?? 0),
                    FirstCall = g.Min(u => u.DateCreated),
                    LastCall = g.Max(u => u.DateCreated)
                })
                .ToListAsync(cancellationToken);

            var summary = Summarize(project.Id, project.Name, rows);
            return await authorizationService.Authorize([SystemPermission.ViewAICosts], cancellationToken) ? summary : WithoutCosts(summary);
        }
    }

    /// <summary>
    /// A summary with no dollar estimates, for a caller without ViewAICosts. Unpriced is cleared too, since the models with no
    /// price are the server's price list showing through.
    /// </summary>
    public static ProjectAiUsage WithoutCosts(ProjectAiUsage usage)
    {
        usage.EstimatedCostMicros = null;
        usage.Unpriced = [];
        foreach (var task in usage.ByTask)
            task.EstimatedCostMicros = null;
        return usage;
    }

    /// <summary>Totals for a project, by task, with a cost estimate of the calls whose models had a price when they were made</summary>
    public static ProjectAiUsage Summarize(Guid projectId, string projectName, List<AiUsageBucket> rows)
    {
        // the priced calls' total; no estimate, rather than zero, when none had a price
        static long? Cost(List<AiUsageBucket> calls) =>
            calls.Any(c => c.Priced > 0) ? calls.Sum(c => c.EstimatedCostMicros) : null;

        AiUsageTotals Totals(string name, List<AiUsageBucket> calls) => new()
        {
            Name = name,
            Calls = calls.Sum(c => c.Calls),
            Refused = calls.Sum(c => c.Refused),
            InputTokens = calls.Sum(c => c.InputTokens),
            OutputTokens = calls.Sum(c => c.OutputTokens),
            CacheReadTokens = calls.Sum(c => c.CacheReadTokens),
            CacheWriteTokens = calls.Sum(c => c.CacheWriteTokens),
            EstimatedCostMicros = Cost(calls)
        };

        var all = Totals(projectName, rows);
        return new ProjectAiUsage
        {
            ProjectId = projectId,
            Name = projectName,
            Calls = all.Calls,
            Refused = all.Refused,
            InputTokens = all.InputTokens,
            OutputTokens = all.OutputTokens,
            CacheReadTokens = all.CacheReadTokens,
            CacheWriteTokens = all.CacheWriteTokens,
            EstimatedCostMicros = all.EstimatedCostMicros,
            Unpriced = rows.Where(r => r.Model != null && r.Priced < r.Calls).Select(r => r.Model).Distinct().Order().ToList(),
            FirstCall = rows.Count > 0 ? rows.Min(r => r.FirstCall) : null,
            LastCall = rows.Count > 0 ? rows.Max(r => r.LastCall) : null,
            ByTask = rows.GroupBy(r => r.Task ?? "other").OrderBy(g => g.Key).Select(g => Totals(g.Key, g.ToList())).ToList()
        };
    }

    /// <summary>The totals of a project's calls for one task on one model</summary>
    public class AiUsageBucket
    {
        public string Task { get; set; }
        public string Model { get; set; }
        public int Calls { get; set; }
        public int Refused { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public long CacheWriteTokens { get; set; }
        /// <summary>The calls recorded with a cost; the rest were made while the model had no price</summary>
        public int Priced { get; set; }
        public long EstimatedCostMicros { get; set; }
        public DateTime FirstCall { get; set; }
        public DateTime LastCall { get; set; }
    }
}
