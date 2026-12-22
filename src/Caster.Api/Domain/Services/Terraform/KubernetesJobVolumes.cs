// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using Caster.Api.Infrastructure.Options;
using k8s.Models;

namespace Caster.Api.Domain.Services.Terraform;

/// <summary>
/// Which parts of the shared Terraform volume a Kubernetes job mounts. With
/// <see cref="KubernetesJobOptions.IsolateWorkspaces"/> on, a job sees its own workspace folder,
/// the plugin cache and the read-only folders, never another workspace's state or plan files.
/// Paths are the job pod's, so they are compared as POSIX paths whatever the API runs on.
/// </summary>
public static class KubernetesJobVolumes
{
    /// <summary>
    /// The problems with the job volume settings, empty when there are none. Checked at startup,
    /// so a deployment that would mount the whole volume, or share a workspace folder, doesn't start.
    /// </summary>
    public static IReadOnlyList<string> Validate(KubernetesJobOptions options, string pluginDirectory)
    {
        var errors = new List<string>();

        if (!options.IsolateWorkspaces)
            return errors;

        var volume = Normalize(options.VolumeMountPath);
        var root = Normalize(options.RootWorkingDirectory);

        if (volume is null)
        {
            errors.Add($"Terraform:KubernetesJobs:VolumeMountPath must be an absolute path, not \"{options.VolumeMountPath}\".");
            return errors;
        }

        if (root is null || string.IsNullOrEmpty(Relative(volume, root)))
        {
            errors.Add($"Terraform:KubernetesJobs:RootWorkingDirectory (\"{options.RootWorkingDirectory}\") must be a folder inside " +
                $"Terraform:KubernetesJobs:VolumeMountPath (\"{options.VolumeMountPath}\") to isolate workspaces. " +
                "Set Terraform:KubernetesJobs:IsolateWorkspaces to false to mount the whole volume instead.");
            return errors;
        }

        foreach (var (setting, path) in SharedDirectories(options))
        {
            CheckShared(errors, setting, path, volume, root);
        }

        // An absolute plugin directory outside the volume is in the job's image, not shared.
        var plugins = Normalize(pluginDirectory);
        if (plugins is not null && Relative(volume, plugins) is not null)
        {
            CheckShared(errors, "Terraform:PluginDirectory", pluginDirectory, volume, root);
        }

        // The cache is writable, so a read-only folder that is, holds or is inside it would be writable too.
        var cache = Normalize(options.PluginCacheDirectory);
        if (cache is not null)
        {
            var readOnly = SharedDirectories(options).Where(x => x.Setting != "Terraform:KubernetesJobs:PluginCacheDirectory").ToList();
            if (plugins is not null && Relative(volume, plugins) is not null)
                readOnly.Add(("Terraform:PluginDirectory", pluginDirectory));

            foreach (var (setting, configured) in readOnly)
            {
                var path = Normalize(configured);
                if (path is not null && (Relative(cache, path) is not null || Relative(path, cache) is not null))
                {
                    errors.Add($"{setting} (\"{configured}\") must not be, hold or be inside Terraform:KubernetesJobs:PluginCacheDirectory " +
                        $"(\"{options.PluginCacheDirectory}\"): the cache is mounted writable, so it would be too.");
                }
            }
        }

        return errors;
    }

    /// <summary>
    /// The mounts of <paramref name="volumeName"/> for a job of <paramref name="workspaceId"/>.
    /// <paramref name="baseSubPath"/> is the part of the volume mounted at
    /// <see cref="KubernetesJobOptions.VolumeMountPath"/>, empty for the whole volume.
    /// Assumes <see cref="Validate"/> found no problems.
    /// </summary>
    public static List<V1VolumeMount> Mounts(KubernetesJobOptions options, string pluginDirectory, string volumeName, string baseSubPath, Guid workspaceId)
    {
        if (!options.IsolateWorkspaces)
        {
            return
            [
                new V1VolumeMount
                {
                    Name = volumeName,
                    MountPath = options.VolumeMountPath,
                    SubPath = string.IsNullOrEmpty(baseSubPath) ? null : baseSubPath,
                }
            ];
        }

        var volume = Normalize(options.VolumeMountPath);
        var workspacePath = WorkingDirectory(options, workspaceId);

        var mounts = new List<V1VolumeMount> { Mount(volumeName, baseSubPath, volume, workspacePath, readOnly: false) };

        var cache = Normalize(options.PluginCacheDirectory);
        if (cache is not null)
        {
            mounts.Add(Mount(volumeName, baseSubPath, volume, cache, readOnly: false));
        }

        var readOnly = (options.ReadOnlyDirectories ?? []).Select(Normalize).ToList();
        var plugins = Normalize(pluginDirectory);
        if (plugins is not null && Relative(volume, plugins) is not null)
        {
            readOnly.Add(plugins);
        }

        foreach (var path in readOnly.Where(x => x is not null).Distinct(StringComparer.Ordinal))
        {
            mounts.Add(Mount(volumeName, baseSubPath, volume, path, readOnly: true));
        }

        return mounts;
    }

    /// <summary>The job's working directory: its workspace folder under the root working directory.</summary>
    public static string WorkingDirectory(KubernetesJobOptions options, Guid workspaceId)
    {
        var root = Normalize(options.RootWorkingDirectory) ?? options.RootWorkingDirectory?.TrimEnd('/');
        return $"{root}/{workspaceId}";
    }

    private static IEnumerable<(string Setting, string Path)> SharedDirectories(KubernetesJobOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.PluginCacheDirectory))
            yield return ("Terraform:KubernetesJobs:PluginCacheDirectory", options.PluginCacheDirectory);

        foreach (var (path, i) in (options.ReadOnlyDirectories ?? []).Select((x, i) => (x, i)))
        {
            if (!string.IsNullOrWhiteSpace(path))
                yield return ($"Terraform:KubernetesJobs:ReadOnlyDirectories:{i}", path);
        }
    }

    private static void CheckShared(List<string> errors, string setting, string configured, string volume, string root)
    {
        var path = Normalize(configured);

        if (path is null || string.IsNullOrEmpty(Relative(volume, path)))
        {
            errors.Add($"{setting} (\"{configured}\") must be a folder inside Terraform:KubernetesJobs:VolumeMountPath (\"{volume}\").");
            return;
        }

        // Every job mounts a shared folder, so one holding or inside the workspaces would share them.
        if (Relative(path, root) is not null || Relative(root, path) is not null)
        {
            errors.Add($"{setting} (\"{configured}\") must not hold, or be inside, Terraform:KubernetesJobs:RootWorkingDirectory (\"{root}\"): " +
                "every job would see the other workspaces' files.");
        }
    }

    private static V1VolumeMount Mount(string volumeName, string baseSubPath, string volume, string path, bool readOnly) => new()
    {
        Name = volumeName,
        MountPath = path,
        SubPath = Join(baseSubPath, Relative(volume, path)),
        ReadOnlyProperty = readOnly ? true : null,
    };

    /// <summary>
    /// An absolute POSIX path without a trailing separator, or null if <paramref name="path"/>
    /// isn't one or has an empty, <c>.</c> or <c>..</c> segment.
    /// </summary>
    internal static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        path = path.Trim();

        if (!path.StartsWith('/'))
            return null;

        var trimmed = path.TrimEnd('/');

        if (trimmed.Length == 0)
            return "/";

        var segments = trimmed[1..].Split('/');

        if (segments.Any(x => x.Length == 0 || x == "." || x == ".."))
            return null;

        return trimmed;
    }

    /// <summary>
    /// An absolute POSIX path as the node resolves it: repeated separators and <c>.</c> segments dropped
    /// and <c>..</c> applied. Null if it isn't absolute. Symbolic links can't be resolved from here.
    /// </summary>
    internal static string Canonical(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.Trim().StartsWith('/'))
            return null;

        var segments = new List<string>();

        foreach (var segment in path.Trim().Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;

            if (segment == "..")
            {
                if (segments.Count > 0)
                    segments.RemoveAt(segments.Count - 1);
            }
            else
            {
                segments.Add(segment);
            }
        }

        return "/" + string.Join('/', segments);
    }

    /// <summary>
    /// <paramref name="path"/> relative to <paramref name="parent"/>: empty when they are the same,
    /// null when it isn't inside. Both must be normalized.
    /// </summary>
    internal static string Relative(string parent, string path)
    {
        if (parent is null || path is null)
            return null;

        if (path == parent)
            return string.Empty;

        if (parent == "/")
            return path[1..];

        return path.StartsWith(parent + "/", StringComparison.Ordinal) ? path[(parent.Length + 1)..] : null;
    }

    private static string Join(params string[] parts) =>
        string.Join('/', parts.Where(x => !string.IsNullOrEmpty(x)).Select(x => x.Trim('/')).Where(x => x.Length > 0));
}
