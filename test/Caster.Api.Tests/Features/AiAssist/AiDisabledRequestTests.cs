// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Caster.Api.Domain.Models;
using Caster.Api.Features.AiAssist;
using Caster.Api.Features.Designs;
using Caster.Api.Features.Projects;
using Caster.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Directory = Caster.Api.Domain.Models.Directory;
using Project = Caster.Api.Domain.Models.Project;

namespace Caster.Api.Tests.Features.AiAssist;

/// <summary>
/// With Ai:Enabled off, no new model call is made, but what AI already produced still works: a reviewed proposal can be
/// saved, the options say AI is off, and the project's AI usage can be read. The same as Blueprint.
/// </summary>
public class AiDisabledRequestTests(DatabaseFixture fixture, CasterAppFactory factory) : ApiTestBase(fixture, factory)
{
    [Theory]
    [InlineData("api/directories/{dir}/designs/ai-draft", """{"prompt":"x"}""")]
    [InlineData("api/directories/{dir}/files/ai-draft", """{"prompt":"x"}""")]
    [InlineData("api/directories/{dir}/ai-assist", """{"prompt":"x"}""")]
    public async Task A_route_that_calls_a_model_is_a_conflict(string route, string body)
    {
        var (project, directory) = await SeedDirectory();
        var actor = await Editor(project);

        var response = await Client(actor).PostAsync(route.Replace("{dir}", directory.Id.ToString()),
            new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);

        await AssertProblem(HttpStatusCode.Conflict, response);
    }

    [Fact]
    public async Task The_options_say_AI_is_off()
    {
        var (project, directory) = await SeedDirectory();
        var actor = await Editor(project);

        var options = await ReadAsync<AiDesignDraftOptions>(await Client(actor).GetAsync($"api/directories/{directory.Id}/designs/ai-draft/options", Ct));

        Assert.False(options.Enabled);
    }

    [Fact]
    public async Task An_Ask_AI_proposal_can_still_be_applied()
    {
        var (project, directory) = await SeedDirectory();
        var actor = await Editor(project);

        var applied = await ReadAsync<AiAssistApplyResult>(await Client(actor).PostAsJsonAsync($"api/directories/{directory.Id}/ai-assist/apply",
            new { changes = new[] { new { op = AiAssistOps.FileAdd, fileName = "x.tf", content = "# x" } } }, Ct));

        Assert.Single(applied.Results);
        await using var db = NewContext();
        Assert.Equal("# x", (await db.Files.SingleAsync(f => f.DirectoryId == directory.Id && f.Name == "x.tf", Ct)).Content);
    }

    [Fact]
    public async Task A_Design_can_still_be_created_from_a_draft()
    {
        var (project, directory) = await SeedDirectory();
        var module = TestData.Module();
        var version = TestData.ModuleVersion(module);
        await Seed(module, version);
        var actor = await Editor(project);

        var design = await ReadAsync<Caster.Api.Features.Designs.Design>(await Client(actor).PostAsJsonAsync($"api/directories/{directory.Id}/designs/ai-draft/create",
            new { name = "Lab", modules = new[] { new { moduleId = module.Id, name = "net", moduleVersion = version.Name, values = Array.Empty<object>() } } }, Ct));

        Assert.Equal("Lab", design.Name);
    }

    [Fact]
    public async Task The_projects_AI_usage_can_still_be_read()
    {
        var (project, _) = await SeedDirectory();
        await Seed(new AiUsage { Id = Guid.NewGuid(), ProjectId = project.Id, Task = "design", Model = "m", InputTokens = 10, OutputTokens = 5, DateCreated = DateTime.UtcNow });
        var actor = await Editor(project);

        var usage = await ReadAsync<ProjectAiUsage>(await Client(actor).GetAsync($"api/projects/{project.Id}/ai-usage", Ct));

        Assert.Equal(1, usage.Calls);
    }

    private Task<TestActor> Editor(Project project) =>
        Actor().WithSystemPermissions(SystemPermission.UseAI).OnProject(project, [ProjectPermission.ViewProject, ProjectPermission.EditProject]).SeedAsync();

    private async Task<(Project Project, Directory Directory)> SeedDirectory()
    {
        var project = TestData.Project();
        var directory = TestData.Directory(project, "lab");
        await Seed(project, directory);
        return (project, directory);
    }
}
