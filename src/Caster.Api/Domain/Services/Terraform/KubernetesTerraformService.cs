// Copyright 2021 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Domain.Models;
using Caster.Api.Infrastructure.Exceptions;
using Caster.Api.Infrastructure.Extensions;
using Caster.Api.Infrastructure.Options;
using Caster.Api.Infrastructure.Utilities;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Logging;

namespace Caster.Api.Domain.Services.Terraform;

public class KubernetesTerraformService : BaseTerraformService
{
    private readonly ILogger<KubernetesTerraformService> _logger;
    private readonly IKubernetes _k8sClient;
    private readonly IImageTagService _imageTagService;
    private readonly BackoffTracker _backoffTracker = new(60);

    public override bool EnableOutputTimer => false;
    public override bool SupportsResume => true;

    private const string _appName = "caster";
    private const string _appLabel = "app";
    private const string _workspaceIdLabel = "workspaceId";
    private const string _workspaceNameLabel = "workspaceName";
    private const string _hostVolumeName = "host-vol";

    public KubernetesTerraformService(TerraformOptions options, ILogger<KubernetesTerraformService> logger, IKubernetes k8sClient, IImageTagService imageTagService, ITerraformEnvironmentBuilder environmentBuilder) : base(options, environmentBuilder)
    {
        _logger = logger;
        _k8sClient = k8sClient;
        _imageTagService = imageTagService;
    }

    protected override async Task<TerraformResult> RunCore(Workspace workspace,
                                                           IEnumerable<string> argumentList,
                                                           TerraformEnvironment environment,
                                                           Action<string> outputHandler,
                                                           bool resume,
                                                           Func<string, Task> finalizer,
                                                           bool redirectStandardError,
                                                           string shellScript)
    {
        int exitCode = -1;
        StringBuilder outputBuilder = new StringBuilder();

        var jobName = GetJobName(workspace);
        IKubernetes client = _k8sClient;

        // Check for existing Job
        V1Job job;
        var existingJob = await _k8sClient.BatchV1.ListNamespacedJobAsync(_options.KubernetesJobs.Namespace, labelSelector: $"{_appLabel}={_appName},{_workspaceIdLabel}={workspace.Id}");

        if (existingJob.Items.Count == 0)
        {
            if (resume)
            {
                return new TerraformResult()
                {
                    ExitCode = 0,
                    Output = string.Empty
                };
            }

            // A job already running is reattached to above whatever the sets say now; a new
            // one must not start without its credentials.
            if (!environment.IsValid)
            {
                return EnvironmentFailure(environment, outputHandler);
            }

            var jobTemplate = GetJobTemplate();
            var securityContext = await GetSecurityContext(jobTemplate);
            var envVars = GetEnvironmentVariables(environment);

            var jobRequest = BuildJob(jobTemplate, workspace, argumentList, shellScript, securityContext, envVars);

            try
            {
                job = await client.BatchV1.CreateNamespacedJobAsync(jobRequest, _options.KubernetesJobs.Namespace);
                _logger.LogInformation("Job {jobName} created successfully.", jobName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Job Error");
                outputHandler?.Invoke("Failed to create job");

                return new TerraformResult()
                {
                    ExitCode = -1,
                    Output = "Failed to create job"
                };
            }
        }
        else
        {
            job = existingJob.Items.SingleOrDefault()
                ?? throw new InvalidOperationException("No job found.");

            var container = job.Spec?.Template?.Spec?.Containers?.SingleOrDefault()
                ?? throw new InvalidOperationException("Job does not contain exactly one container.");

            // After an API restart the job may carry secrets today's environment no longer gives:
            // a credential rotated mid-run, or one whose secret, entry or set has gone since. They
            // are literal in the job spec, so every value that isn't a plain one known today is masked.
            environment.Masker = environment.Masker.With(JobValuesToMask(container, environment));

            var jobArg = container.Args?.FirstOrDefault();
            var expectedArg = argumentList?.FirstOrDefault();

            if (jobArg is not null && expectedArg is not null)
            {
                if (!string.Equals(jobArg, expectedArg, StringComparison.Ordinal))
                {
                    throw new TerraformCommandConflictException(jobArg);
                }
            }
        }

        try
        {
            var (pod, failureReason) = await WaitForPodReady(job);

            if (pod == null)
            {
                await EnsureJobDeleted(job.Metadata.Name, job.Metadata.NamespaceProperty);
                var message = failureReason ?? "Job no longer exists";
                outputHandler?.Invoke(message);
                return new TerraformResult { ExitCode = -1, Output = message };
            }

            bool needsFullReRead = await StreamJobLogs(pod, job, outputHandler, outputBuilder);

            bool podDeleted = false;
            if (needsFullReRead)
            {
                outputBuilder.Clear();
                podDeleted = await CollectFinalLogs(pod, outputBuilder);
            }

            bool finalizerComplete = false;
            _backoffTracker.Reset();

            while (!finalizerComplete)
            {
                try
                {
                    await (finalizer?.Invoke(outputBuilder.ToString()) ?? Task.CompletedTask);
                    finalizerComplete = true;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in finalizer for {jobName}, retrying...", job.Metadata.Name);
                    await _backoffTracker.WaitAsync();
                }
            }

            if (!podDeleted)
            {
                exitCode = await GetExitCode(pod);
            }

            await EnsureJobDeleted(job.Metadata.Name, job.Metadata.NamespaceProperty);

            _logger.LogInformation("Job confirmed deleted - {jobName}", jobName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Critical Job Error");
            throw;
        }

        return new TerraformResult
        {
            Output = outputBuilder.ToString(),
            ExitCode = exitCode
        };
    }

    /// <summary>
    /// The values the job's container was given, except those today's environment gives the same
    /// variable as a plain value. Fails closed: whatever has changed since the job started is masked,
    /// as nothing records which of its variables were secrets then.
    /// </summary>
    public static IEnumerable<string> JobValuesToMask(V1Container container, TerraformEnvironment environment) =>
        (container.Env ?? [])
            .Where(x => !string.IsNullOrEmpty(x.Value) && !IsKnownPlainValue(x, environment))
            .Select(x => x.Value);

    private static bool IsKnownPlainValue(V1EnvVar variable, TerraformEnvironment environment) =>
        variable.Name is not null
        && !environment.SecretNames.Contains(variable.Name)
        && environment.Variables.TryGetValue(variable.Name, out var value)
        && string.Equals(value, variable.Value, StringComparison.Ordinal);

    private string GetImage(Workspace workspace)
    {
        var version = string.IsNullOrEmpty(workspace.TerraformVersion) ?
            _options.DefaultVersion :
            workspace.TerraformVersion;

        if (IsValidVersion(version))
        {
            return $"{_options.KubernetesJobs.ImageName}:{version}";
        }
        else
        {
            throw new ArgumentException("Unauthorized version specified.");
        }
    }

    public override bool IsValidVersion(string version)
    {
        return _imageTagService.GetTags().Contains(version);
    }

    public override IEnumerable<string> GetVersions()
    {
        return _imageTagService.GetTags();
    }

    public override async Task<TerraformResult> CancelRun(Workspace workspace, bool force)
    {
        var jobName = GetJobName(workspace);

        var job = await _k8sClient.BatchV1.ReadNamespacedJobAsync(jobName, _options.KubernetesJobs.Namespace);

        if (job == null)
        {
            _logger.LogDebug("Couldn't find job to cancel");
            return new TerraformResult { ExitCode = 0, Output = "Job not found - may have already completed" };
        }
        else
        {
            var options = new V1DeleteOptions
            {
                PropagationPolicy = "Foreground",
                GracePeriodSeconds = long.MaxValue
            };

            if (force)
            {
                options.GracePeriodSeconds = 0;
            }

            await _k8sClient.BatchV1.DeleteNamespacedJobAsync(
                            job.Metadata.Name,
                            job.Metadata.NamespaceProperty,
                            options);

            return new TerraformResult
            {
                ExitCode = 0,
                Output = ""
            };
        }
    }

    public override async Task<IEnumerable<Guid>> GetActiveWorkspaces()
    {
        var jobs = await _k8sClient.BatchV1.ListNamespacedJobAsync(_options.KubernetesJobs.Namespace, labelSelector: $"{_appLabel}={_appName}");

        var workspaceIds = jobs.Items
            .Where(x => x.Metadata?.Labels != null && x.Metadata.Labels.ContainsKey(_workspaceIdLabel))
            .Select(x => x.Metadata.Labels[_workspaceIdLabel])
            .Select(x => Guid.TryParse(x, out var guid) ? guid : (Guid?)null)
            .Where(x => x.HasValue)
            .Select(x => x.Value)
            .ToList();

        return workspaceIds;
    }

    protected override string GetBasePath(Workspace workspace) => workspace.GetPath(_options.KubernetesJobs.RootWorkingDirectory);

    protected override bool WritesPlanJsonInPlan => true;

    /// <summary>
    /// Reads the plan's JSON from the workspace folder, where the plan's job wrote it, then deletes
    /// it. A job's stdout is its pod's log, so the JSON is never printed there. A plan whose job
    /// didn't write the file (one started by an earlier version) gets one more job that writes it.
    /// </summary>
    public override async Task<TerraformResult> GetPlanJson(Workspace workspace)
    {
        var workingDir = workspace.GetPath(_options.RootWorkingDirectory);
        var path = Path.Combine(workingDir, PlanJsonScripts.FileName);

        // Read through WorkspaceFolder: the job could have left a link in place of the file.
        if (!WorkspaceFolder.FileExists(workingDir, PlanJsonScripts.FileName))
        {
            var show = await Run(workspace, ["show", "-json", "plan"], null, redirectStandardError: false, shellScript: PlanJsonScripts.Show);

            if (show.IsError || !WorkspaceFolder.FileExists(workingDir, PlanJsonScripts.FileName))
            {
                return new TerraformResult { ExitCode = show.IsError ? show.ExitCode : -1, Output = string.Empty };
            }
        }

        try
        {
            var json = await WorkspaceFolder.ReadAllTextAsync(workingDir, PlanJsonScripts.FileName);
            var masker = await GetMasker(workspace);

            return new TerraformResult { ExitCode = 0, Output = masker.Apply(json) };
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private async Task<(V1Pod Pod, string FailureReason)> WaitForPodReady(V1Job job)
    {
        _backoffTracker.Reset();
        V1Pod pod = null;
        V1Pod lastPodState = null;

        var timeoutSeconds = _options.KubernetesJobs.PodReadyTimeoutSeconds;
        using var timeoutCts = timeoutSeconds > 0
            ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds))
            : new CancellationTokenSource();

        while (pod == null)
        {
            try
            {
                await foreach (var (type, p) in _k8sClient.CoreV1.WatchListNamespacedPodAsync(
                    job.Metadata.NamespaceProperty,
                    labelSelector: $"job-name={job.Metadata.Name}",
                    cancellationToken: timeoutCts.Token))
                {
                    lastPodState = p;

                    if (type == WatchEventType.Deleted ||
                        p.Status?.Phase is "Running" or "Succeeded" or "Failed")
                    {
                        pod = p;
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                var events = await GetPodEvents(lastPodState);
                var message = $"Timed out after {timeoutSeconds}s waiting for pod to become ready";

                if (!string.IsNullOrEmpty(events))
                {
                    message += $"\nPod events:\n{events}";
                }

                _logger.LogError("{message}", message);
                return (null, message);
            }
            catch (Exception ex)
            {
                if (await JobExists(job.Metadata.Name, job.Metadata.NamespaceProperty))
                {
                    _logger.LogWarning(ex, "Error watching for pod, retrying...");
                    await _backoffTracker.WaitAsync(timeoutCts.Token);
                }
                else
                {
                    return (null, null);
                }
            }
        }

        _logger.LogDebug("Pod {podName} ready for logs", pod.Metadata.Name);
        return (pod, null);
    }

    private async Task<string> GetPodEvents(V1Pod pod)
    {
        if (pod?.Metadata?.Name == null) return string.Empty;

        try
        {
            var events = await _k8sClient.CoreV1.ListNamespacedEventAsync(
                pod.Metadata.NamespaceProperty,
                fieldSelector: $"involvedObject.name={pod.Metadata.Name},involvedObject.kind=Pod");

            return string.Join("\n", events.Items
                .Where(e => e.Type == "Warning")
                .OrderByDescending(e => e.LastTimestamp)
                .Take(5)
                .Select(e => $"[{e.Reason}] {e.Message}"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to retrieve pod events");
            return string.Empty;
        }
    }

    /// <summary>
    /// Streams job logs to outputHandler and accumulates them in outputBuilder.
    /// Returns true if a reconnection occurred and a full re-read is needed for complete output.
    /// </summary>
    private async Task<bool> StreamJobLogs(V1Pod pod, V1Job job, Action<string> outputHandler, StringBuilder outputBuilder)
    {
        _backoffTracker.Reset();
        var lastTimestamp = DateTime.UtcNow;
        var completed = false;
        var hadReconnection = false;

        while (!completed)
        {
            try
            {
                int seconds = Math.Max(0, (int)(DateTime.UtcNow - lastTimestamp).TotalSeconds);

                using var logStream = await _k8sClient.CoreV1.ReadNamespacedPodLogAsync(
                    pod.Metadata.Name,
                    job.Metadata.NamespaceProperty,
                    follow: true,
                    sinceSeconds: seconds > 0 ? seconds : null);

                using var reader = new StreamReader(logStream);
                string line;
                while ((line = await reader.ReadLineAsync()) != null)
                {
                    outputHandler?.Invoke(line);
                    outputBuilder.AppendLine(line);
                    lastTimestamp = DateTime.UtcNow;
                }

                // Check if job already completed before setting up a watch
                var currentStatus = await _k8sClient.BatchV1.ReadNamespacedJobStatusAsync(
                    job.Metadata.Name, job.Metadata.NamespaceProperty);

                if (currentStatus?.Status?.Succeeded > 0 || currentStatus?.Status?.Failed > 0)
                {
                    _logger.LogDebug("Job {jobName} already completed", job.Metadata.Name);
                    completed = true;
                    break;
                }

                // Watch from the resourceVersion we just read — no gap possible
                var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                await foreach (var (type, item) in _k8sClient.BatchV1.WatchListNamespacedJobAsync(
                    job.Metadata.NamespaceProperty,
                    fieldSelector: $"metadata.name={job.Metadata.Name}",
                    resourceVersion: currentStatus.Metadata.ResourceVersion,
                    cancellationToken: cts.Token))
                {
                    if (item.Status?.Succeeded > 0)
                    {
                        _logger.LogDebug("Job {jobName} completed successfully", job.Metadata.Name);
                        completed = true;
                        break;
                    }
                    else if (item.Status?.Failed > 0)
                    {
                        _logger.LogDebug("Job {jobName} failed", job.Metadata.Name);
                        completed = true;
                        break;
                    }
                    else if (type == WatchEventType.Deleted)
                    {
                        _logger.LogDebug("Job {jobName} was deleted", job.Metadata.Name);
                        completed = true;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                hadReconnection = true;
                _logger.LogWarning(ex, "Exception reading logs, checking job status");

                if (!await JobExists(job.Metadata.Name, job.Metadata.NamespaceProperty))
                {
                    completed = true;
                }
                else
                {
                    try
                    {
                        var status = await _k8sClient.BatchV1.ReadNamespacedJobStatusAsync(
                            job.Metadata.Name, job.Metadata.NamespaceProperty);

                        if (status?.Status?.Succeeded > 0 || status?.Status?.Failed > 0)
                        {
                            completed = true;
                        }
                        else
                        {
                            _logger.LogWarning("Job still running, retrying log stream...");
                            await _backoffTracker.WaitAsync();
                        }
                    }
                    catch (Exception ex2)
                    {
                        _logger.LogWarning(ex2, "Error reading job status, retrying...");
                        await _backoffTracker.WaitAsync();
                    }
                }
            }
        }

        _logger.LogInformation("Log reading finished for job {jobName}", job.Metadata.Name);
        return hadReconnection;
    }

    private async Task<bool> CollectFinalLogs(V1Pod pod, StringBuilder outputBuilder)
    {
        _backoffTracker.Reset();
        bool podDeleted = false;

        while (!podDeleted)
        {
            try
            {
                using var finalLogStream = await _k8sClient.CoreV1.ReadNamespacedPodLogAsync(
                    pod.Metadata.Name,
                    pod.Metadata.NamespaceProperty,
                    follow: false);
                using var reader = new StreamReader(finalLogStream);
                outputBuilder.Append(await reader.ReadToEndAsync());
                break;
            }
            catch (Exception ex)
            {
                if (IsNotFound(ex))
                {
                    _logger.LogDebug("Pod already deleted, skipping remaining operations");
                    podDeleted = true;
                }
                else
                {
                    _logger.LogWarning(ex, "Error reading final logs, retrying...");
                    await _backoffTracker.WaitAsync();
                }
            }
        }

        return podDeleted;
    }

    private async Task<int> GetExitCode(V1Pod pod)
    {
        _backoffTracker.Reset();
        int exitCode = -1;
        while (true)
        {
            try
            {
                pod = await _k8sClient.CoreV1.ReadNamespacedPodAsync(pod.Metadata.Name, pod.Metadata.NamespaceProperty);
                var containerStatus = pod.Status?.ContainerStatuses?.FirstOrDefault();
                if (containerStatus?.State?.Terminated != null)
                {
                    exitCode = containerStatus.State.Terminated.ExitCode;
                    _logger.LogDebug("Job Exit Code: {exitCode}", exitCode);
                }
                break;
            }
            catch (Exception ex)
            {
                if (IsNotFound(ex))
                {
                    _logger.LogDebug("Pod deleted during exit code retrieval");
                    break;
                }
                _logger.LogWarning(ex, "Error retrieving exit code, retrying...");
                await _backoffTracker.WaitAsync();
            }
        }

        return exitCode;
    }

    private async Task EnsureJobDeleted(string jobName, string jobNamespace)
    {
        V1Job job;
        try { job = await _k8sClient.BatchV1.ReadNamespacedJobAsync(jobName, jobNamespace); }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound) { return; }

        _backoffTracker.Reset();
        while (true)
        {
            try
            {
                await _k8sClient.BatchV1.DeleteNamespacedJobAsync(jobName, jobNamespace,
                    new V1DeleteOptions { PropagationPolicy = "Foreground" });
                _logger.LogDebug("Job delete request sent for {jobName}", jobName);
                break;
            }
            catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound) { return; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error deleting job {jobName}, retrying...", jobName);
                await _backoffTracker.WaitAsync();
            }
        }

        // Watch for deletion using resourceVersion from the read
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await foreach (var (type, _) in _k8sClient.BatchV1.WatchListNamespacedJobAsync(
                jobNamespace,
                fieldSelector: $"metadata.name={jobName}",
                resourceVersion: job.Metadata.ResourceVersion,
                cancellationToken: cts.Token))
            {
                if (type == WatchEventType.Deleted)
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Timed out waiting for job {jobName} deletion", jobName);
        }

        _logger.LogDebug("Job {jobName} confirmed deleted", jobName);
    }

    private async Task<bool> JobExists(string jobName, string jobNamespace)
    {
        var checkComplete = false;
        while (!checkComplete)
        {
            try
            {
                await _k8sClient.BatchV1.ReadNamespacedJobAsync(jobName, jobNamespace);
                checkComplete = true;
            }
            catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking Job existence for {jobName}, retrying...", jobName);
                await _backoffTracker.WaitAsync();
            }
        }

        return true;
    }

    private bool IsNotFound(Exception ex)
    {
        return ex is HttpOperationException httpEx &&
               httpEx.Response?.StatusCode == HttpStatusCode.NotFound;
    }

    private async Task<V1PodSecurityContext> GetSecurityContext(V1Job jobTemplate)
    {
        long uid = 1000;
        long gid = 1000;

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var procStatus = await System.IO.File.ReadAllTextAsync("/proc/self/status");
                uid = int.Parse(procStatus
                    .Split('\n')
                    .First(l => l.StartsWith("Uid:"))
                    .Split('\t')[1]);

                gid = int.Parse(procStatus
                    .Split('\n')
                    .First(l => l.StartsWith("Gid:"))
                    .Split('\t')[1]);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Exception getting uid/gid, using defaults.");
            }
        }

        var securityContext = jobTemplate?.Spec?.Template?.Spec?.SecurityContext ?? new V1PodSecurityContext();
        securityContext.RunAsUser ??= uid;
        securityContext.RunAsGroup ??= gid;
        securityContext.RunAsNonRoot ??= true;

        return securityContext;
    }

    /// <summary>
    /// The shared volume, mounted as <see cref="KubernetesJobVolumes"/> says: with workspaces
    /// isolated, only this workspace's folder, the plugin cache and the read-only folders.
    /// </summary>
    private (V1Volume[] Volumes, V1VolumeMount[] VolumeMounts) GetVolumes(Workspace workspace)
    {
        var volumes = new List<V1Volume>();
        var volumeMounts = new List<V1VolumeMount>();

        V1Volume volume;
        string baseSubPath;

        if (_options.KubernetesJobs.UseHostVolume)
        {
            baseSubPath = null;
            volume = new V1Volume
            {
                Name = _hostVolumeName,
                HostPath = new V1HostPathVolumeSource
                {
                    Path = _options.KubernetesJobs.HostVolumePath,
                    Type = "DirectoryOrCreate"
                }
            };
        }
        else
        {
            baseSubPath = _options.KubernetesJobs.VolumeMountSubPath;
            volume = new V1Volume
            {
                Name = _appName, // can be any string as long as VolumeMount and Volume names match
                PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource
                {
                    ClaimName = _options.KubernetesJobs.PersistentVolumeClaimName
                }
            };
        }

        volumes.Add(volume);
        volumeMounts.AddRange(KubernetesJobVolumes.Mounts(_options.KubernetesJobs, _options.PluginDirectory, volume.Name, baseSubPath, workspace.Id));

        foreach (var configMap in _options.KubernetesJobs.ConfigMaps)
        {
            var mount = new V1VolumeMount
            {
                Name = configMap.Name,
                MountPath = configMap.MountPath,
                SubPath = configMap.SubPath
            };

            var vol = new V1Volume
            {
                Name = configMap.Name,
                ConfigMap = new V1ConfigMapVolumeSource
                {
                    Name = configMap.Name
                }
            };

            volumes.Add(vol);
            volumeMounts.Add(mount);
        }

        return (volumes.ToArray(), volumeMounts.ToArray());
    }

    private static V1EnvVar[] GetEnvironmentVariables(TerraformEnvironment environment)
    {
        return environment.Variables
            .Select(x => new V1EnvVar
            {
                Name = x.Key,
                Value = x.Value
            })
            .ToArray();
    }

    private string GetJobName(Workspace workspace) => $"{_appName}-{workspace.Id}";

    /// <summary>
    /// Takes out of a job template everything that would reach the shared Terraform storage other than the
    /// primary container's own mounts: a template volume using the same claim or host path under another
    /// name, and any other container's mount of the shared volume. Either would show every workspace.
    /// </summary>
    private void RemoveSharedStorageFromTemplate(V1Job job, V1Volume[] casterVolumes)
    {
        var podSpec = job.Spec.Template.Spec;
        var shared = casterVolumes[0].Name;

        var aliases = (podSpec.Volumes ?? [])
            .Where(x => x.Name != shared && ReachesSharedStorage(x))
            .Select(x => x.Name)
            .ToHashSet(StringComparer.Ordinal);

        if (aliases.Count > 0)
        {
            _logger.LogWarning("The job template's volumes {Volumes} use the shared Terraform storage, so they were left out of the job.", aliases);
            podSpec.Volumes = [.. podSpec.Volumes.Where(x => !aliases.Contains(x.Name))];
        }

        var primary = podSpec.Containers[0];

        foreach (var container in podSpec.Containers.Concat(podSpec.InitContainers ?? []))
        {
            if (container.VolumeMounts is null)
                continue;

            var removable = container == primary
                ? aliases
                : aliases.Append(shared).ToHashSet(StringComparer.Ordinal);

            if (container.VolumeMounts.Any(x => removable.Contains(x.Name)))
            {
                if (container != primary)
                    _logger.LogWarning("The job template's container {Container} mounted the shared Terraform storage, so the mount was left out of the job.", container.Name);

                container.VolumeMounts = [.. container.VolumeMounts.Where(x => !removable.Contains(x.Name))];
            }
        }
    }

    private bool ReachesSharedStorage(V1Volume volume)
    {
        if (_options.KubernetesJobs.UseHostVolume)
        {
            // Spelled as the node would resolve it, so /mnt/data/./terraform is the same folder.
            var host = KubernetesJobVolumes.Canonical(_options.KubernetesJobs.HostVolumePath);
            var path = KubernetesJobVolumes.Canonical(volume.HostPath?.Path);

            return host is not null && path is not null &&
                (KubernetesJobVolumes.Relative(host, path) is not null || KubernetesJobVolumes.Relative(path, host) is not null);
        }

        return volume.PersistentVolumeClaim?.ClaimName is { } claim &&
            string.Equals(claim, _options.KubernetesJobs.PersistentVolumeClaimName, StringComparison.Ordinal);
    }

    private V1Job GetJobTemplate()
    {
        string yaml = null;

        if (!string.IsNullOrWhiteSpace(_options.KubernetesJobs.JobTemplateFile))
            yaml = System.IO.File.ReadAllText(_options.KubernetesJobs.JobTemplateFile);
        else if (!string.IsNullOrWhiteSpace(_options.KubernetesJobs.JobTemplateYaml))
            yaml = _options.KubernetesJobs.JobTemplateYaml;

        if (yaml == null) return null;

        return KubernetesYaml.Deserialize<V1Job>(yaml);
    }

    /// <summary>
    /// The job that runs one command for <paramref name="workspace"/>, built on
    /// <paramref name="jobTemplate"/> when there is one. Caster's own volume mounts replace the
    /// template's mounts of the same volume, so a template can't mount every workspace.
    /// </summary>
    public V1Job BuildJob(
        V1Job jobTemplate,
        Workspace workspace,
        IEnumerable<string> argumentList,
        string shellScript,
        V1PodSecurityContext securityContext,
        V1EnvVar[] envVars)
    {
        var jobName = GetJobName(workspace);
        var (volumes, volumeMounts) = GetVolumes(workspace);
        var job = jobTemplate ?? new V1Job();

        // Ensure structural scaffolding exists
        job.Metadata ??= new V1ObjectMeta();
        job.Spec ??= new V1JobSpec();
        job.Spec.Template ??= new V1PodTemplateSpec();
        job.Spec.Template.Spec ??= new V1PodSpec();
        job.Spec.Template.Spec.Containers ??= [];

        // Override metadata
        job.Metadata.Name = jobName;

        job.Metadata.Labels ??= new Dictionary<string, string>();
        job.Metadata.Labels[_appLabel] = _appName;
        job.Metadata.Labels[_workspaceIdLabel] = workspace.Id.ToString();
        job.Metadata.Labels[_workspaceNameLabel] = KubernetesLabel.ToValue(workspace.Name);

        job.Metadata.Annotations ??= new Dictionary<string, string>();
        job.Metadata.Annotations["cancellable"] = "true";

        // Override the primary container (index 0)
        if (job.Spec.Template.Spec.Containers.Count == 0)
            job.Spec.Template.Spec.Containers.Add(new V1Container());

        var container = job.Spec.Template.Spec.Containers[0];
        container.Name = jobName;
        container.Image = GetImage(workspace);
        container.Args = argumentList?.ToArray();

        // A script runs in place of the container's command, with the arguments as "$@", and calls that
        // command (the template's, or the image's terraform) where it runs Terraform. The arguments stay
        // the container's Args, so a reattach still compares the command.
        if (shellScript is not null)
            container.Command = ["/bin/sh", "-c", PlanJsonScripts.Render(shellScript, container.Command?.ToList()), "terraform"];

        container.WorkingDir = KubernetesJobVolumes.WorkingDirectory(_options.KubernetesJobs, workspace.Id);
        container.VolumeMounts = container.VolumeMounts.MergeBy(volumeMounts, m => m.Name);
        container.Env = container.Env.MergeBy(envVars, e => e.Name);

        // Override pod spec
        job.Spec.Template.Spec.Volumes = job.Spec.Template.Spec.Volumes.MergeBy(volumes, v => v.Name);
        RemoveSharedStorageFromTemplate(job, volumes);
        job.Spec.Template.Spec.SecurityContext = securityContext;
        job.Spec.Template.Spec.RestartPolicy ??= "Never";

        return job;
    }
}
