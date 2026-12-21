// Copyright 2021 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Caster.Api.Infrastructure.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Caster.Api.Domain.Models
{
    public class Workspace : IEntity
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }

        public string Name { get; set; }

        public Guid DirectoryId { get; set; }
        public virtual Directory Directory { get; set; }

        public string State { get; set; }

        public string StateBackup { get; set; }

        /// <summary>
        /// The <c>.terraform.lock.hcl</c> the last successful init wrote, written back before the
        /// next run like state. With it, Terraform checks providers taken from the shared plugin
        /// cache against the checksums recorded when they were first installed. Null when init
        /// wrote none (Terraform before 0.14).
        /// </summary>
        public string LockFile { get; set; }

        public DateTime? LastSynced { get; set; }

        public string[] SyncErrors { get; set; }

        public bool DynamicHost { get; set; }

        public Guid? HostId { get; set; }
        public virtual Host Host { get; set; }

        public string TerraformVersion { get; set; }

        public int? Parallelism { get; set; }

        public int? AzureDestroyFailureThreshold { get; set; }

        /// <summary>
        /// JSON of the <see cref="TopologyNodeLayout"/>s people have set in the
        /// topology view, by node id, or null when nobody has.
        /// </summary>
        public string TopologyLayout { get; set; }

        public virtual ICollection<Run> Runs { get; set; } = new List<Run>();
        public virtual ICollection<File> Files { get; set; } = new List<File>();

        public bool IsDefault
        {
            get
            {
                return Name.ToLower() == "default";
            }
        }

        public Workspace() { }

        public Workspace(string name, Directory directory)
        {
            this.Name = name;

            if (directory != null)
            {
                this.Directory = directory;
                this.DirectoryId = directory.Id;
            }
        }

        private const string StateFileName = "terraform.tfstate";
        public const string LockFileName = ".terraform.lock.hcl";
        private const string StateFileBackupName = "terraform.tfstate.backup";
        private const string StateFileDirectory = "terraform.tfstate.d";

        public State GetState()
        {
            if (this.State == null)
                return new State();

            return JsonSerializer.Deserialize<State>(this.State, DefaultJsonSettings.Settings);
        }

        public State GetStateBackup()
        {
            if (this.StateBackup == null)
                return new State();

            return JsonSerializer.Deserialize<State>(this.StateBackup, DefaultJsonSettings.Settings);
        }

        public Resource[] GetRemovedResources()
        {
            var state = this.GetState();
            var previousState = this.GetStateBackup();

            var resources = state.GetResources();
            var previousResources = previousState.GetResources();

            var removedResources = new List<Resource>();

            foreach (var resource in previousResources)
            {
                if (!resources.Any(r => r.Id == resource.Id))
                {
                    removedResources.Add(resource);
                }
            }

            return removedResources.ToArray();
        }

        public void CleanupFileSystem(string basePath)
        {
            var workingDir = GetPath(basePath);

            if (System.IO.Directory.Exists(workingDir))
            {
                this.DeleteDirectory(workingDir);
            }
        }

        public string GetPath(string basePath)
        {
            return Path.Combine(basePath, Id.ToString());
        }

        public string GetStatePath(string basePath, bool backupState)
        {
            var stateFileName = backupState ? Workspace.StateFileBackupName : Workspace.StateFileName;

            if (this.IsDefault)
            {
                return Path.Combine(basePath, stateFileName);
            }
            else
            {
                return GetContainedPath(basePath, Path.Combine(Workspace.StateFileDirectory, this.Name, stateFileName));
            }
        }

        public async Task PrepareFileSystem(string workingDir, IEnumerable<File> files)
        {
            // Remove any previous runs
            if (System.IO.Directory.Exists(workingDir))
            {
                this.DeleteDirectory(workingDir);
            }

            System.IO.Directory.CreateDirectory(workingDir);

            // Write Files
            var hasOwnLockFile = false;

            foreach (File file in files)
            {
                var filePath = GetContainedPath(workingDir, file.Name);
                using (var writer = System.IO.File.CreateText(filePath))
                {
                    await writer.WriteLineAsync(file.Content);
                }

                hasOwnLockFile |= file.Name == LockFileName;
            }

            // A lock file among the workspace's files is the authors' own and wins. Otherwise
            // the one saved by the last init is written back as it was.
            if (hasOwnLockFile)
            {
                this.LockFile = null;
            }
            else if (this.LockFile is not null)
            {
                await System.IO.File.WriteAllTextAsync(GetContainedPath(workingDir, LockFileName), this.LockFile);
            }

            // Write State files
            if (this.IsDefault)
            {
                if (!string.IsNullOrEmpty(this.State))
                {
                    var statePath = this.GetStatePath(workingDir, backupState: false);
                    using (var writer = System.IO.File.CreateText(statePath))
                    {
                        await writer.WriteLineAsync(this.State);
                    }
                }

                if (!string.IsNullOrEmpty(this.StateBackup))
                {
                    var stateBackupPath = this.GetStatePath(workingDir, backupState: true);
                    using (var writer = System.IO.File.CreateText(stateBackupPath))
                    {
                        await writer.WriteLineAsync(this.StateBackup);
                    }
                }
            }
            else
            {
                var workspaceStateDir = GetContainedPath(workingDir, Path.Combine(Workspace.StateFileDirectory, this.Name));
                System.IO.Directory.CreateDirectory(workspaceStateDir);

                if (!string.IsNullOrEmpty(this.State))
                {
                    var statePath = this.GetStatePath(workingDir, backupState: false);
                    using (var writer = System.IO.File.CreateText(statePath))
                    {
                        await writer.WriteLineAsync(this.State);
                    }

                    if (!string.IsNullOrEmpty(this.StateBackup))
                    {
                        var stateBackupPath = this.GetStatePath(workingDir, backupState: true);
                        using (var writer = System.IO.File.CreateText(stateBackupPath))
                        {
                            await writer.WriteLineAsync(this.StateBackup);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Combines a name with the working directory, ensuring the result stays inside of it.
        /// </summary>
        private static string GetContainedPath(string workingDir, string name)
        {
            var path = Path.Combine(workingDir, name);
            var root = Path.GetFullPath(workingDir);

            // The working directory may or may not already end in a separator, and the
            // separator has to be part of the comparison so that a sibling directory with
            // a matching prefix is not treated as being inside of it.
            if (!Path.EndsInDirectorySeparator(root))
            {
                root += Path.DirectorySeparatorChar;
            }

            if (!Path.GetFullPath(path).StartsWith(root, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"The name '{name}' resolves to a path outside of the Workspace directory.");
            }

            return path;
        }

        private void DeleteDirectory(string path)
        {
            var directory = new DirectoryInfo(path) { Attributes = FileAttributes.Normal };

            // To avoid errors if read-only files are in the directory.
            // This seems to happen sometimes when modules are downloaded from git.
            // Links are skipped, and not followed: setting a link's attributes changes what it points to,
            // which can be outside the directory. Delete removes a link without following it.
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };

            foreach (var info in directory.EnumerateFileSystemInfos("*", options))
            {
                if (info.Attributes != FileAttributes.Normal)
                {
                    info.Attributes = FileAttributes.Normal;
                }
            }

            directory.Delete(true);
        }

        public async Task<bool> RetrieveState(string workingDir)
        {
            bool success = false;
            bool includeBackup = false;

            string state = null;
            string stateBackup = null;
            // Read through WorkspaceFolder: the run's Terraform could have left a link in place of either.
            string statePath = Path.GetRelativePath(workingDir, this.GetStatePath(workingDir, backupState: false));
            string stateBackupPath = Path.GetRelativePath(workingDir, this.GetStatePath(workingDir, backupState: true));

            if (WorkspaceFolder.FileExists(workingDir, statePath))
            {
                state = await WorkspaceFolder.ReadAllTextAsync(workingDir, statePath);
            }

            if (WorkspaceFolder.FileExists(workingDir, stateBackupPath))
            {
                includeBackup = true;
                stateBackup = await WorkspaceFolder.ReadAllTextAsync(workingDir, stateBackupPath);
            }

            if (!string.IsNullOrEmpty(state))
            {
                if (includeBackup)
                {
                    if (!string.IsNullOrEmpty(stateBackup))
                    {
                        this.StateBackup = stateBackup;
                    }
                    else
                    {
                        return false;
                    }
                }

                this.State = state;
                success = true;
            }

            return success;
        }

        public bool PlanExists(string workingDir)
        {
            return System.IO.File.Exists(Path.Combine(workingDir, "plan"));
        }
    }

    public class WorkspaceConfiguration : IEntityTypeConfiguration<Workspace>
    {
        public void Configure(EntityTypeBuilder<Workspace> builder)
        {
            builder
                .Property<string[]>(w => w.SyncErrors)
                .HasConversion(
                    list => String.Join('\n', list),
                    str => str.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                );

            builder.HasIndex(r => r.DirectoryId);

            builder
                .HasOne(w => w.Directory)
                .WithMany(d => d.Workspaces)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);
        }
    }
}
