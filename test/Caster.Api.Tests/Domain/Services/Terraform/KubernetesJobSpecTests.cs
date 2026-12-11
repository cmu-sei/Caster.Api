// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services;
using Caster.Api.Domain.Services.Terraform;
using Caster.Api.Infrastructure.Options;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Caster.Api.Tests.Domain.Services.Terraform;

/// <summary>
/// The job spec a Kubernetes run gets: only its own workspace folder of the shared volume, even on a job
/// template that mounts the whole volume, and a plan that writes its JSON through a shell script.
/// </summary>
[Trait("Category", "Unit")]
public class KubernetesJobSpecTests
{
    private const string Version = "1.9.0";

    private readonly Workspace _workspace = new() { Id = Guid.NewGuid(), Name = "default" };

    private static KubernetesTerraformService Service(Action<KubernetesJobOptions> change = null)
    {
        var options = new TerraformOptions
        {
            DefaultVersion = Version,
            RootWorkingDirectory = "/terraform/root",
            KubernetesJobs = new KubernetesJobOptions
            {
                Enabled = true,
                ImageName = "hashicorp/terraform",
                PersistentVolumeClaimName = "caster-terraform-data-pvc",
                VolumeMountPath = "/terraform",
                RootWorkingDirectory = "/terraform/root",
                PluginCacheDirectory = "/terraform/plugin-cache",
                ReadOnlyDirectories = ["/terraform/plugins"],
            },
        };
        change?.Invoke(options.KubernetesJobs);

        var tags = Substitute.For<IImageTagService>();
        tags.GetTags().Returns([Version]);

        return new KubernetesTerraformService(options, Substitute.For<ILogger<KubernetesTerraformService>>(),
            Substitute.For<IKubernetes>(), tags, Substitute.For<ITerraformEnvironmentBuilder>());
    }

    private V1Container Container(KubernetesTerraformService service, V1Job template = null, string script = null) =>
        service.BuildJob(template, _workspace, ["plan", "-out=plan"], script, new V1PodSecurityContext(), [])
            .Spec.Template.Spec.Containers.Single();

    [Fact]
    public void A_job_mounts_only_its_own_workspace_folder()
    {
        var container = Container(Service());

        Assert.Equal($"/terraform/root/{_workspace.Id}", container.WorkingDir);
        Assert.Equal(
            [$"/terraform/root/{_workspace.Id}", "/terraform/plugin-cache", "/terraform/plugins"],
            container.VolumeMounts.Select(x => x.MountPath));
        Assert.Equal($"root/{_workspace.Id}", container.VolumeMounts[0].SubPath);
    }

    [Fact]
    public void A_templates_mount_of_the_whole_volume_is_replaced()
    {
        var template = new V1Job
        {
            Spec = new V1JobSpec
            {
                Template = new V1PodTemplateSpec
                {
                    Spec = new V1PodSpec
                    {
                        Containers =
                        [
                            new V1Container
                            {
                                VolumeMounts =
                                [
                                    new V1VolumeMount { Name = "caster", MountPath = "/terraform" },
                                    new V1VolumeMount { Name = "certs", MountPath = "/certs" },
                                ],
                            },
                        ],
                    },
                },
            },
        };

        var container = Container(Service(), template);

        Assert.DoesNotContain(container.VolumeMounts, x => x.MountPath == "/terraform");
        Assert.Contains(container.VolumeMounts, x => x.Name == "certs");
    }

    private static V1Job Template(V1Volume[] volumes, V1VolumeMount[] mounts, V1Container[] others = null) => new()
    {
        Spec = new V1JobSpec
        {
            Template = new V1PodTemplateSpec
            {
                Spec = new V1PodSpec
                {
                    Volumes = [.. volumes],
                    Containers = [new V1Container { VolumeMounts = [.. mounts] }, .. others ?? []],
                },
            },
        },
    };

    [Fact]
    public void A_template_volume_using_the_same_claim_under_another_name_is_left_out()
    {
        var template = Template(
            [
                new V1Volume { Name = "data", PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = "caster-terraform-data-pvc" } },
                new V1Volume { Name = "certs", ConfigMap = new V1ConfigMapVolumeSource { Name = "certs" } },
            ],
            [new V1VolumeMount { Name = "data", MountPath = "/all" }, new V1VolumeMount { Name = "certs", MountPath = "/certs" }]);

        var job = Service().BuildJob(template, _workspace, ["plan"], null, new V1PodSecurityContext(), []);

        Assert.DoesNotContain(job.Spec.Template.Spec.Volumes, x => x.Name == "data");
        var container = job.Spec.Template.Spec.Containers[0];
        Assert.DoesNotContain(container.VolumeMounts, x => x.Name == "data");
        Assert.Contains(container.VolumeMounts, x => x.Name == "certs");
    }

    [Fact]
    public void A_template_sidecar_or_init_container_mounting_the_shared_volume_loses_the_mount()
    {
        var template = Template([], [],
            [new V1Container { Name = "sidecar", VolumeMounts = [new V1VolumeMount { Name = "caster", MountPath = "/terraform" }] }]);
        template.Spec.Template.Spec.InitContainers =
            [new V1Container { Name = "init", VolumeMounts = [new V1VolumeMount { Name = "caster", MountPath = "/terraform" }] }];

        var job = Service().BuildJob(template, _workspace, ["plan"], null, new V1PodSecurityContext(), []);

        Assert.Empty(job.Spec.Template.Spec.Containers[1].VolumeMounts);
        Assert.Empty(job.Spec.Template.Spec.InitContainers[0].VolumeMounts);
        Assert.Equal($"root/{_workspace.Id}", job.Spec.Template.Spec.Containers[0].VolumeMounts[0].SubPath);
    }

    [Theory]
    [InlineData("/mnt/data")]
    [InlineData("/mnt/data/./terraform")]
    [InlineData("/mnt/data//terraform/")]
    [InlineData("/mnt/other/../data/terraform/root")]
    public void A_template_host_path_reaching_the_host_volume_is_left_out(string hostPath)
    {
        var template = Template(
            [new V1Volume { Name = "host-all", HostPath = new V1HostPathVolumeSource { Path = hostPath } }],
            [new V1VolumeMount { Name = "host-all", MountPath = "/all" }]);
        var service = Service(x =>
        {
            x.UseHostVolume = true;
            x.HostVolumePath = "/mnt/data/terraform";
        });

        var job = service.BuildJob(template, _workspace, ["plan"], null, new V1PodSecurityContext(), []);

        Assert.DoesNotContain(job.Spec.Template.Spec.Volumes, x => x.Name == "host-all");
    }

    [Fact]
    public void A_host_volume_is_isolated_too()
    {
        var container = Container(Service(x =>
        {
            x.UseHostVolume = true;
            x.HostVolumePath = "/mnt/data/terraform";
        }));

        Assert.All(container.VolumeMounts, x => Assert.Equal("host-vol", x.Name));
        Assert.Equal($"root/{_workspace.Id}", container.VolumeMounts[0].SubPath);
    }

    [Fact]
    public void A_script_runs_through_the_shell_with_the_command_as_its_arguments()
    {
        var container = Container(Service(), script: PlanJsonScripts.PlanThenShow);

        Assert.Equal(["/bin/sh", "-c", PlanJsonScripts.Render(PlanJsonScripts.PlanThenShow), "terraform"], container.Command);
        Assert.Contains("'terraform' \"$@\"", container.Command[2]);
        Assert.Equal(["plan", "-out=plan"], container.Args);
    }

    [Fact]
    public void A_script_runs_terraform_through_the_templates_own_command()
    {
        var template = new V1Job
        {
            Spec = new V1JobSpec
            {
                Template = new V1PodTemplateSpec
                {
                    Spec = new V1PodSpec { Containers = [new V1Container { Command = ["/entrypoint.sh"] }] },
                },
            },
        };

        var container = Container(Service(), template, PlanJsonScripts.PlanThenShow);

        Assert.Equal("/bin/sh", container.Command[0]);
        Assert.Contains("'/entrypoint.sh' \"$@\"", container.Command[2]);
        Assert.Contains("'/entrypoint.sh' show -json plan", container.Command[2]);
        Assert.DoesNotContain(PlanJsonScripts.TerraformCommand, container.Command[2]);
    }

    [Fact]
    public void Without_a_script_the_images_terraform_entrypoint_runs()
    {
        Assert.Null(Container(Service()).Command);
    }
}
