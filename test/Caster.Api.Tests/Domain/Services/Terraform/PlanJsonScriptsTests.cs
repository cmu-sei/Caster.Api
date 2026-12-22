// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Caster.Api.Domain.Services.Terraform;
using Xunit;

namespace Caster.Api.Tests.Domain.Services.Terraform;

/// <summary>
/// The scripts a Kubernetes job runs so that <c>terraform show -json</c>, which prints every input
/// variable and sensitive attribute in clear text, writes a file instead of the pod's log. Run with
/// <c>/bin/sh</c>, as the hashicorp/terraform image has, and a stand-in terraform on the PATH.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Terraform")]
public class PlanJsonScriptsTests : IDisposable
{
    private const string Secret = "hunter2-sensitive";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"caster-plan-json-{Guid.NewGuid()}");
    private readonly string _bin;
    private readonly string _work;

    public PlanJsonScriptsTests()
    {
        _bin = Path.Combine(_root, "bin");
        _work = Path.Combine(_root, "work");
        System.IO.Directory.CreateDirectory(_bin);
        System.IO.Directory.CreateDirectory(_work);

        var terraform = Path.Combine(_bin, "terraform");
        System.IO.File.WriteAllText(terraform, """
            #!/bin/sh
            case "$1" in
              plan) echo "planned: $*"; exit "${PLAN_EXIT:-0}" ;;
              show)
                if [ -n "$SHOW_FAIL" ]; then echo "show failed" >&2; exit 3; fi
                echo '{"variables":{"password":{"value":"SECRET"}}}' ;;
            esac
            """.Replace("\r\n", "\n").Replace("SECRET", Secret) + "\n");

        if (!OperatingSystem.IsWindows())
        {
            System.IO.File.SetUnixFileMode(terraform, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public void Dispose() => System.IO.Directory.Delete(_root, recursive: true);

    private string PlanJson => Path.Combine(_work, PlanJsonScripts.FileName);

    private Task<(int ExitCode, string Log)> Run(string script, string[] args, params (string Name, string Value)[] env) =>
        Run(script, null, args, env);

    private async Task<(int ExitCode, string Log)> Run(string script, string[] command, string[] args, params (string Name, string Value)[] env)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            WorkingDirectory = _work,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // The arguments a job's container gets: Command, then Args.
        foreach (var arg in new[] { "-c", PlanJsonScripts.Render(script, command), "terraform" })
            start.ArgumentList.Add(arg);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        start.Environment["PATH"] = $"{_bin}:/usr/bin:/bin";
        foreach (var (name, value) in env)
            start.Environment[name] = value;

        using var process = Process.Start(start);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        return (process.ExitCode, await stdout + await stderr);
    }

    [Fact]
    public async Task A_plan_writes_its_json_to_the_file_and_not_the_log()
    {
        var (exitCode, log) = await Run(PlanJsonScripts.PlanThenShow, ["plan", "-input=false", "-out=plan"]);

        Assert.Equal(0, exitCode);
        Assert.Contains("planned: plan -input=false -out=plan", log);
        Assert.DoesNotContain(Secret, log);
        Assert.Contains(Secret, await System.IO.File.ReadAllTextAsync(PlanJson, TestContext.Current.CancellationToken));
        Assert.False(System.IO.File.Exists(PlanJson + ".tmp"));
    }

    [Fact]
    public async Task A_failed_plan_keeps_its_exit_code_and_leaves_no_file()
    {
        await System.IO.File.WriteAllTextAsync(PlanJson, "stale", TestContext.Current.CancellationToken);

        var (exitCode, log) = await Run(PlanJsonScripts.PlanThenShow, ["plan"], ("PLAN_EXIT", "2"));

        Assert.Equal(2, exitCode);
        Assert.False(System.IO.File.Exists(PlanJson));
        Assert.DoesNotContain(Secret, log);
    }

    [Fact]
    public async Task A_failed_show_leaves_no_file_and_does_not_fail_the_plan()
    {
        var (exitCode, log) = await Run(PlanJsonScripts.PlanThenShow, ["plan"], ("SHOW_FAIL", "1"));

        Assert.Equal(0, exitCode);
        Assert.False(System.IO.File.Exists(PlanJson));
        Assert.False(System.IO.File.Exists(PlanJson + ".tmp"));
        Assert.DoesNotContain("show failed", log);
    }

    /// <summary>
    /// A job template's own command, such as a wrapper that sets up certificates before running terraform,
    /// still runs for both the plan and the show, quoted so its path can hold spaces and quotes.
    /// </summary>
    [Fact]
    public async Task A_template_command_runs_terraform_for_the_plan_and_the_show()
    {
        var wrapper = Path.Combine(_bin, "it's a wrapper.sh");
        var calls = Path.Combine(_root, "wrapped");
        System.IO.File.WriteAllText(wrapper, $"#!/bin/sh\necho \"$1\" >> '{calls}'\nexec terraform \"$@\"\n");
        if (!OperatingSystem.IsWindows())
        {
            System.IO.File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var (exitCode, log) = await Run(PlanJsonScripts.PlanThenShow, [wrapper], ["plan", "-out=plan"]);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain(Secret, log);
        Assert.Contains(Secret, await System.IO.File.ReadAllTextAsync(PlanJson, TestContext.Current.CancellationToken));
        Assert.Equal(["plan", "show"], await System.IO.File.ReadAllLinesAsync(calls, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Show_writes_the_file()
    {
        var (exitCode, log) = await Run(PlanJsonScripts.Show, ["show", "-json", "plan"]);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain(Secret, log);
        Assert.Contains(Secret, await System.IO.File.ReadAllTextAsync(PlanJson, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_failed_show_keeps_its_exit_code_and_leaves_no_file()
    {
        var (exitCode, _) = await Run(PlanJsonScripts.Show, ["show", "-json", "plan"], ("SHOW_FAIL", "1"));

        Assert.Equal(3, exitCode);
        Assert.False(System.IO.File.Exists(PlanJson));
        Assert.False(System.IO.File.Exists(PlanJson + ".tmp"));
    }
}
