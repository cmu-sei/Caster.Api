// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Caster.Api.Domain.Models;
using Caster.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Directory = Caster.Api.Domain.Models.Directory;

namespace Caster.Api.Tests.Features.ModuleScopes;

/// <summary>
/// AI drafting keeps to the project's Module Scopes: the model is not shown a Module the project may not use, and a Design
/// made from a draft may not hold one.
/// </summary>
public class AiModuleScopeTests(DatabaseFixture fixture, AiAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AiAppFactory>
{
    private AiAppFactory Ai => (AiAppFactory)Factory;

    private record Lab(Directory Directory, Module Allowed, Module Other, TestActor Editor);

    /// <summary>Modules cmu/net and sei/net, and an editor of a project whose scope, when it has one, is cmu.</summary>
    private async Task<Lab> SeedLab(bool scoped = true)
    {
        var project = TestData.Project();
        var directory = TestData.Directory(project, "lab");
        var allowed = Make("cmu-net", "cmu/net");
        var other = Make("sei-net", "sei/net");
        await Seed(project, directory, allowed, other);
        if (scoped)
        {
            var scope = TestData.ModuleScope(null, "cmu");
            await Seed(scope, TestData.ProjectModuleScope(project, scope));
        }
        var editor = await Actor().WithSystemPermissions(SystemPermission.UseAI)
            .OnProject(project, [ProjectPermission.ViewProject, ProjectPermission.EditProject]).SeedAsync();
        return new Lab(directory, allowed, other, editor);

        static Module Make(string name, string path)
        {
            var module = TestData.Module(name);
            module.Path = path;
            module.Versions.Add(TestData.ModuleVersion(module));
            return module;
        }
    }

    private async Task<string> SystemPromptOf(Lab lab, string route, string body, string answer)
    {
        Ai.Model.Answers(lab.Directory.Id, answer);
        var response = await Client(lab.Editor).PostAsync($"api/directories/{lab.Directory.Id}/{route}", new StringContent(body, Encoding.UTF8, "application/json"), Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return Ai.Model.Calls.Last(c => c.DirectoryId == lab.Directory.Id).System;
    }

    public static TheoryData<string, string, string> Drafts => new()
    {
        { "designs/ai-draft", """{"prompt":"a network"}""", """{"name":"Lab","summary":"s","modules":[]}""" },
        { "files/ai-draft", """{"prompt":"a network"}""", """{"summary":"s","files":[]}""" },
        { "files/ai-draft/brief", """{"brief":{"title":"Lab","segments":[{"name":"lan","cidr":"10.0.0.0/24"}]}}""", """{"summary":"s","files":[]}""" },
    };

    [Theory]
    [MemberData(nameof(Drafts))]
    public async Task A_draft_is_shown_only_the_modules_the_project_may_use(string route, string body, string answer)
    {
        var system = await SystemPromptOf(await SeedLab(), route, body, answer);

        Assert.Contains("cmu-net", system);
        Assert.DoesNotContain("sei-net", system);
    }

    [Theory]
    [MemberData(nameof(Drafts))]
    public async Task A_draft_for_a_project_with_no_scope_is_shown_every_module(string route, string body, string answer)
    {
        var system = await SystemPromptOf(await SeedLab(scoped: false), route, body, answer);

        Assert.Contains("cmu-net", system);
        Assert.Contains("sei-net", system);
    }

    [Fact]
    public async Task A_design_cannot_be_made_from_a_draft_with_a_module_outside_the_scopes()
    {
        var lab = await SeedLab();

        var response = await Create(lab, lab.Allowed, lab.Other);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Modules[1].ModuleId", problem);
        Assert.Contains("sei/net", problem);
        await using var db = NewContext();
        Assert.False(await db.Designs.AnyAsync(d => d.DirectoryId == lab.Directory.Id, Ct));
    }

    [Fact]
    public async Task A_design_can_be_made_from_a_draft_with_modules_inside_the_scopes()
    {
        var lab = await SeedLab();

        var response = await Create(lab, lab.Allowed);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private Task<HttpResponseMessage> Create(Lab lab, params Module[] modules) =>
        Client(lab.Editor).PostAsJsonAsync($"api/directories/{lab.Directory.Id}/designs/ai-draft/create", new
        {
            name = "Lab",
            modules = modules.Select((m, i) => new { moduleId = m.Id, name = $"net{i}", moduleVersion = m.Versions.First().Name, values = Array.Empty<object>() }).ToArray()
        }, Ct);
}
