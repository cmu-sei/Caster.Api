// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Caster.Api.Domain.Models;
using Caster.Api.Features.Projects;
using Caster.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Directory = Caster.Api.Domain.Models.Directory;
using Project = Caster.Api.Domain.Models.Project;

namespace Caster.Api.Tests.Features.AiAssist;

/// <summary>
/// UseAi is required for every call that reaches an AI model, on top of the project permission the request already needs,
/// and ViewAiCosts decides whether a project's AI usage carries dollar estimates. Neither comes with editing a project.
/// </summary>
public class AiPermissionRequestTests(DatabaseFixture fixture, AiAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AiAppFactory>
{
    public static TheoryData<string, string, string> AiRoutes => new()
    {
        { "GET", "api/directories/{dir}/designs/ai-draft/options", null },
        { "POST", "api/directories/{dir}/designs/ai-draft", """{"prompt":"x"}""" },
        { "POST", "api/directories/{dir}/files/ai-draft", """{"prompt":"x"}""" },
        { "POST", "api/directories/{dir}/files/ai-draft/brief", """{"brief":{"title":"x"}}""" },
        { "POST", "api/directories/{dir}/ai-assist", """{"prompt":"x"}""" },
        { "POST", "api/directories/{dir}/ai-assist/apply", """{"changes":[{}]}""" },
    };

    /// <summary>Someone who can edit the project is still refused every AI route without UseAi.</summary>
    [Theory]
    [MemberData(nameof(AiRoutes))]
    public async Task Ai_route_without_UseAi_is_403(string method, string route, string body)
    {
        var (project, directory) = await SeedDirectory();
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditProjects, SystemPermission.ViewProjects).OnProject(project, [ProjectPermission.EditProject]).SeedAsync();
        var request = new HttpRequestMessage(new HttpMethod(method), route.Replace("{dir}", directory.Id.ToString()));
        if (body != null)
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        var response = await Client(actor).SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>With UseAi the same actor gets past the permission check.</summary>
    [Fact]
    public async Task Ai_route_with_UseAi_is_not_refused_for_the_permission()
    {
        var (project, directory) = await SeedDirectory();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAi).OnProject(project, [ProjectPermission.EditProject]).SeedAsync();

        var response = await Client(actor).GetAsync($"api/directories/{directory.Id}/designs/ai-draft/options", Ct);

        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>The seeded Content Developer role keeps drafting with AI, and no seeded role but Administrator sees costs.</summary>
    [Fact]
    public async Task Seeded_roles_hold_UseAi_and_only_Administrator_holds_ViewAiCosts()
    {
        var roles = await Db.SystemRoles.AsNoTracking().ToListAsync(Ct);

        Assert.Contains(SystemPermission.UseAi, roles.Single(r => r.Id == SystemRoleDefaults.ContentDeveloperRoleId).Permissions);
        Assert.DoesNotContain(roles.Where(r => !r.AllPermissions), r => r.Permissions.Contains(SystemPermission.ViewAiCosts));
        Assert.DoesNotContain(SystemPermission.UseAi, roles.Single(r => r.Id == SystemRoleDefaults.ObserverRoleId).Permissions);
    }

    /// <summary>Using AI is no reason to see what it costs: calls and tokens come back, dollar figures do not.</summary>
    [Fact]
    public async Task Usage_without_ViewAiCosts_leaves_the_costs_out()
    {
        var project = TestData.Project("Harbor");
        await Seed(project, Usage(project, "design", "test-model", 1000, 1000), Usage(project, "brief", "other-model", 1000, 1000));
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAi).OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();

        var usage = await ReadAsync<ProjectAiUsage>(await Client(actor).GetAsync($"api/projects/{project.Id}/ai-usage", Ct));

        Assert.Equal((2, 2000L, 2000L), (usage.Calls, usage.InputTokens, usage.OutputTokens));
        Assert.Null(usage.EstimatedCostMicros);
        Assert.All(usage.ByTask, t => Assert.Null(t.EstimatedCostMicros));
        // the models with no price are the server's price list showing through
        Assert.Empty(usage.Unpriced);
    }

    /// <summary>With ViewAiCosts the estimate is there, for someone who never used AI themselves.</summary>
    [Fact]
    public async Task Usage_with_ViewAiCosts_shows_the_costs()
    {
        var project = TestData.Project();
        await Seed(project, Usage(project, "design", "test-model", 1000, 1000));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewAiCosts).OnProject(project, [ProjectPermission.ViewProject]).SeedAsync();

        var usage = await ReadAsync<ProjectAiUsage>(await Client(actor).GetAsync($"api/projects/{project.Id}/ai-usage", Ct));

        // 1,000 tokens in at $2 and 1,000 out at $10 a million
        Assert.Equal(12_000, usage.EstimatedCostMicros);
    }

    private async Task<(Project Project, Directory Directory)> SeedDirectory()
    {
        var project = TestData.Project();
        var directory = TestData.Directory(project, "lab");
        await Seed(project, directory);
        return (project, directory);
    }

    private static AiUsage Usage(Project project, string task, string model, int input, int output) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = project.Id,
        Task = task,
        Model = model,
        InputTokens = input,
        OutputTokens = output,
        DateCreated = DateTime.UtcNow
    };
}
