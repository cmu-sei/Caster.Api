// Copyright 2021 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Collections.Generic;
using k8s.Models;

namespace Caster.Api.Infrastructure.Options;

public class TerraformOptions
{
    public string BinaryPath { get; set; }
    public string DefaultVersion { get; set; }
    public string PluginDirectory { get; set; }
    public string RootWorkingDirectory { get; set; }
    public double OutputSaveInterval { get; set; }
    public string GitlabApiUrl { get; set; }
    public string GitlabToken { get; set; }
    public int? GitlabGroupId { get; set; }

    /// <summary>
    /// Whether the legacy Gitlab source is in use. Both keys are required: the
    /// group id names what to list, and the api url is what the "gitlab" http
    /// client is pointed at, which throws on an empty string.
    /// </summary>
    public bool GitlabSourceConfigured => GitlabGroupId.HasValue && !string.IsNullOrWhiteSpace(GitlabApiUrl);

    /// <summary>
    /// Plain git repositories to discover Terraform Modules in, in addition to
    /// the legacy Gitlab group named by <see cref="GitlabApiUrl"/> and
    /// <see cref="GitlabGroupId"/>. The two are independent: configuring either
    /// one, both, or neither are all valid, and an existing Gitlab-only
    /// deployment needs no change here.
    /// </summary>
    public ModuleSourceOptions[] ModuleSources { get; set; } = [];

    /// <summary>Which Modules a project may use: see <see cref="ModuleScopeOptions"/>.</summary>
    public ModuleScopeOptions ModuleScopes { get; set; } = new();

    /// <summary>
    /// Seconds any single git command (ls-remote, clone, log) may run before it
    /// is killed. Guards against a module source that accepts a connection and
    /// then never answers. 0 or less means no timeout.
    /// </summary>
    public int ModuleSourceTimeoutSeconds { get; set; } = 120;

    public int StateRetryCount { get; set; }
    public int StateRetryIntervalSeconds { get; set; }
    public int? AzureDestroyFailureThreshhold { get; set; }
    public int MaxParallelism { get; set; }
    public bool SelectWorkspace { get; set; }

    /// <summary>
    /// Read each successful plan's machines and networks for the Topology view.
    /// Costs one <c>terraform show -json</c> per plan. In Kubernetes job mode it
    /// runs in the plan's own job and writes a file in the workspace folder, so
    /// the sensitive values it holds never reach the pod's log.
    /// </summary>
    public bool GenerateTopology { get; set; } = true;

    public TopologyOptions Topology { get; set; } = new();

    /// <summary>
    /// Maximum number of simultaneous terraform operations (plans + applies).
    /// 0 = unlimited. Applies are prioritized over plans when queued.
    /// </summary>
    public int MaxConcurrentRuns { get; set; }

    public KubernetesJobOptions KubernetesJobs { get; set; } = new();
    public EnvironmentVariableOptions EnvironmentVariables { get; set; } = new();
    public SecretOptions Secrets { get; set; } = new();
}

public class KubernetesJobOptions
{
    public bool Enabled { get; set; }
    public string Namespace { get; set; }
    public string Context { get; set; }

    public bool UseHostVolume { get; set; }
    public string HostVolumePath { get; set; }

    public string PersistentVolumeClaimName { get; set; }
    public string VolumeMountPath { get; set; }
    public string VolumeMountSubPath { get; set; }

    /// <summary>
    /// The root working directory inside the kubernetes pod running the job
    /// </summary>
    public string RootWorkingDirectory { get; set; }

    /// <summary>
    /// Mount only the job's own workspace folder of the shared volume, not the whole volume, so
    /// a project's Terraform can't read or change another workspace's state and plan files. On
    /// by default. <see cref="RootWorkingDirectory"/> must then be inside <see cref="VolumeMountPath"/>.
    /// </summary>
    public bool IsolateWorkspaces { get; set; } = true;

    /// <summary>
    /// The Terraform plugin cache (<c>plugin_cache_dir</c> or <c>TF_PLUGIN_CACHE_DIR</c>) inside
    /// <see cref="VolumeMountPath"/>, mounted writable into every job when
    /// <see cref="IsolateWorkspaces"/> is on. Empty mounts no cache.
    /// </summary>
    public string PluginCacheDirectory { get; set; }

    /// <summary>
    /// Folders inside <see cref="VolumeMountPath"/> that every job mounts read-only when
    /// <see cref="IsolateWorkspaces"/> is on, such as a <c>filesystem_mirror</c> of providers.
    /// <see cref="TerraformOptions.PluginDirectory"/> is added when it is inside the volume.
    /// Read-only, so one project's run can't replace a provider another project's run executes.
    /// </summary>
    public string[] ReadOnlyDirectories { get; set; } = [];

    public string ImageRegistry { get; set; }
    public string ImageName { get; set; }
    public string[] ImageTags { get; set; }
    public bool QueryImageTags { get; set; }
    public int QueryImageTagsMinutes { get; set; }
    public string QueryImageTagsRegex { get; set; }

    public ConfigMap[] ConfigMaps { get; set; } = [];

    /// <summary>
    /// Path to a YAML file defining a V1Job template. Takes precedence over JobTemplateYaml.
    /// Caster uses this as a base and overrides only the properties it needs to control.
    /// </summary>
    public string JobTemplateFile { get; set; }

    /// <summary>
    /// Inline YAML string defining a V1Job template. Caster uses this as a base
    /// and overrides only the properties it needs to control.
    /// </summary>
    public string JobTemplateYaml { get; set; }

    /// <summary>
    /// Maximum seconds to wait for a pod to become ready. 0 = no timeout. Default: 120.
    /// </summary>
    public int PodReadyTimeoutSeconds { get; set; } = 120;

}

public class EnvironmentVariableOptions
{
    /// <summary>
    /// Pass every API environment variable to every run, except those matching
    /// <see cref="SecretOptions.Patterns"/>. Off by default: the API's environment
    /// holds its own database connection string, OIDC client secret and GitLab token.
    /// </summary>
    public bool InheritAll { get; set; }
    public string[] Inherit { get; set; } = [];
    public Dictionary<string, string> Direct { get; set; } = [];
}

public class SecretOptions
{
    /// <summary>
    /// Regular expressions naming the API environment variables that hold secrets.
    /// A matching variable never reaches a run through
    /// <see cref="EnvironmentVariableOptions.Inherit"/> or <see cref="EnvironmentVariableOptions.InheritAll"/>;
    /// it only reaches the projects an Environment Set gives it to.
    /// The shipped default (appsettings.json) is <c>^CASTER_SECRET_</c>. No default is set here,
    /// because the configuration binder appends to an array that already holds values.
    /// </summary>
    public string[] Patterns { get; set; } = [];

    /// <summary>
    /// The shortest secret value Caster will pass to a run. Output is masked by replacing
    /// every occurrence of a secret, so a short one ("1", "true", "lab") would also replace
    /// ordinary text, and corrupt the JSON Caster reads from Terraform. A run whose secret is
    /// shorter fails before Terraform starts. Lowering this risks that corruption.
    /// </summary>
    public int MinimumMaskedLength { get; set; } = Caster.Api.Domain.Services.EnvironmentSets.EnvironmentSetRules.DefaultMinimumMaskedLength;
}

public class ConfigMap
{
    public string Name { get; set; }
    public string MountPath { get; set; }
    public string SubPath { get; set; }
}
