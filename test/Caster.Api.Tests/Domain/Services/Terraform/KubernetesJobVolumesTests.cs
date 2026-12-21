// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using Caster.Api.Domain.Services.Terraform;
using Caster.Api.Infrastructure.Options;
using Xunit;

namespace Caster.Api.Tests.Domain.Services.Terraform;

/// <summary>
/// A Kubernetes job mounts only its own workspace folder of the shared volume, so one project's
/// Terraform can't read another workspace's state or plan files with file() or fileset(), or
/// rewrite a plan another project's apply would run. The plugin cache stays writable; mirrors
/// and the plugin directory are read-only.
/// </summary>
[Trait("Category", "Unit")]
public class KubernetesJobVolumesTests
{
    private static readonly Guid WorkspaceId = Guid.Parse("6f9b6c1e-3a8e-4d0c-9a3e-5b1d2c3e4f50");

    private static KubernetesJobOptions Options(Action<KubernetesJobOptions> change = null)
    {
        var options = new KubernetesJobOptions
        {
            VolumeMountPath = "/terraform",
            RootWorkingDirectory = "/terraform/root",
            PluginCacheDirectory = "/terraform/plugin-cache",
            ReadOnlyDirectories = ["/terraform/plugins"],
        };
        change?.Invoke(options);
        return options;
    }

    [Fact]
    public void A_job_mounts_its_workspace_folder_not_the_volume()
    {
        var mounts = KubernetesJobVolumes.Mounts(Options(), null, "caster", null, WorkspaceId);

        var workspace = mounts[0];
        Assert.Equal($"/terraform/root/{WorkspaceId}", workspace.MountPath);
        Assert.Equal($"root/{WorkspaceId}", workspace.SubPath);
        Assert.Null(workspace.ReadOnlyProperty);
        Assert.DoesNotContain(mounts, x => x.MountPath == "/terraform" || x.MountPath == "/terraform/root");
        Assert.All(mounts, x => Assert.Equal("caster", x.Name));
    }

    [Fact]
    public void The_working_directory_is_the_workspace_mount()
    {
        var options = Options(x => x.RootWorkingDirectory = "/terraform/root/");

        Assert.Equal($"/terraform/root/{WorkspaceId}", KubernetesJobVolumes.WorkingDirectory(options, WorkspaceId));
        Assert.Equal(KubernetesJobVolumes.WorkingDirectory(options, WorkspaceId),
            KubernetesJobVolumes.Mounts(options, null, "caster", null, WorkspaceId)[0].MountPath);
    }

    [Fact]
    public void The_plugin_cache_is_writable_and_mirrors_are_read_only()
    {
        var mounts = KubernetesJobVolumes.Mounts(Options(), "/terraform/plugin-dir", "caster", null, WorkspaceId);

        var cache = Assert.Single(mounts, x => x.MountPath == "/terraform/plugin-cache");
        Assert.Equal("plugin-cache", cache.SubPath);
        Assert.Null(cache.ReadOnlyProperty);

        var mirror = Assert.Single(mounts, x => x.MountPath == "/terraform/plugins");
        Assert.True(mirror.ReadOnlyProperty);

        var pluginDirectory = Assert.Single(mounts, x => x.MountPath == "/terraform/plugin-dir");
        Assert.True(pluginDirectory.ReadOnlyProperty);
    }

    [Fact]
    public void A_plugin_directory_outside_the_volume_is_the_images_and_not_mounted()
    {
        var mounts = KubernetesJobVolumes.Mounts(Options(), "/usr/share/terraform/plugins", "caster", null, WorkspaceId);

        Assert.DoesNotContain(mounts, x => x.MountPath.StartsWith("/usr", StringComparison.Ordinal));
        Assert.Empty(KubernetesJobVolumes.Validate(Options(), "/usr/share/terraform/plugins"));
    }

    [Fact]
    public void Sub_paths_start_from_the_volumes_own_sub_path()
    {
        var mounts = KubernetesJobVolumes.Mounts(Options(), null, "caster", "caster-data/", WorkspaceId);

        Assert.Equal($"caster-data/root/{WorkspaceId}", mounts[0].SubPath);
        Assert.Equal("caster-data/plugin-cache", mounts.Single(x => x.MountPath == "/terraform/plugin-cache").SubPath);
    }

    [Fact]
    public void Empty_settings_mount_no_cache_or_read_only_folders()
    {
        var options = Options(x =>
        {
            x.PluginCacheDirectory = "";
            x.ReadOnlyDirectories = [""];
        });

        Assert.Single(KubernetesJobVolumes.Mounts(options, null, "caster", null, WorkspaceId));
        Assert.Empty(KubernetesJobVolumes.Validate(options, null));
    }

    [Fact]
    public void Without_isolation_the_whole_volume_is_mounted_as_before()
    {
        var options = Options(x => x.IsolateWorkspaces = false);

        var mount = Assert.Single(KubernetesJobVolumes.Mounts(options, null, "caster", "caster-data", WorkspaceId));
        Assert.Equal("/terraform", mount.MountPath);
        Assert.Equal("caster-data", mount.SubPath);
        Assert.Empty(KubernetesJobVolumes.Validate(Options(x =>
        {
            x.IsolateWorkspaces = false;
            x.RootWorkingDirectory = "/elsewhere";
        }), null));
    }

    [Fact]
    public void The_default_settings_are_valid()
    {
        Assert.Empty(KubernetesJobVolumes.Validate(Options(), "/terraform/plugins"));
    }

    [Theory]
    [InlineData("/elsewhere/root")]
    [InlineData("/terraform")]
    [InlineData("/terraform/")]
    [InlineData("/terraform-other/root")]
    [InlineData("/terraform/../root")]
    [InlineData("terraform/root")]
    [InlineData("")]
    public void A_root_working_directory_not_inside_the_volume_is_refused(string root)
    {
        var errors = KubernetesJobVolumes.Validate(Options(x => x.RootWorkingDirectory = root), null);

        Assert.Contains(errors, x => x.Contains("RootWorkingDirectory", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/terraform")]
    [InlineData("/terraform/root")]
    [InlineData("/terraform/root/shared")]
    public void A_shared_folder_holding_or_inside_the_workspaces_is_refused(string path)
    {
        Assert.NotEmpty(KubernetesJobVolumes.Validate(Options(x => x.ReadOnlyDirectories = [path]), null));
        Assert.NotEmpty(KubernetesJobVolumes.Validate(Options(x => x.PluginCacheDirectory = path), null));
        Assert.NotEmpty(KubernetesJobVolumes.Validate(Options(), path));
    }

    [Theory]
    [InlineData("/elsewhere/cache")]
    [InlineData("relative/cache")]
    public void A_shared_folder_outside_the_volume_is_refused(string path)
    {
        Assert.NotEmpty(KubernetesJobVolumes.Validate(Options(x => x.PluginCacheDirectory = path), null));
        Assert.NotEmpty(KubernetesJobVolumes.Validate(Options(x => x.ReadOnlyDirectories = [path]), null));
    }

    [Theory]
    [InlineData("/terraform/plugin-cache")]
    [InlineData("/terraform/plugin-cache/mirror")]
    [InlineData("/terraform")]
    public void A_read_only_folder_overlapping_the_writable_cache_is_refused(string path)
    {
        var options = Options(x => x.ReadOnlyDirectories = [path]);

        Assert.Contains(KubernetesJobVolumes.Validate(options, null), x => x.Contains("PluginCacheDirectory", StringComparison.Ordinal));
        Assert.Contains(KubernetesJobVolumes.Validate(Options(x => x.ReadOnlyDirectories = []), path),
            x => x.Contains("PluginCacheDirectory", StringComparison.Ordinal));
    }

    [Fact]
    public void A_volume_mounted_at_the_root_works()
    {
        var options = Options(x =>
        {
            x.VolumeMountPath = "/";
            x.RootWorkingDirectory = "/root";
            x.PluginCacheDirectory = "/cache";
            x.ReadOnlyDirectories = [];
        });

        Assert.Empty(KubernetesJobVolumes.Validate(options, null));
        Assert.Equal($"root/{WorkspaceId}", KubernetesJobVolumes.Mounts(options, null, "caster", null, WorkspaceId)[0].SubPath);
    }
}
