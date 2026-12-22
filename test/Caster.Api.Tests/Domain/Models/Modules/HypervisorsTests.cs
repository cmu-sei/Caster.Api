// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Caster.Api.Domain.Models;
using Xunit;

namespace Caster.Api.Tests.Domain.Models.Modules
{
    [Trait("Category", "Unit")]
    [Trait("Category", "Modules")]
    public class HypervisorsTests
    {
        [Theory]
        [InlineData(new[] { "bpg/proxmox" }, Hypervisors.Proxmox)]
        [InlineData(new[] { "telmate/proxmox", "hashicorp/random" }, Hypervisors.Proxmox)]
        [InlineData(new[] { "vmware/vsphere" }, Hypervisors.VSphere)]
        [InlineData(new[] { "hashicorp/vsphere" }, Hypervisors.VSphere)]
        [InlineData(new[] { "hashicorp/random" }, null)]
        [InlineData(new[] { "bpg/proxmox", "vmware/vsphere" }, null)]
        [InlineData(new string[0], null)]
        public void ForProviders_Names_The_One_Hypervisor(string[] providers, string expected)
        {
            Assert.Equal(expected, Hypervisors.ForProviders(providers));
        }

        [Fact]
        public void ForProviders_Of_Unread_Providers_Is_Null()
        {
            Assert.Null(Hypervisors.ForProviders(null));
        }

        [Fact]
        public void Configured_Reads_The_Endpoints_Runs_Get()
        {
            Assert.Equal([Hypervisors.Proxmox], Hypervisors.Configured(["PATH", "PROXMOX_VE_ENDPOINT"]));
            Assert.Equal(Hypervisors.All, Hypervisors.Configured(["VSPHERE_SERVER", "PROXMOX_VE_ENDPOINT"]));
            Assert.Empty(Hypervisors.Configured(["VSPHERE_USER", "PROXMOX_VE_API_TOKEN"]));
            Assert.Empty(Hypervisors.Configured(null));
        }

        [Fact]
        public void ProviderVariables_Names_Only_The_Provider_Variables_Runs_Get()
        {
            Assert.Equal(
                ["PROXMOX_VE_API_TOKEN", "PROXMOX_VE_ENDPOINT", "VSPHERE_PASSWORD", "VSPHERE_USER"],
                Hypervisors.ProviderVariables(["VSPHERE_USER", "TF_LOG", "PROXMOX_VE_ENDPOINT", "VSPHERE_PASSWORD", "PROXMOX_VE_API_TOKEN", "PATH"]));
        }
    }
}
