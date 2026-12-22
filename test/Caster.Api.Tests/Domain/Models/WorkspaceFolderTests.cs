// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.IO;
using System.Threading.Tasks;
using Caster.Api.Domain.Models;

namespace Caster.Api.Tests.Domain.Models;

/// <summary>
/// What the API reads back from a workspace folder a run's Terraform could write to: never through a link, which
/// in Kubernetes job mode would reach the rest of the shared volume.
/// </summary>
public class WorkspaceFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"caster-folder-test-{Guid.NewGuid()}");
    private readonly string _workingDir;
    private readonly string _elsewhere;

    public WorkspaceFolderTests()
    {
        _workingDir = Path.Combine(_root, "workspace");
        _elsewhere = Path.Combine(_root, "other-workspace");
        System.IO.Directory.CreateDirectory(_workingDir);
        System.IO.Directory.CreateDirectory(_elsewhere);
    }

    public void Dispose()
    {
        foreach (var file in System.IO.Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            System.IO.File.SetAttributes(file, FileAttributes.Normal);

        System.IO.Directory.Delete(_root, true);
    }

    [Fact]
    public async Task State_written_by_the_run_is_read()
    {
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "default" };
        await System.IO.File.WriteAllTextAsync(Path.Combine(_workingDir, "terraform.tfstate"), "own state", TestContext.Current.CancellationToken);

        Assert.True(await workspace.RetrieveState(_workingDir));
        Assert.Equal("own state", workspace.State);
    }

    /// <summary>
    /// A run that swaps its state file for a link to another workspace's keeps writing its own (Terraform holds
    /// the file open), so reading through the link would save the other workspace's state as this one's.
    /// </summary>
    [Fact]
    public async Task State_replaced_by_a_link_is_not_read()
    {
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "default", State = "before" };
        var victim = Path.Combine(_elsewhere, "terraform.tfstate");
        await System.IO.File.WriteAllTextAsync(victim, "another workspace's state", TestContext.Current.CancellationToken);
        System.IO.File.CreateSymbolicLink(Path.Combine(_workingDir, "terraform.tfstate"), victim);

        Assert.False(await workspace.RetrieveState(_workingDir));
        Assert.Equal("before", workspace.State);
    }

    [Fact]
    public async Task State_under_a_linked_folder_is_not_read()
    {
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "staging", State = "before" };
        System.IO.Directory.CreateDirectory(Path.Combine(_elsewhere, "staging"));
        await System.IO.File.WriteAllTextAsync(Path.Combine(_elsewhere, "staging", "terraform.tfstate"), "another workspace's state", TestContext.Current.CancellationToken);
        System.IO.Directory.CreateDirectory(Path.Combine(_workingDir, "terraform.tfstate.d"));
        System.IO.Directory.CreateSymbolicLink(Path.Combine(_workingDir, "terraform.tfstate.d", "staging"), Path.Combine(_elsewhere, "staging"));

        Assert.False(await workspace.RetrieveState(_workingDir));
        Assert.Equal("before", workspace.State);
    }

    [Fact]
    public async Task A_path_out_of_the_folder_is_not_read()
    {
        await System.IO.File.WriteAllTextAsync(Path.Combine(_elsewhere, "plan.json"), "{}", TestContext.Current.CancellationToken);

        Assert.Null(await WorkspaceFolder.ReadAllTextAsync(_workingDir, "../other-workspace/plan.json"));
    }

    [Fact]
    public void Cleaning_up_leaves_a_linked_folder_alone()
    {
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "default" };
        var basePath = Path.Combine(_root, "root");
        var workingDir = workspace.GetPath(basePath);
        System.IO.Directory.CreateDirectory(workingDir);
        var kept = Path.Combine(_elsewhere, "terraform.tfstate");
        System.IO.File.WriteAllText(kept, "another workspace's state");
        System.IO.File.SetAttributes(kept, FileAttributes.ReadOnly);
        System.IO.Directory.CreateSymbolicLink(Path.Combine(workingDir, "linked"), _elsewhere);
        System.IO.File.CreateSymbolicLink(Path.Combine(workingDir, "linked-file"), kept);

        workspace.CleanupFileSystem(basePath);

        Assert.False(System.IO.Directory.Exists(workingDir));
        Assert.True(System.IO.File.Exists(kept));
        Assert.True(System.IO.File.GetAttributes(kept).HasFlag(FileAttributes.ReadOnly));
    }
}
