# Runs

Caster uses Terraform (or a Terraform‑compatible CLI) to apply infrastructure‑as‑code (IaC) configurations. When a **Run** is created in a workspace, Caster applies the IaC configuration using the execution **mode** configured for the environment.

Caster currently supports two execution modes:

* **Process**
* **Kubernetes**

---

## Execution Modes

### Kubernetes (Recommended)

In **Kubernetes mode**, Caster creates a Kubernetes **Job** for each Run. Introduced in **Caster.Api 3.6.0**, this is the preferred execution mode when a Kubernetes cluster is available.

#### Key Benefits

* **Resumable Runs**: Runs continue even if the Caster API restarts or crashes, since the Kubernetes Jobs continue running. Caster will resume reading Job output when it restarts.
* **Improved Reliability**: Fewer concerns about in‑progress Runs during upgrades or restarts.
* **Horizontal Scaling**: Kubernetes schedules Jobs on available nodes, allowing Runs to scale with cluster capacity.

#### Configuration

Kubernetes mode is configured under:

```
Terraform__KubernetesJobs
```

These settings are defined in `appsettings.json`.

##### Settings

* **Enabled**
  Enables Kubernetes mode. When set to `true`, all Runs execute as Kubernetes Jobs.

  * If Caster is running *inside* a cluster, it uses the in‑cluster configuration and assigned role.
  * If running *outside* a cluster, it uses the local kubeconfig.

* **UseHostVolume**
  Uses a host volume for Job storage. Intended for **development only**. In production, use a PersistentVolumeClaim (PVC), as host volumes are limited to a single node.

* **HostVolumePath**
  Host path mapped into Jobs when `UseHostVolume` is enabled.

* **Namespace**
  Kubernetes namespace where Jobs are created. Caster must have permission to create Jobs here. Any referenced ConfigMaps or PVCs must also exist in this namespace.

* **Context**
  (Optional) kubeconfig context to use when creating Jobs. Defaults to the current context if not specified.

* **PersistentVolumeClaimName**
  Name of an existing PVC mounted into each Job. This same volume must also be mounted into the Caster container (or otherwise writable by Caster).

  Caster writes Terraform files to this volume before starting a Job, and the Job uses them during execution. **This volume's access mode must be ReadWriteMany to support running Jobs on multiple cluster nodes.**

* **VolumeMountPath**
  Path inside the Job where the volume is mounted.

* **VolumeMountSubPath**
  Optional subpath within the mounted volume.

* **RootWorkingDirectory**
  Root directory used by Jobs for Runs. Each Job’s working directory is set to:

  ```
  RootWorkingDirectory/<workspaceId>
  ```

* **IsolateWorkspaces**
  Mount only the Job's own workspace folder (`RootWorkingDirectory/<workspaceId>`) of the volume, not the whole volume. Default: `true`. Without it, any project's Terraform can read every other workspace's state and saved plan files during a plain plan (`fileset()` and `file()` need no apply), and change another workspace's pending `plan` file, which that project's apply then runs with its own credentials. See [Workspace isolation](#workspace-isolation).

  `RootWorkingDirectory` must be a folder inside `VolumeMountPath`, or the API refuses to start. Setting this to `false` mounts the whole volume, as earlier versions did.

* **PluginCacheDirectory**
  The Terraform plugin cache inside `VolumeMountPath` (the `plugin_cache_dir` of the Job's `.terraformrc`, or its `TF_PLUGIN_CACHE_DIR`), mounted writable into every Job when `IsolateWorkspaces` is on. Default: `/terraform/plugin-cache`, the chart's. Empty mounts none.

* **ReadOnlyDirectories**
  Folders inside `VolumeMountPath` that every Job mounts read-only when `IsolateWorkspaces` is on, such as a `filesystem_mirror` of providers. Default: `["/terraform/plugins"]`, the chart's mirror. `Terraform__PluginDirectory` is added when it's inside the volume. They are read-only so that one project's run can't replace a provider binary another project's run executes. A folder that doesn't exist on the volume is created empty when a Job mounts it.

  Neither this nor `PluginCacheDirectory` may hold, or be inside, `RootWorkingDirectory`: every Job would see the other workspaces. A read-only folder may not be, hold or be inside `PluginCacheDirectory` either, since the cache is mounted writable.

* **ImageName**
  Container image used to execute Jobs.

* **ImageRegistry**
  Container registry where the image is hosted.

* **ImageTags**
  List of image tags that users can select as versions for a Workspace or Directory. These tags are assumed to exist and are not validated against the registry.

* **QueryImageTags**
  When enabled, Caster queries the registry for available image tags. If `true`, the `ImageTags` setting is ignored.

* **QueryImageTagsRegex**
  Regex filter applied to queried image tags. Useful for restricting versions (e.g., semantic versions only, excluding beta releases).

* **QueryImageTagsMinutes**
  Interval (in minutes) at which Caster re‑queries the registry for new image tags.

* **ConfigMaps**
  List of existing Kubernetes ConfigMaps to mount into Jobs.

  Each ConfigMap entry includes:

  * **Name** – Name of the ConfigMap in the cluster
  * **MountPath** – Path inside the Job where the ConfigMap is mounted
  * **SubPath** – (Optional) A single key of the ConfigMap to mount as a file at `MountPath`

* **JobTemplateFile**
  Path to a YAML file defining a Kubernetes `V1Job` template. Takes precedence over `JobTemplateYaml`. Caster uses this as a base and overrides only the properties it needs to control (metadata, primary container image/args/workingDir, volumes, env vars, and security context). Template values for volumes, volume mounts, and env vars are merged by name — template‑defined values are preserved unless Caster needs to override them.

  This enables full customization of the pod spec (affinity, tolerations, resource limits, sidecars, init containers, etc.) without requiring Caster code changes.

* **JobTemplateYaml**
  Inline YAML string defining a `V1Job` template. Same behavior as `JobTemplateFile` but defined directly in configuration. Useful when a separate file is not practical.

* **PodReadyTimeoutSeconds**
  Maximum seconds to wait for a Job's pod to become ready. Default: `120`. Set to `0` to disable the timeout.

  If the timeout is reached, Caster retrieves recent pod warning events and includes them in the Run output to help users troubleshoot scheduling issues (e.g., insufficient resources, node affinity mismatches).

#### Workspace isolation

With `IsolateWorkspaces` on, a Job's pod mounts three kinds of folder from the shared volume:

| Folder | Mounted at | Access |
| --- | --- | --- |
| Its own workspace, `RootWorkingDirectory/<workspaceId>` | the same path, its working directory | read-write |
| `PluginCacheDirectory` | the same path | read-write |
| Each of `ReadOnlyDirectories`, and `Terraform__PluginDirectory` when it's on the volume | the same path | read-only |

Paths stay what they were, so `.terraformrc` files and `-plugin-dir` need no change. A Job template's mount of the same volume (by name) is replaced by these. A template volume that uses the same PersistentVolumeClaim, or a host path that holds or is inside `HostVolumePath`, under another name is left out of the Job, with its mounts, and so is any sidecar or init container's mount of the shared volume; Caster logs a warning when it does this. A mount the template adds of anything else, such as a certificate ConfigMap, is kept. A second claim bound to the same storage can't be recognized: don't give Jobs one.

The API mounts the whole volume, so it reads what a run left in its folder (state, the lock file, the plan's JSON) without following links: a link a Job made would otherwise reach another workspace's files. A run that leaves its state file as a link ends in a State Error.

Caster keeps each workspace's dependency lock file (`.terraform.lock.hcl`) as it keeps state: saved after a successful `init`, written back before the next. With Terraform 1.4 or later, a provider in the cache is only used when it matches the checksums in the workspace's lock file; otherwise Terraform downloads it again, so one Job can't hand another a provider it changed in the shared, writable cache. Keeping the lock file is what lets runs use the cache at all without `plugin_cache_may_break_dependency_lock_file`. **Remove that setting, and `TF_PLUGIN_CACHE_MAY_BREAK_DEPENDENCY_LOCK_FILE`, from the run environment** if a deployment set it to make the cache work without lock files: it makes Terraform trust the cache without checking. Terraform before 1.4 uses a provider from the cache without checking it when the lock file has no checksums for it yet, as at a workspace's first `init`, so with an older image a Job can hand such a workspace a provider it changed. A lock file among the workspace's own files wins over the saved one. When a provider version constraint changes so that the saved lock file no longer fits, Caster runs `terraform init -upgrade` once, which picks versions afresh as a run without a lock file did.

Process mode can't be isolated this way: Terraform runs as the API's user and can read every workspace's folder.

#### Plan JSON and pod logs

After a plan, Caster reads the plan as JSON (`terraform show -json`) to allocate dynamic hosts and to draw the Topology view (`Terraform__GenerateTopology`). That JSON holds every input variable and sensitive attribute in clear text. In Kubernetes mode the plan's own Job writes it to `plan.json` in the workspace folder, through a `/bin/sh` wrapper around `terraform`, and Caster reads and deletes the file. The JSON never reaches the pod's log, where anyone with `pods/log` access, and any cluster log collector, could read it. A custom `ImageName` must have `/bin/sh`, as `hashicorp/terraform` does. When a Job template gives the container its own `command` (an entrypoint that sets up certificates and then runs `terraform "$@"`, say), the wrapper runs Terraform through that command, so it still runs for plans.

The Topology view leaves out every value Terraform marks as sensitive, in a plan (`after_sensitive`, `sensitive_values`) or an applied state (`sensitive_attributes`): it never becomes a label, property, network, VLAN or console name.

---

### Process (Legacy)

In **Process mode**, Caster executes each Run as a local child process. This remains the default for backwards compatibility, but has several limitations.

#### Limitations

* **No Run Resumption**: If Caster restarts or crashes, child processes are terminated, potentially resulting in data loss.
* **Limited Scalability**: All Runs execute in the same environment as the Caster API (same container or node).

Because of these constraints, **Kubernetes mode is strongly recommended** whenever a cluster is available.

---

## Common Terraform Settings

Settings in the main `Terraform` section of `appsettings.json` apply to **both** execution modes.

### RootWorkingDirectory

The directory where Caster writes Terraform files when a Run is created.

* Must be accessible to the executing Process or Kubernetes Job.
* In Kubernetes mode, this path must be mounted into the Job and referenced via:

```
Terraform__KubernetesJobs__RootWorkingDirectory
```

### EnvironmentVariables

Controls how environment variables are exposed to a Run.

Environment variables are injected into either:

* The local Process, or
* The Kubernetes Pod

#### Options

* **InheritAll**
  Inherits *all* environment variables from the Caster API process, including its own database connection string, OIDC client secret and GitLab token. Defaults to `false` (it was `true` before Environment Sets). See [Migrating off InheritAll](EnvironmentSets.md#migrating-off-inheritall).

* **Inherit**
  List of regular expressions used to selectively inherit environment variables when `InheritAll` is `false`.

  Useful for including provider‑specific variables (e.g., Terraform provider prefixes).

  Variables matching `Terraform:Secrets:Patterns` are never inherited, whatever `Inherit` or `InheritAll` say: they reach only the projects an [Environment Set](EnvironmentSets.md) gives them to.

  In **Process mode**, the API's `PATH` and `HOME` are always passed, as a local process starts from an empty environment.

* **Direct**
  Explicitly defines environment variables injected into the Run, as a map of name to value:

  ```json
  "Direct": {
    "SSL_CERT_DIR": "/usr/local/share/ca-certificates/:/etc/ssl/certs/"
  }
  ```

  As an environment variable: `Terraform__EnvironmentVariables__Direct__SSL_CERT_DIR`. Values defined here override any inherited variables with the same name.

Variables under `Infrastructure__` (the inventory's connections, including their credentials) are never inherited, whatever `InheritAll` and `Inherit` say.

### Secrets and Environment Sets

Credentials for runs belong in API environment variables whose names match `Terraform:Secrets:Patterns` (default `^CASTER_SECRET_`), given to projects through Environment Sets. A project's sets override same-named inherited and direct variables. See [Environment Sets](EnvironmentSets.md).

### Git Credentials for Module Sources

`terraform init` fetches every Module from its `git::` address (see [Modules](Modules.md)), so a Run needs credentials for private module hosts, in addition to those Caster.Api uses for discovery.

* In **Process mode** the Run is a child process of Caster.Api and uses the same git configuration.
* In **Kubernetes mode** the Run is a Job pod, which only sees the files and environment variables Caster gives it:
  * Mount any git configuration file into the Job with **ConfigMaps**, at the same path it has in the Caster.Api container.
  * Pass the variables that point git at it (`GIT_CONFIG_SYSTEM`, or `GIT_CONFIG_COUNT`/`GIT_CONFIG_KEY_n`/`GIT_CONFIG_VALUE_n`, and any token variable a helper reads) through **EnvironmentVariables**. With `InheritAll` `false`, add an **Inherit** pattern such as `^(GIT_CONFIG_|CASTER_GIT_TOKEN$)`; patterns are case-sensitive.
  * A custom **JobTemplateFile** or **JobTemplateYaml** needs no credentials of its own; the ConfigMaps and environment variables are merged into it.
  * The Job image must include git, and `sh` if the credential helper is a shell function. The default `hashicorp/terraform` images include both.

The Helm chart's `gitcredentials` value does all of this for both modes (caster chart 1.10.1 or later).

### MaxConcurrentRuns

Limits the number of simultaneous terraform operations (plans and applies). When the limit is reached, new Runs are queued and executed in order as slots become available. Applies are prioritized over plans in the queue.

Set to `0` for unlimited concurrency.

In **Kubernetes mode**, each Run creates a pod. Most Kubernetes clusters enforce a default limit of **110 pods per node** (`--max-pods` kubelet setting). When sizing `MaxConcurrentRuns`, account for this limit along with other pods running on your nodes to avoid pod scheduling failures.

### SelectWorkspace

Controls how Caster switches Terraform workspaces.

When `false` (the default), Caster sets the `TF_WORKSPACE` environment variable instead of running an explicit `terraform workspace select` command. This eliminates an extra Terraform command per Run, improving performance.

Set to `true` to restore the previous behavior of running `terraform workspace select` explicitly.

---

## Migration Notes

When migrating from **Process mode** to **Kubernetes mode**, be aware that the default Terraform container image may not include all expected tools.

### Example

* `curl` is **not** installed by default
* `wget` **is** available

You may need to update provisioner scripts accordingly.

### AffinityYaml Removed

The `AffinityYaml` configuration option has been replaced by `JobTemplateFile` and `JobTemplateYaml`. Existing deployments that used `AffinityYaml` should migrate to a full `V1Job` template that includes the desired affinity configuration under `spec.template.spec.affinity`.

### Custom Images

If additional tools are required, configure Caster to use:

* An alternate public image (e.g., Docker Hub)
* An image hosted in a private registry
* A custom image you build and maintain
