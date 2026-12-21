// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.IO;
using System.Threading.Tasks;

namespace Caster.Api.Domain.Models;

/// <summary>
/// Reads files back from a workspace's working folder after Terraform ran in it. A run's Terraform can write
/// anything in that folder, symbolic links included, and in Kubernetes job mode the API mounts the whole shared
/// volume while the job mounts only its own folder: a link the job leaves would have the API read another
/// workspace's files as this workspace's. So only a file reached without passing through a link is read, and
/// anything else counts as not there. Terraform's own links, to its providers under <c>.terraform</c>, are
/// followed by Terraform in the job, never through this.
/// </summary>
public static class WorkspaceFolder
{
    /// <summary>Whether <paramref name="relativePath"/> is a file in <paramref name="workingDir"/> that would be read.</summary>
    public static bool FileExists(string workingDir, string relativePath) =>
        Resolve(workingDir, relativePath) is not null;

    /// <summary>The text of <paramref name="relativePath"/> in <paramref name="workingDir"/>, or null if it isn't a file there.</summary>
    public static async Task<string> ReadAllTextAsync(string workingDir, string relativePath) =>
        Resolve(workingDir, relativePath) is { } file ? await System.IO.File.ReadAllTextAsync(file.FullName) : null;

    /// <summary>The file, if each step from <paramref name="workingDir"/> to it is there and none is a link.</summary>
    private static FileInfo Resolve(string workingDir, string relativePath)
    {
        var path = workingDir;

        if (IsLink(path))
            return null;

        foreach (var step in relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (step is "." or "..")
                return null;

            path = Path.Combine(path, step);

            if (IsLink(path))
                return null;
        }

        var file = new FileInfo(path);
        return file.Exists ? file : null;
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;
}
