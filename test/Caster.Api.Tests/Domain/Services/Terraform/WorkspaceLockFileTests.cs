// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services.EnvironmentSets;
using Caster.Api.Domain.Services.Terraform;
using Caster.Api.Infrastructure.Options;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Xunit;
using File = Caster.Api.Domain.Models.File;

namespace Caster.Api.Tests.Domain.Services.Terraform;

/// <summary>
/// Each workspace keeps the dependency lock file its last init wrote and gets it back before the next
/// run, like state. Terraform then checks providers from the shared plugin cache against the checksums
/// recorded when they were first installed, so the cache can't hand one project a provider another
/// project put there. The stand-in terraform writes a lock file on init, and refuses one that no longer
/// fits "the configuration" unless given -upgrade, as Terraform does.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Terraform")]
public class WorkspaceLockFileTests : IDisposable
{
    private const string Version = "1.5.7";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"caster-lock-{Guid.NewGuid()}");
    private readonly string _log;
    private readonly Dictionary<string, string> _variables = new();
    private readonly ProcessTerraformService _sut;
    private readonly Workspace _workspace = new() { Id = Guid.NewGuid(), Name = "default" };

    public WorkspaceLockFileTests()
    {
        _log = Path.Combine(_root, "init.log");
        var binaries = Path.Combine(_root, "binaries", Version);
        System.IO.Directory.CreateDirectory(binaries);

        var terraform = Path.Combine(binaries, "terraform");
        System.IO.File.WriteAllText(terraform, """
            #!/bin/sh
            [ "$1" = init ] || exit 0
            upgrade=
            for a in "$@"; do [ "$a" = -upgrade ] && upgrade=1; done
            echo "$*" >> "$LOG"
            if [ -f .terraform.lock.hcl ] && [ -z "$upgrade" ] && [ -n "$CONFLICT" ]; then
              printf 'locked provider registry.terraform.io/hashicorp/null 3.1.0 does not match\nconfigured version constraint 3.2.0; must use terraform init\n-upgrade to allow selection of new versions\n' >&2
              exit 1
            fi
            if [ -n "$FAIL" ]; then echo "Error: $FAIL" >&2; exit 1; fi
            echo "# lock ${upgrade:+upgraded}" > .terraform.lock.hcl
            """.Replace("\r\n", "\n") + "\n");

        if (!OperatingSystem.IsWindows())
        {
            System.IO.File.SetUnixFileMode(terraform, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var builder = Substitute.For<ITerraformEnvironmentBuilder>();
        builder
            .BuildAsync(Arg.Any<Workspace>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => new TerraformEnvironment { Variables = new(_variables) { ["LOG"] = _log }, Masker = OutputMasker.None });

        _sut = new ProcessTerraformService(
            new TerraformOptions { BinaryPath = Path.Combine(_root, "binaries"), DefaultVersion = Version, RootWorkingDirectory = _root },
            Substitute.For<ILogger<ProcessTerraformService>>(),
            new MemoryCache(new MemoryCacheOptions()),
            builder);
    }

    public void Dispose() => System.IO.Directory.Delete(_root, recursive: true);

    private string WorkingDirectory => _workspace.GetPath(_root);

    private string LockFilePath => Path.Combine(WorkingDirectory, Workspace.LockFileName);

    private string[] Inits => System.IO.File.Exists(_log) ? System.IO.File.ReadAllLines(_log) : [];

    private Task Prepare(params File[] files) => _workspace.PrepareFileSystem(WorkingDirectory, files);

    [Fact]
    public async Task Init_keeps_the_lock_file_it_wrote()
    {
        await Prepare();

        var result = await _sut.InitializeWorkspace(_workspace, null);

        Assert.False(result.IsError);
        Assert.Equal("# lock \n", _workspace.LockFile);
    }

    [Fact]
    public async Task The_saved_lock_file_is_written_back_before_the_next_run()
    {
        _workspace.LockFile = "# saved lock\n";

        await Prepare(new File { Name = "main.tf", Content = "" });

        Assert.Equal("# saved lock\n", await System.IO.File.ReadAllTextAsync(LockFilePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_lock_file_among_the_workspace_files_wins_over_the_saved_one()
    {
        _workspace.LockFile = "# saved lock\n";

        await Prepare(new File { Name = Workspace.LockFileName, Content = "# authors' lock" });

        Assert.StartsWith("# authors' lock", await System.IO.File.ReadAllTextAsync(LockFilePath, TestContext.Current.CancellationToken));
        Assert.Null(_workspace.LockFile);
    }

    [Fact]
    public async Task A_saved_lock_file_that_no_longer_fits_is_upgraded()
    {
        _workspace.LockFile = "# saved lock\n";
        _variables["CONFLICT"] = "1";
        await Prepare();
        var lines = new List<string>();

        var result = await _sut.InitializeWorkspace(_workspace, lines.Add);

        Assert.False(result.IsError);
        Assert.Equal(["init -input=false", "init -input=false -upgrade"], Inits);
        Assert.Equal("# lock upgraded\n", _workspace.LockFile);
        Assert.Contains(lines, x => x.Contains("terraform init -upgrade", StringComparison.Ordinal));
        Assert.Contains("configured version constraint 3.2.0", result.Output);
    }

    [Fact]
    public async Task The_authors_own_lock_file_is_never_upgraded()
    {
        _workspace.LockFile = "# saved lock\n";
        _variables["CONFLICT"] = "1";
        await Prepare(new File { Name = Workspace.LockFileName, Content = "# authors' lock" });

        var result = await _sut.InitializeWorkspace(_workspace, null);

        Assert.True(result.IsError);
        Assert.Equal(["init -input=false"], Inits);
    }

    [Fact]
    public async Task Any_other_init_failure_is_not_retried_and_keeps_the_saved_lock_file()
    {
        _workspace.LockFile = "# saved lock\n";
        // Mentions -upgrade, as other errors can, without the lock file conflict.
        _variables["FAIL"] = "Module not installed; run terraform init -upgrade";
        await Prepare();

        var result = await _sut.InitializeWorkspace(_workspace, null);

        Assert.True(result.IsError);
        Assert.Equal(["init -input=false"], Inits);
        Assert.Equal("# saved lock\n", _workspace.LockFile);
    }

    /// <summary>The conflict as Terraform prints it: wrapped at about 78 columns, and from 1.13 in a coloured box.</summary>
    [Theory]
    [InlineData("Error: Failed to query available provider packages\n\nCould not retrieve the list of available versions for provider\nhashicorp/null: locked provider registry.terraform.io/hashicorp/null 3.1.0\ndoes not match configured version constraint 3.2.0; must use terraform init\n-upgrade to allow selection of new versions\n")]
    [InlineData("\u001b[31m╷\u001b[0m\u001b[0m\n\u001b[31m│\u001b[0m \u001b[0m\u001b[1m\u001b[31mError: \u001b[0m\u001b[0m\u001b[1mFailed to query available provider packages\u001b[0m\n\u001b[31m│\u001b[0m \u001b[0m\n\u001b[31m│\u001b[0m \u001b[0m\u001b[0mCould not retrieve the list of available versions for provider\n\u001b[31m│\u001b[0m \u001b[0mhashicorp/null: locked provider registry.terraform.io/hashicorp/null 3.1.0\n\u001b[31m│\u001b[0m \u001b[0mdoes not match configured version constraint 3.2.0; must use terraform\n\u001b[31m│\u001b[0m \u001b[0minit -upgrade to allow selection of new versions\n\u001b[31m╵\u001b[0m\u001b[0m\n")]
    public void A_wrapped_lock_conflict_is_recognized(string output)
    {
        Assert.True(BaseTerraformService.IsLockedVersionConflict(output));
    }

    [Theory]
    [InlineData("Error: Module not installed; run terraform init -upgrade")]
    [InlineData("the cached package for registry.terraform.io/hashicorp/null 3.2.0 does not match any of the checksums recorded in the dependency lock file")]
    [InlineData(null)]
    public void Other_init_failures_are_not_a_lock_conflict(string output)
    {
        Assert.False(BaseTerraformService.IsLockedVersionConflict(output));
    }
}
