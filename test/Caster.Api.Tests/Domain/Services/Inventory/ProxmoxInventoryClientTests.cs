// Copyright 2021 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Caster.Api.Domain.Services.Inventory;
using Caster.Api.Infrastructure.Options;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Caster.Api.Tests.Domain.Services.Inventory
{
    /// <summary>
    /// Exercises the Proxmox reader against canned /api2/json payloads. Every
    /// body below is copied from real `pvesh get` output on a live PVE 9.1.1
    /// single-node host, trimmed of the fields the reader does not read, and
    /// wrapped in the "data" envelope the http api adds.
    /// <para>
    /// The transport and auth layer is not covered against a live api - no api
    /// token secret is available to the test suite - so these cover the contract,
    /// the field mapping and the header construction, not the live login.
    /// </para>
    /// </summary>
    [Trait("Category", "Unit")]
    public class ProxmoxInventoryClientTests
    {
        private const string Password = "sup3r-s3cret-pw";
        // Not shaped like a real token secret (a UUID), so secret scanning leaves it alone.
        private const string TokenSecret = "test-token-secret-not-real";
        private const string ApiToken = "caster-ro@pve!inventory=" + TokenSecret;
        private const string Ticket = "PVE:caster-ro@pve:68E0AB01::t1ck3t+s1gnature==";

        /// <summary>
        /// GET /api2/json/cluster/resources?type=vm. Note "template" is the
        /// integer 0 or 1, and "type" is qemu or lxc.
        /// </summary>
        private const string VmBody = """
        { "data": [
          { "id": "qemu/103", "vmid": 103, "name": "puppy-test", "node": "pve", "type": "qemu", "template": 0, "status": "stopped", "maxcpu": 1, "maxmem": 536870912, "maxdisk": 0 },
          { "id": "qemu/105", "vmid": 105, "name": "alpine-linux-template", "node": "pve", "type": "qemu", "template": 1, "status": "stopped", "maxcpu": 1, "maxmem": 536870912, "maxdisk": 222298112 },
          { "id": "qemu/106", "vmid": 106, "name": "tinycore-linux-template", "node": "pve", "type": "qemu", "template": 1, "status": "stopped", "maxcpu": 1, "maxmem": 536870912, "maxdisk": 0 },
          { "id": "lxc/120", "vmid": 120, "name": "alpine-ct-template", "node": "pve2", "type": "lxc", "template": 1, "status": "stopped", "maxcpu": 2, "maxmem": 1073741824, "maxdisk": 8589934592 }
        ] }
        """;

        /// <summary>
        /// GET /api2/json/cluster/resources?type=storage: one entry per storage per
        /// node, "shared" as the integer 0 or 1. "local" is on each node with its own
        /// numbers; a storage that isn't active on a node has no size there.
        /// </summary>
        private const string StorageResourcesBody = """
        { "data": [
          { "id": "storage/pve/local", "storage": "local", "node": "pve", "type": "storage", "disk": 30000000000, "maxdisk": 100000000000, "shared": 0, "status": "available" },
          { "id": "storage/pve2/local", "storage": "local", "node": "pve2", "type": "storage", "disk": 10000000000, "maxdisk": 50000000000, "shared": 0, "status": "available" },
          { "id": "storage/pve/local-lvm", "storage": "local-lvm", "node": "pve", "type": "storage", "disk": 5000000000, "maxdisk": 400000000000, "shared": 1, "status": "available" },
          { "id": "storage/pve2/local-lvm", "storage": "local-lvm", "node": "pve2", "type": "storage", "disk": 5000000000, "maxdisk": 400000000000, "shared": 1, "status": "available" },
          { "id": "storage/pve2/iso-stock", "storage": "iso-stock", "node": "pve2", "type": "storage", "status": "unknown" }
        ] }
        """;

        /// <summary>
        /// GET /api2/json/nodes/pve/qemu/105/config, as the dev Proxmox returns it.
        /// The cloud-init password only ever comes back masked.
        /// </summary>
        private const string AlpineConfigBody = """
        { "data": {
          "agent": "enabled=1", "bios": "ovmf", "boot": "c", "bootdisk": "scsi0",
          "cicustom": "user=local:snippets/crucible-alpine-user-data.yaml", "cipassword": "**********", "ciuser": "root",
          "cores": 1, "digest": "0123456789abcdef", "efidisk0": "local-lvm:base-105-disk-1,efitype=4m,pre-enrolled-keys=0,size=4M",
          "ide2": "local-lvm:vm-105-cloudinit,media=cdrom", "ipconfig0": "ip=dhcp", "memory": "512",
          "meta": "creation-qemu=10.1.2,ctime=1783612846", "name": "alpine-linux-template",
          "net0": "virtio=BC:24:11:44:67:F8,bridge=vmbr0", "ostype": "l26",
          "scsi0": "local-lvm:base-105-disk-0,discard=on,size=212M", "serial0": "socket",
          "smbios1": "uuid=47906021-a751-43a4-a08d-4aa5c6ef0683", "template": 1, "vga": "serial0",
          "vmgenid": "45b8f3b6-53f8-4e3e-9948-f3315976e3d5"
        } }
        """;

        /// <summary>
        /// GET /api2/json/nodes/pve/qemu/106/config: a template that boots an ISO.
        /// </summary>
        private const string TinyCoreConfigBody = """
        { "data": {
          "boot": "order=ide2", "cores": 1, "ide2": "local:iso/TinyCore-current.iso,media=cdrom,size=24M",
          "memory": "512", "name": "tinycore-linux-template", "net0": "virtio=BC:24:11:37:39:D5,bridge=vmbr0",
          "ostype": "l26", "template": 1
        } }
        """;

        /// <summary>
        /// GET /api2/json/storage. "content" is a comma separated list.
        /// </summary>
        private const string StorageBody = """
        { "data": [
          { "storage": "local-lvm", "type": "lvmthin", "content": "rootdir,images", "vgname": "pve" },
          { "storage": "local", "type": "dir", "content": "vztmpl,backup,iso,snippets", "path": "/var/lib/vz" }
        ] }
        """;

        private const string NodesBody = """
        { "data": [ { "node": "pve", "status": "online", "type": "node" } ] }
        """;

        /// <summary>
        /// GET /api2/json/nodes/{node}/storage/{storage}/content?content=iso.
        /// </summary>
        private const string IsoBody = """
        { "data": [
          { "content": "iso", "format": "iso", "size": 145408, "ctime": 1780672824, "volid": "local:iso/00000000-0000-0000-0000-000000000000#1-single-unit-msel.json.iso" },
          { "content": "iso", "format": "iso", "size": 62914560, "ctime": 1780672824, "volid": "local:iso/alpine-virt-3.19.2-x86_64.iso" },
          { "content": "iso", "format": "iso", "size": 25165824, "ctime": 1780672824, "volid": "local:iso/TinyCore-current.iso" }
        ] }
        """;

        /// <summary>
        /// GET /api2/json/nodes/{node}/network. Only "bridge" is a usable network.
        /// </summary>
        private const string NetworkBody = """
        { "data": [
          { "iface": "vmbr0", "type": "bridge", "cidr": "10.0.100.2/24", "bridge_ports": "nic0", "active": 1, "address": "10.0.100.2", "gateway": "10.0.100.1", "comments": "Exercise LAN\n" },
          { "iface": "nic0", "type": "eth", "active": 1 }
        ] }
        """;

        /// <summary>
        /// GET /api2/json/cluster/sdn/vnets, which is exactly what a host without
        /// SDN configured returns.
        /// </summary>
        private const string EmptyVnetsBody = """{ "data": [] }""";

        private const string VersionBody = """{ "data": { "release": "9.1", "repoid": "42db4a6cf33dac83", "version": "9.1.1" } }""";

        private const string TicketBody = """
        { "data": { "ticket": "PVE:caster-ro@pve:68E0AB01::t1ck3t+s1gnature==", "CSRFPreventionToken": "68E0AB01:csrf", "username": "caster-ro@pve" } }
        """;

        #region VM templates

        [Fact]
        public async Task GetInventoryAsync_KeepsOnlyTheIntegerTemplateFlag()
        {
            var snapshot = await Read(DefaultResponder());

            Assert.True(snapshot.VmTemplates.Available);
            Assert.Null(snapshot.VmTemplates.Error);

            // template: 1 on three of the four, including an lxc container template
            Assert.Equal(3, snapshot.VmTemplates.Entries.Length);
            Assert.DoesNotContain(snapshot.VmTemplates.Entries, x => x.Name == "puppy-test");

            var entry = snapshot.VmTemplates.Entries.First();
            Assert.Equal("alpine-ct-template", entry.Name);
            Assert.Equal("lxc/120", entry.Id);
            Assert.Equal("alpine-ct-template", entry.Path);
            Assert.Equal("120", entry.Properties["vmid"]);
            Assert.Equal("pve2", entry.Properties["node"]);
            Assert.Equal("lxc", entry.Properties["type"]);
            Assert.Equal("stopped", entry.Properties["status"]);
            Assert.Equal("2", entry.Properties["maxcpu"]);
            Assert.Equal("1073741824", entry.Properties["maxmem"]);
            Assert.Equal("8589934592", entry.Properties["maxdisk"]);
        }

        /// <summary>
        /// bpg clones by VMID. Telmate clones by name and needs the template's hardware,
        /// read from its config, and is not given for a container.
        /// </summary>
        [Fact]
        public async Task GetInventoryAsync_GivesEachTemplateTerraformForItsProviders()
        {
            var snapshot = await Read(DefaultResponder());

            var alpine = snapshot.VmTemplates.Entries.Single(x => x.Id == "qemu/105");
            Assert.Equal([TerraformSnippets.Bpg, TerraformSnippets.Telmate], alpine.Terraform.Keys.Order());
            Assert.Contains("vm_id     = 105", alpine.Terraform[TerraformSnippets.Bpg]);
            Assert.Contains("clone       = \"alpine-linux-template\"", alpine.Terraform[TerraformSnippets.Telmate]);
            Assert.Contains("size    = \"212M\"", alpine.Terraform[TerraformSnippets.Telmate]);

            var container = snapshot.VmTemplates.Entries.Single(x => x.Id == "lxc/120");
            Assert.Equal([TerraformSnippets.Bpg], container.Terraform.Keys);
            Assert.Contains("proxmox_virtual_environment_container", container.Terraform[TerraformSnippets.Bpg]);
            Assert.Contains("node_name = \"pve2\"", container.Terraform[TerraformSnippets.Bpg]);
        }

        [Fact]
        public async Task GetInventoryAsync_UnreadableConfig_LeavesOnlyTheBpgSnippet()
        {
            var requested = new List<string>();
            var snapshot = await Read(Track(requested, request => request.RequestUri.AbsolutePath.EndsWith("/qemu/105/config")
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : DefaultResponder()(request)));

            Assert.True(snapshot.VmTemplates.Available);
            Assert.Equal([TerraformSnippets.Bpg], snapshot.VmTemplates.Entries.Single(x => x.Id == "qemu/105").Terraform.Keys);
            Assert.Contains(TerraformSnippets.Telmate, snapshot.VmTemplates.Entries.Single(x => x.Id == "qemu/106").Terraform.Keys);

            // one config read per VM template, none for the container or the plain VM
            Assert.Equal(
                ["/api2/json/nodes/pve/qemu/105/config", "/api2/json/nodes/pve/qemu/106/config"],
                requested.Where(x => x.EndsWith("/config")).Order());
        }

        [Fact]
        public async Task GetInventoryAsync_TemplateFlagAbsent_IsNotATemplate()
        {
            var snapshot = await Read(Responder(vm: """
            { "data": [ { "id": "qemu/103", "vmid": 103, "name": "no-flag", "node": "pve", "type": "qemu" } ] }
            """));

            Assert.True(snapshot.VmTemplates.Available);
            Assert.Empty(snapshot.VmTemplates.Entries);
        }

        [Fact]
        public async Task GetInventoryAsync_VmTemplatesAreOrderedByName()
        {
            var snapshot = await Read(DefaultResponder());

            var names = snapshot.VmTemplates.Entries.Select(x => x.Name).ToArray();

            Assert.Equal(names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase), names);
        }

        #endregion

        #region Datastores

        [Fact]
        public async Task GetInventoryAsync_MapsDatastoresFromStorage()
        {
            var snapshot = await Read(DefaultResponder());

            Assert.True(snapshot.Datastores.Available);
            Assert.Equal(2, snapshot.Datastores.Entries.Length);

            var local = snapshot.Datastores.Entries.Single(x => x.Id == "local");
            Assert.Equal("local", local.Name);
            Assert.Equal("local", local.Path);
            Assert.Equal("dir", local.Properties["type"]);
            Assert.Equal("vztmpl,backup,iso,snippets", local.Properties["content"]);
            Assert.Equal("/var/lib/vz", local.Properties["path"]);

            // lvmthin has no path, so the key is simply absent rather than empty
            var lvm = snapshot.Datastores.Entries.Single(x => x.Id == "local-lvm");
            Assert.Equal("lvmthin", lvm.Properties["type"]);
            Assert.False(lvm.Properties.ContainsKey("path"));
        }

        [Fact]
        public async Task GetInventoryAsync_GivesDiskStoragesTerraform_AndOthersNone()
        {
            var snapshot = await Read(DefaultResponder());

            var lvm = snapshot.Datastores.Entries.Single(x => x.Id == "local-lvm");
            Assert.Equal([TerraformSnippets.Bpg, TerraformSnippets.Telmate], lvm.Terraform.Keys.Order());
            Assert.Contains("datastore_id = \"local-lvm\"", lvm.Terraform[TerraformSnippets.Bpg]);
            Assert.Contains("storage = \"local-lvm\"", lvm.Terraform[TerraformSnippets.Telmate]);

            // "local" holds ISOs, templates and backups, not disks
            Assert.Empty(snapshot.Datastores.Entries.Single(x => x.Id == "local").Terraform);
        }

        #endregion

        #region ISOs

        [Fact]
        public async Task GetInventoryAsync_GivesIsosTerraformByTheirVolid()
        {
            var snapshot = await Read(DefaultResponder());

            var iso = snapshot.Isos.Entries.Single(x => x.Id == "local:iso/TinyCore-current.iso");
            Assert.Equal([TerraformSnippets.Bpg, TerraformSnippets.Telmate], iso.Terraform.Keys.Order());
            Assert.Contains("file_id = \"local:iso/TinyCore-current.iso\"", iso.Terraform[TerraformSnippets.Bpg]);
            Assert.Contains("iso = \"local:iso/TinyCore-current.iso\"", iso.Terraform[TerraformSnippets.Telmate]);
        }

        [Fact]
        public async Task GetInventoryAsync_EnumeratesIsosWithTheVolidAsTheName()
        {
            var snapshot = await Read(DefaultResponder());

            Assert.True(snapshot.Isos.Available);
            Assert.Null(snapshot.Isos.Error);
            Assert.Equal(3, snapshot.Isos.Entries.Length);

            var iso = snapshot.Isos.Entries.Single(x => x.Name.EndsWith("alpine-virt-3.19.2-x86_64.iso"));

            // the volid is already fully qualified, so it is the id, the name and the path
            Assert.Equal("local:iso/alpine-virt-3.19.2-x86_64.iso", iso.Id);
            Assert.Equal("local:iso/alpine-virt-3.19.2-x86_64.iso", iso.Name);
            Assert.Equal("local:iso/alpine-virt-3.19.2-x86_64.iso", iso.Path);
            Assert.Equal("local", iso.Properties["storage"]);
            Assert.Equal("pve", iso.Properties["node"]);
            Assert.Equal("iso", iso.Properties["format"]);
            Assert.Equal("62914560", iso.Properties["size"]);
            // "created" is ctime (unix seconds) rendered as utc iso-8601
            Assert.Equal("2026-06-05T15:20:24.0000000Z", iso.Properties["created"]);
        }

        [Fact]
        public async Task GetInventoryAsync_OnlyQueriesIsoCapableStorages()
        {
            var requested = new List<string>();

            var snapshot = await Read(Track(requested, DefaultResponder()));

            Assert.True(snapshot.Isos.Available);

            // local advertises "iso" in its content list, local-lvm does not
            Assert.Contains("/api2/json/nodes/pve/storage/local/content", requested);
            Assert.DoesNotContain(requested, x => x.Contains("storage/local-lvm/content"));
        }

        [Fact]
        public async Task GetInventoryAsync_NoIsoCapableStorage_IsAvailableAndEmpty()
        {
            var snapshot = await Read(Responder(storage: """
            { "data": [ { "storage": "local-lvm", "type": "lvmthin", "content": "rootdir,images" } ] }
            """));

            Assert.True(snapshot.Isos.Available);
            Assert.Empty(snapshot.Isos.Entries);
            Assert.Null(snapshot.Isos.Error);
        }

        [Fact]
        public async Task GetInventoryAsync_MultipleNodes_EnumeratesEveryNodeAndDedupesSharedIsos()
        {
            var requested = new List<string>();

            var snapshot = await Read(Track(requested, request => request.RequestUri.AbsolutePath switch
            {
                "/api2/json/nodes" => Json("""
                { "data": [
                  { "node": "pve", "status": "online" },
                  { "node": "pve2", "status": "online" },
                  { "node": "pve3", "status": "offline" }
                ] }
                """),
                _ => DefaultResponder()(request)
            }));

            // both online nodes are asked, the offline one is skipped rather than failing the category
            Assert.Contains("/api2/json/nodes/pve/storage/local/content", requested);
            Assert.Contains("/api2/json/nodes/pve2/storage/local/content", requested);
            Assert.DoesNotContain(requested, x => x.Contains("nodes/pve3/"));

            Assert.True(snapshot.Isos.Available);

            // shared storage returns the same volids on both nodes, deduped on volid
            Assert.Equal(3, snapshot.Isos.Entries.Length);
            Assert.Equal(3, snapshot.Isos.Entries.Select(x => x.Id).Distinct().Count());
        }

        [Fact]
        public async Task GetInventoryAsync_FailedIsoStorageRead_ReportsIncompleteRatherThanAShortList()
        {
            var snapshot = await Read(request =>
                request.RequestUri.AbsolutePath.Contains("/storage/local/content")
                    ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                    : DefaultResponder()(request));

            Assert.False(snapshot.Isos.Available);
            Assert.Empty(snapshot.Isos.Entries);
            Assert.Contains("incomplete", snapshot.Isos.Error);
            Assert.Contains("403", snapshot.Isos.Error);

            // and the other three categories are unaffected
            Assert.True(snapshot.VmTemplates.Available);
            Assert.True(snapshot.Networks.Available);
            Assert.True(snapshot.Datastores.Available);
        }

        /// <summary>
        /// local plus a second ISO storage, for the IsoLocations tests.
        /// </summary>
        private const string TwoIsoStoragesBody = """
        { "data": [
          { "storage": "local-lvm", "type": "lvmthin", "content": "rootdir,images", "vgname": "pve" },
          { "storage": "local", "type": "dir", "content": "vztmpl,backup,iso,snippets", "path": "/var/lib/vz" },
          { "storage": "iso-stock", "type": "dir", "content": "iso", "path": "/var/lib/vz-stock" }
        ] }
        """;

        private const string StockIsoBody = """
        { "data": [
          { "content": "iso", "format": "iso", "size": 62914560, "ctime": 1780672824, "volid": "iso-stock:iso/alpine-virt-3.19.2-x86_64.iso" }
        ] }
        """;

        private static Func<HttpRequestMessage, HttpResponseMessage> TwoIsoStorages() =>
            request => request.RequestUri.AbsolutePath.Contains("/storage/iso-stock/content")
                ? Json(StockIsoBody)
                : Responder(storage: TwoIsoStoragesBody)(request);

        private static InfrastructureConnectionOptions IsoLocations(params string[] locations)
        {
            var options = Options();
            options.IsoLocations = locations;
            return options;
        }

        [Fact]
        public async Task GetInventoryAsync_NoIsoLocations_ReadsEveryIsoStorage()
        {
            var snapshot = await Read(TwoIsoStorages());

            Assert.True(snapshot.Isos.Available);
            Assert.Equal(4, snapshot.Isos.Entries.Length);
        }

        [Fact]
        public async Task GetInventoryAsync_IsoLocationStorage_ReadsOnlyThatStorage()
        {
            var requested = new List<string>();

            var snapshot = await Read(Track(requested, TwoIsoStorages()), IsoLocations("iso-stock"));

            Assert.True(snapshot.Isos.Available);
            Assert.Equal(["iso-stock:iso/alpine-virt-3.19.2-x86_64.iso"], snapshot.Isos.Entries.Select(x => x.Id));

            // the other ISO storage is not even asked
            Assert.DoesNotContain(requested, x => x.Contains("storage/local/content"));
        }

        [Fact]
        public async Task GetInventoryAsync_IsoLocationVolIdPrefix_KeepsOnlyMatchingIsos()
        {
            // TopoMojo's shared ISOs, in a storage that also holds a workspace's upload and unscoped ISOs
            var snapshot = await Read(Responder(isos: """
            { "data": [
              { "content": "iso", "format": "iso", "size": 1, "volid": "local:iso/00000000-0000-0000-0000-000000000000__alpine.iso" },
              { "content": "iso", "format": "iso", "size": 1, "volid": "local:iso/00000000-0000-0000-0000-000000000000#legacy.iso" },
              { "content": "iso", "format": "iso", "size": 1, "volid": "local:iso/0123456789abcdef0123456789abcdef__upload.pdf.iso" },
              { "content": "iso", "format": "iso", "size": 1, "volid": "local:iso/TinyCore-current.iso" }
            ] }
            """), IsoLocations(
                "local:iso/00000000-0000-0000-0000-000000000000__",
                "local:iso/00000000-0000-0000-0000-000000000000#"));

            Assert.True(snapshot.Isos.Available);
            Assert.Equal(
                [
                    "local:iso/00000000-0000-0000-0000-000000000000#legacy.iso",
                    "local:iso/00000000-0000-0000-0000-000000000000__alpine.iso"
                ],
                snapshot.Isos.Entries.Select(x => x.Id).Order(StringComparer.Ordinal));
        }

        [Fact]
        public async Task GetInventoryAsync_IsoLocationStorageAndPrefix_Combine()
        {
            var snapshot = await Read(TwoIsoStorages(), IsoLocations("iso-stock", "local:iso/TinyCore"));

            Assert.True(snapshot.Isos.Available);
            Assert.Equal(
                ["iso-stock:iso/alpine-virt-3.19.2-x86_64.iso", "local:iso/TinyCore-current.iso"],
                snapshot.Isos.Entries.Select(x => x.Id).Order(StringComparer.Ordinal));
        }

        [Theory]
        [InlineData("nope")]
        [InlineData("local-lvm")] // a storage, but not one with ISO content
        [InlineData("nope:iso/stock-")]
        public async Task GetInventoryAsync_UnknownIsoLocation_IsUnavailableNotEmpty(string location)
        {
            var snapshot = await Read(DefaultResponder(), IsoLocations("local", location));

            Assert.False(snapshot.Isos.Available);
            Assert.Empty(snapshot.Isos.Entries);
            Assert.Contains($"\"{location}\"", snapshot.Isos.Error);
            Assert.Contains("Storages with ISO content: local.", snapshot.Isos.Error);

            // and the other categories are unaffected
            Assert.True(snapshot.VmTemplates.Available);
            Assert.True(snapshot.Datastores.Available);
        }

        [Theory]
        [InlineData("local/stock")]
        [InlineData(":iso/stock")]
        public async Task GetInventoryAsync_IsoLocationFolder_SaysWhichFormsWork(string location)
        {
            var snapshot = await Read(DefaultResponder(), IsoLocations(location));

            Assert.False(snapshot.Isos.Available);
            Assert.Contains("storage name", snapshot.Isos.Error);
            Assert.Contains("start of a volid", snapshot.Isos.Error);
        }

        [Fact]
        public async Task GetInventoryAsync_BlankIsoLocations_AreIgnored()
        {
            var snapshot = await Read(DefaultResponder(), IsoLocations("", "  "));

            Assert.True(snapshot.Isos.Available);
            Assert.Equal(3, snapshot.Isos.Entries.Length);
        }

        [Fact]
        public async Task GetInventoryAsync_StorageListFails_TakesDownIsosAndDatastoresOnly()
        {
            var snapshot = await Read(request => request.RequestUri.AbsolutePath == "/api2/json/storage"
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : DefaultResponder()(request));

            Assert.False(snapshot.Datastores.Available);
            Assert.False(snapshot.Isos.Available);
            Assert.Contains("storage list", snapshot.Isos.Error);

            Assert.True(snapshot.VmTemplates.Available);
            Assert.True(snapshot.Networks.Available);
        }

        #endregion

        #region Networks

        [Fact]
        public async Task GetInventoryAsync_KeepsOnlyBridges()
        {
            var snapshot = await Read(DefaultResponder());

            Assert.True(snapshot.Networks.Available);

            var bridge = Assert.Single(snapshot.Networks.Entries);
            Assert.Equal("vmbr0", bridge.Id);
            Assert.Equal("vmbr0", bridge.Name);
            Assert.Equal("vmbr0", bridge.Path);
            Assert.Equal("bridge", bridge.Properties["type"]);
            Assert.Equal("10.0.100.2/24", bridge.Properties["cidr"]);
            Assert.Equal("nic0", bridge.Properties["bridgePorts"]);
            Assert.Equal("1", bridge.Properties["active"]);
            Assert.Equal("pve", bridge.Properties["nodes"]);
            Assert.Equal("Exercise LAN", bridge.Properties["comment"]);
        }

        [Fact]
        public async Task GetInventoryAsync_GivesBridgesAndVnetsTerraformByTheirName()
        {
            var snapshot = await Read(Responder(vnets: """
            { "data": [ { "vnet": "vnet-dmz", "type": "vnet", "zone": "evpnzone", "tag": 200 } ] }
            """));

            foreach (var name in new[] { "vmbr0", "vnet-dmz" })
            {
                var network = snapshot.Networks.Entries.Single(x => x.Name == name);
                Assert.Equal([TerraformSnippets.Bpg, TerraformSnippets.Telmate], network.Terraform.Keys.Order());
                Assert.Contains($"network_device {{\n  bridge = \"{name}\"\n}}", network.Terraform[TerraformSnippets.Bpg]);
                Assert.Contains($"  bridge = \"{name}\"\n", network.Terraform[TerraformSnippets.Telmate]);
            }
        }

        [Fact]
        public async Task GetInventoryAsync_EmptySdnVnets_DoesNotFailOrAddAnything()
        {
            // our host has no SDN configured and returns [], which must not be an error
            var snapshot = await Read(DefaultResponder());

            Assert.True(snapshot.Networks.Available);
            Assert.Null(snapshot.Networks.Error);
            Assert.Single(snapshot.Networks.Entries);
        }

        [Fact]
        public async Task GetInventoryAsync_SdnNotAvailable_StillReportsBridges()
        {
            // an older or SDN-less Proxmox 404s the vnets endpoint
            var snapshot = await Read(request => request.RequestUri.AbsolutePath == "/api2/json/cluster/sdn/vnets"
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : DefaultResponder()(request));

            Assert.True(snapshot.Networks.Available);
            Assert.Null(snapshot.Networks.Error);
            Assert.Equal("vmbr0", Assert.Single(snapshot.Networks.Entries).Name);
        }

        [Fact]
        public async Task GetInventoryAsync_SdnVnets_AreIncludedAndMergedWithTheirBridge()
        {
            var snapshot = await Read(Responder(vnets: """
            { "data": [
              { "vnet": "vmbr0", "type": "vnet", "zone": "localzone", "tag": 100 },
              { "vnet": "vnet-dmz", "type": "vnet", "zone": "evpnzone", "alias": "dmz", "tag": 200 }
            ] }
            """));

            Assert.True(snapshot.Networks.Available);
            Assert.Equal(2, snapshot.Networks.Entries.Length);

            // a vnet realised as a node bridge enriches that entry instead of duplicating it
            var merged = snapshot.Networks.Entries.Single(x => x.Name == "vmbr0");
            Assert.Equal("bridge", merged.Properties["type"]);
            Assert.Equal("localzone", merged.Properties["zone"]);
            Assert.Equal("100", merged.Properties["tag"]);

            var vnet = snapshot.Networks.Entries.Single(x => x.Name == "vnet-dmz");
            Assert.Equal("vnet-dmz", vnet.Id);
            Assert.Equal("vnet-dmz", vnet.Path);
            Assert.Equal("vnet", vnet.Properties["type"]);
            Assert.Equal("evpnzone", vnet.Properties["zone"]);
            Assert.Equal("dmz", vnet.Properties["alias"]);
            Assert.Equal("200", vnet.Properties["tag"]);
        }

        [Fact]
        public async Task GetInventoryAsync_MultipleNodes_DedupesBridgesAndListsTheirNodes()
        {
            var snapshot = await Read(request => request.RequestUri.AbsolutePath switch
            {
                "/api2/json/nodes" => Json("""
                { "data": [ { "node": "pve", "status": "online" }, { "node": "pve2", "status": "online" } ] }
                """),
                "/api2/json/nodes/pve2/network" => Json("""
                { "data": [
                  { "iface": "vmbr0", "type": "bridge", "cidr": "10.0.100.3/24", "bridge_ports": "nic0", "active": 1 },
                  { "iface": "vmbr9", "type": "bridge", "bridge_ports": "nic1", "active": 0 }
                ] }
                """),
                _ => DefaultResponder()(request)
            });

            Assert.True(snapshot.Networks.Available);
            Assert.Equal(2, snapshot.Networks.Entries.Length);

            var shared = snapshot.Networks.Entries.Single(x => x.Name == "vmbr0");
            Assert.Equal("pve,pve2", shared.Properties["nodes"]);
            // first node wins for the per-node detail
            Assert.Equal("10.0.100.2/24", shared.Properties["cidr"]);

            var single = snapshot.Networks.Entries.Single(x => x.Name == "vmbr9");
            Assert.Equal("pve2", single.Properties["nodes"]);
            Assert.False(single.Properties.ContainsKey("cidr"));
        }

        [Fact]
        public async Task GetInventoryAsync_NodeListFails_TakesDownIsosAndNetworksOnly()
        {
            var snapshot = await Read(request => request.RequestUri.AbsolutePath == "/api2/json/nodes"
                ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : DefaultResponder()(request));

            Assert.False(snapshot.Networks.Available);
            Assert.Contains("node list", snapshot.Networks.Error);
            Assert.False(snapshot.Isos.Available);
            Assert.Contains("node list", snapshot.Isos.Error);

            Assert.True(snapshot.VmTemplates.Available);
            Assert.True(snapshot.Datastores.Available);
        }

        #endregion

        #region Locations, filters and capacity

        [Fact]
        public async Task GetInventoryAsync_ReadsTheConfigOnlyOfTemplatesThatAreListed()
        {
            var requested = new List<string>();
            var options = Options();
            options.Inventory.Resources.VmTemplates.Include = "^alpine";

            var snapshot = InventoryFilters.Apply(await Read(Track(requested, DefaultResponder()), options), options);

            Assert.Equal(["alpine-ct-template", "alpine-linux-template"], snapshot.VmTemplates.Entries.Select(x => x.Name));
            Assert.Contains("/api2/json/nodes/pve/qemu/105/config", requested);
            Assert.DoesNotContain("/api2/json/nodes/pve/qemu/106/config", requested);
        }

        [Fact]
        public async Task GetInventoryAsync_ATemplateIsInItsNodeAndPool()
        {
            var options = Options();
            options.Inventory.Resources.VmTemplates.Locations = ["golden", "PVE2"];

            var snapshot = InventoryFilters.Apply(await Read(Responder(vm: """
            { "data": [
              { "id": "qemu/105", "vmid": 105, "name": "in-pool", "node": "pve", "pool": "Golden", "type": "qemu", "template": 1 },
              { "id": "qemu/106", "vmid": 106, "name": "no-pool", "node": "pve", "type": "qemu", "template": 1 },
              { "id": "lxc/120", "vmid": 120, "name": "on-pve2", "node": "pve2", "type": "lxc", "template": 1 }
            ] }
            """), options), options);

            Assert.Equal(["in-pool", "on-pve2"], snapshot.VmTemplates.Entries.Select(x => x.Name));
            Assert.Equal("Golden", snapshot.VmTemplates.Entries[0].Properties["pool"]);
        }

        [Fact]
        public async Task GetInventoryAsync_ABridgeIsOnItsNodesAndAVnetInItsZone()
        {
            var options = Options();
            options.Inventory.Resources.Networks.Locations = ["evpnzone"];

            var snapshot = InventoryFilters.Apply(await Read(Responder(vnets: """
            { "data": [
              { "vnet": "vnet-dmz", "type": "vnet", "zone": "evpnzone", "tag": 200 },
              { "vnet": "vnet-lab", "type": "vnet", "zone": "simple" }
            ] }
            """), options), options);

            Assert.Equal(["vnet-dmz"], snapshot.Networks.Entries.Select(x => x.Name));

            options.Inventory.Resources.Networks.Locations = ["pve"];
            snapshot = InventoryFilters.Apply(await Read(DefaultResponder(), options), options);

            Assert.Contains("vmbr0", snapshot.Networks.Entries.Select(x => x.Name));
        }

        [Fact]
        public async Task GetInventoryAsync_GivesDatastoresTheirCapacity()
        {
            var snapshot = await Read(DefaultResponder());

            // node-local storage on two nodes is summed
            var local = snapshot.Datastores.Entries.Single(x => x.Name == "local");
            Assert.Equal("150000000000", local.Properties["capacity"]);
            Assert.Equal("110000000000", local.Properties["freeSpace"]);
            Assert.Equal("false", local.Properties["shared"]);
            Assert.Equal("pve,pve2", local.Properties["nodes"]);

            // shared storage repeats the same numbers on every node, so it's counted once
            var shared = snapshot.Datastores.Entries.Single(x => x.Name == "local-lvm");
            Assert.Equal("400000000000", shared.Properties["capacity"]);
            Assert.Equal("395000000000", shared.Properties["freeSpace"]);
            Assert.Equal("true", shared.Properties["shared"]);
        }

        [Fact]
        public async Task GetInventoryAsync_ListsDatastoresWithoutCapacityWhenItCannotBeRead()
        {
            var snapshot = await Read(request => request.RequestUri.PathAndQuery == "/api2/json/cluster/resources?type=storage"
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : DefaultResponder()(request));

            Assert.True(snapshot.Datastores.Available);
            Assert.All(snapshot.Datastores.Entries, x => Assert.False(x.Properties.ContainsKey("capacity")));
        }

        [Fact]
        public async Task GetInventoryAsync_DoesNotReadKindsThatAreTurnedOff()
        {
            var requested = new List<string>();
            var options = Options();
            options.Inventory.Resources.VmTemplates.Enabled = false;
            options.Inventory.Resources.Isos.Enabled = false;
            options.Inventory.Resources.Networks.Enabled = false;
            options.Inventory.Resources.Hosts.Enabled = false;

            var snapshot = InventoryFilters.Apply(await Read(Track(requested, DefaultResponder()), options), options);

            Assert.DoesNotContain(requested, x => x.Contains("/qemu/") || x.EndsWith("/network") || x.EndsWith("/content") || x == "/api2/json/nodes");
            Assert.DoesNotContain("/api2/json/cluster/sdn/vnets", requested);
            Assert.False(snapshot.VmTemplates.Enabled);
            Assert.False(snapshot.Hosts.Enabled);
            Assert.True(snapshot.Datastores.Available);
        }

        #endregion

        #region Independence

        [Fact]
        public async Task GetInventoryAsync_VmTemplatesFailIndependently()
        {
            var snapshot = await Read(request => request.RequestUri.PathAndQuery == "/api2/json/cluster/resources?type=vm"
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : DefaultResponder()(request));

            Assert.False(snapshot.VmTemplates.Available);
            Assert.Contains("403", snapshot.VmTemplates.Error);

            Assert.True(snapshot.Isos.Available);
            Assert.True(snapshot.Networks.Available);
            Assert.True(snapshot.Datastores.Available);
            Assert.NotNull(snapshot.LastUpdated);
        }

        #endregion

        #region Authentication

        [Fact]
        public async Task GetInventoryAsync_ApiToken_SendsThePveApiTokenHeaderAndNeverLogsIn()
        {
            var authorizations = new List<string>();
            var paths = new List<string>();

            var snapshot = await Read(request =>
            {
                paths.Add($"{request.Method} {request.RequestUri.AbsolutePath}");

                if (request.Headers.TryGetValues("Authorization", out var values))
                {
                    authorizations.Add(values.First());
                }

                return DefaultResponder()(request);
            });

            Assert.True(snapshot.VmTemplates.Available);

            // the exact wire format: PVEAPIToken=user@realm!tokenid=secret
            Assert.NotEmpty(authorizations);
            Assert.All(authorizations, x => Assert.Equal($"PVEAPIToken={ApiToken}", x));

            // a token is not exchanged for anything, so there is no ticket request
            Assert.DoesNotContain(paths, x => x.Contains("/access/ticket"));
            Assert.Contains("GET /api2/json/version", paths);
        }

        [Fact]
        public async Task GetInventoryAsync_NoApiToken_FallsBackToTheUsernamePasswordTicket()
        {
            var options = TicketOptions();
            var paths = new List<string>();
            string cookie = null;
            string csrf = null;
            var sawAuthorization = false;

            var snapshot = await Read(request =>
            {
                paths.Add($"{request.Method} {request.RequestUri.AbsolutePath}");

                sawAuthorization |= request.Headers.Contains("Authorization");

                if (request.Headers.TryGetValues("Cookie", out var cookies))
                {
                    cookie = cookies.First();
                }

                if (request.Headers.TryGetValues("CSRFPreventionToken", out var tokens))
                {
                    csrf = tokens.First();
                }

                return DefaultResponder()(request);
            }, options);

            Assert.True(snapshot.VmTemplates.Available);

            Assert.Contains("POST /api2/json/access/ticket", paths);
            Assert.False(sawAuthorization);

            // the ticket goes in the cookie url encoded, since it contains + : and =
            Assert.Equal($"PVEAuthCookie={Uri.EscapeDataString(Ticket)}", cookie);
            Assert.Equal("68E0AB01:csrf", csrf);
        }

        [Fact]
        public async Task GetInventoryAsync_PrefersTheApiTokenWhenBothAreSet()
        {
            var options = Options();
            options.Username = "caster-ro@pve";
            options.Password = Password;

            var paths = new List<string>();

            var snapshot = await Read(request =>
            {
                paths.Add($"{request.Method} {request.RequestUri.AbsolutePath}");
                return DefaultResponder()(request);
            }, options);

            Assert.True(snapshot.VmTemplates.Available);
            Assert.DoesNotContain(paths, x => x.Contains("/access/ticket"));
        }

        [Fact]
        public async Task GetInventoryAsync_ContentLibraryDoesNotApply()
        {
            var snapshot = await Read(DefaultResponder());

            Assert.False(snapshot.ContentLibrary.Applies);
            Assert.False(snapshot.ContentLibrary.Available);
            Assert.Equal(InventoryMessages.ContentLibraryNotOnProxmox, snapshot.ContentLibrary.Error);
        }

        /// <summary>
        /// A failed connection makes every other category unavailable, but Proxmox still
        /// has no content libraries to be unable to read.
        /// </summary>
        [Fact]
        public async Task GetInventoryAsync_RejectedApiToken_ContentLibraryStillDoesNotApply()
        {
            var snapshot = await Read(request => request.RequestUri.AbsolutePath == "/api2/json/version"
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : DefaultResponder()(request));

            Assert.False(snapshot.ContentLibrary.Applies);
            Assert.Equal(InventoryMessages.ContentLibraryNotOnProxmox, snapshot.ContentLibrary.Error);
        }

        [Fact]
        public async Task GetInventoryAsync_RejectedApiToken_EverythingUnavailable()
        {
            var snapshot = await Read(request => request.RequestUri.AbsolutePath == "/api2/json/version"
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : DefaultResponder()(request));

            Assert.Null(snapshot.LastUpdated);
            AssertAllUnavailable(snapshot);
            Assert.Contains("401", snapshot.VmTemplates.Error);
            Assert.All(AllErrors(snapshot), x => Assert.Equal(snapshot.VmTemplates.Error, x));
        }

        [Fact]
        public async Task GetInventoryAsync_RejectedTicketLogin_EverythingUnavailable()
        {
            var snapshot = await Read(
                request => request.RequestUri.AbsolutePath == "/api2/json/access/ticket"
                    ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    : DefaultResponder()(request),
                TicketOptions());

            Assert.Null(snapshot.LastUpdated);
            AssertAllUnavailable(snapshot);
            Assert.Contains("401", snapshot.VmTemplates.Error);
        }

        [Fact]
        public async Task GetInventoryAsync_AuthenticatedButUnprivileged_SaysSo()
        {
            var snapshot = await Read(request => request.RequestUri.AbsolutePath == "/api2/json/version"
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : DefaultResponder()(request));

            AssertAllUnavailable(snapshot);
            Assert.Contains("403", snapshot.VmTemplates.Error);
            Assert.Contains("lack permission", snapshot.VmTemplates.Error);
        }

        [Theory]
        [InlineData("not-a-token")]
        [InlineData("caster-ro@pve")]
        [InlineData("caster-ro@pve!inventory")]
        [InlineData("caster-ro@pve!inventory=")]
        [InlineData("caster-ro!inventory=secret")]
        public async Task GetInventoryAsync_MalformedApiToken_IsAConfigurationError(string apiToken)
        {
            var options = Options();
            options.ApiToken = apiToken;

            var calls = 0;

            var snapshot = await Read(request =>
            {
                calls++;
                return DefaultResponder()(request);
            }, options);

            AssertAllUnavailable(snapshot);
            Assert.Equal(0, calls);
            Assert.All(AllErrors(snapshot), x => Assert.Equal(InventoryMessages.ProxmoxApiTokenMalformed, x));

            // the message describes the shape and never echoes the value
            Assert.DoesNotContain(apiToken, snapshot.VmTemplates.Error);
        }

        [Fact]
        public async Task GetInventoryAsync_NoCredentialAtAll_ReportsNotConfigured()
        {
            var options = Options();
            options.ApiToken = null;

            var snapshot = await Read(DefaultResponder(), options);

            AssertAllUnavailable(snapshot);
            Assert.All(AllErrors(snapshot), x => Assert.Equal(InventoryMessages.ProxmoxNotConfigured, x));
        }

        [Fact]
        public async Task GetInventoryAsync_NoUrl_ReportsNotConfigured()
        {
            var options = Options();
            options.Url = "";

            var snapshot = await Read(DefaultResponder(), options);

            AssertAllUnavailable(snapshot);
            Assert.All(AllErrors(snapshot), x => Assert.Equal(InventoryMessages.ProxmoxNotConfigured, x));
        }

        [Theory]
        [InlineData("https://pve.test:8006", "https://pve.test:8006/api2/json/")]
        [InlineData("https://pve.test:8006/", "https://pve.test:8006/api2/json/")]
        [InlineData("https://pve.test:8006/api2/json", "https://pve.test:8006/api2/json/")]
        [InlineData("https://pve.test:8006/api2/json/", "https://pve.test:8006/api2/json/")]
        // the port is never guessed, so a reverse proxied Proxmox on 443 works
        [InlineData("https://pve.example.com", "https://pve.example.com/api2/json/")]
        public void BuildBaseUrl_AppendsTheApiRootWithoutGuessingThePort(string url, string expected)
        {
            Assert.Equal(expected, ProxmoxInventoryClient.BuildBaseUrl(url));
        }

        #endregion

        #region Secrets

        [Fact]
        public async Task GetInventoryAsync_NeverLeaksTheApiTokenOrItsSecret()
        {
            // an error path where the provider echoes the credential back at us
            var snapshot = await Read(_ => throw new HttpRequestException($"auth failed for {ApiToken}"));

            AssertAllUnavailable(snapshot);

            foreach (var error in AllErrors(snapshot))
            {
                Assert.DoesNotContain(ApiToken, error);
                Assert.DoesNotContain(TokenSecret, error);
                Assert.Contains("***", error);
            }
        }

        [Fact]
        public async Task GetInventoryAsync_NeverLeaksTheSecretHalfOnItsOwn()
        {
            var snapshot = await Read(_ => throw new HttpRequestException($"bad secret {TokenSecret}"));

            AssertAllUnavailable(snapshot);
            Assert.DoesNotContain(TokenSecret, snapshot.VmTemplates.Error);
        }

        [Fact]
        public async Task GetInventoryAsync_NeverLeaksThePassword()
        {
            var snapshot = await Read(
                _ => throw new HttpRequestException($"auth failed for {Password}"),
                TicketOptions());

            AssertAllUnavailable(snapshot);

            foreach (var error in AllErrors(snapshot))
            {
                Assert.DoesNotContain(Password, error);
                Assert.Contains("***", error);
            }
        }

        [Fact]
        public async Task GetInventoryAsync_NeverLeaksTheTicketItJustObtained()
        {
            var options = TicketOptions();

            // login succeeds, then a category read echoes the ticket back in an error
            var snapshot = await Read(request => request.RequestUri.AbsolutePath switch
            {
                "/api2/json/access/ticket" => Json(TicketBody),
                "/api2/json/version" => Json(VersionBody),
                "/api2/json/cluster/resources" => throw new HttpRequestException($"invalid cookie {Ticket}"),
                _ => DefaultResponder()(request)
            }, options);

            Assert.False(snapshot.VmTemplates.Available);
            Assert.DoesNotContain(Ticket, snapshot.VmTemplates.Error);
            Assert.Contains("***", snapshot.VmTemplates.Error);
        }

        [Fact]
        public void Redaction_IsSharedWithTheVsphereReader()
        {
            var options = new InfrastructureConnectionOptions { Password = Password, ApiToken = ApiToken };

            var redacted = InventoryRedaction.Redact($"{Password} and {ApiToken} and {TokenSecret}", options, Ticket);

            Assert.DoesNotContain(Password, redacted);
            Assert.DoesNotContain(ApiToken, redacted);
            Assert.DoesNotContain(TokenSecret, redacted);
        }

        /// <summary>
        /// Project members read inventory errors, and the API never returns a connection's
        /// address, so an error that quotes the url or host names the connection instead.
        /// </summary>
        [Fact]
        public void Redaction_NamesTheConnectionInsteadOfItsAddress()
        {
            var options = new InfrastructureConnectionOptions { Name = "lab-pve", Url = "https://PVE.example.test:8006/" };

            var redacted = InventoryRedaction.Redact(
                "GET https://pve.example.test:8006/api2/json failed: Connection refused (pve.example.test:8006), host pve.example.test", options);

            Assert.DoesNotContain("example.test", redacted);
            Assert.Equal("GET lab-pve/api2/json failed: Connection refused (lab-pve), host lab-pve", redacted);
        }

        #endregion

        #region Read only

        [Fact]
        public async Task GetInventoryAsync_OnlyIssuesGetsPlusTheOneLoginPost()
        {
            var methods = new List<string>();

            await Read(request =>
            {
                methods.Add($"{request.Method} {request.RequestUri.AbsolutePath}");
                return DefaultResponder()(request);
            }, TicketOptions());

            Assert.All(methods, x => Assert.True(
                x.StartsWith("GET ") || x == "POST /api2/json/access/ticket",
                $"unexpected non read-only request: {x}"));
        }

        #endregion

        #region Helpers

        private static InfrastructureConnectionOptions Options() => new()
        {
            Inventory = { Enabled = true, RefreshMinutes = 30 },
            Provider = "proxmox",
            Url = "https://pve.test:8006",
            ApiToken = ApiToken,
            InsecureSkipVerify = true,
        };

        private static InfrastructureConnectionOptions TicketOptions()
        {
            var options = Options();
            options.ApiToken = null;
            options.Username = "caster-ro@pve";
            options.Password = Password;
            return options;
        }

        #region Hosts

        private const string LoadedNodesBody = """
        { "data": [
          { "node": "pve", "status": "online", "type": "node", "cpu": 0.2534, "maxcpu": 8, "mem": 4294967296, "maxmem": 17179869184, "disk": 10737418240, "maxdisk": 107374182400, "uptime": 86400 },
          { "node": "pve2", "status": "offline", "type": "node" }
        ] }
        """;

        private const string GuestsBody = """
        { "data": [
          { "id": "qemu/103", "vmid": 103, "name": "web", "node": "pve", "type": "qemu", "template": 0, "status": "running" },
          { "id": "qemu/104", "vmid": 104, "name": "db", "node": "pve", "type": "qemu", "template": 0, "status": "stopped" },
          { "id": "lxc/130", "vmid": 130, "name": "dns", "node": "pve", "type": "lxc", "template": 0, "status": "running" },
          { "id": "qemu/105", "vmid": 105, "name": "alpine-linux-template", "node": "pve", "type": "qemu", "template": 1, "status": "stopped" }
        ] }
        """;

        [Fact]
        public async Task GetInventoryAsync_ListsEachNodeWithItsLoadAndGuests()
        {
            var snapshot = await Read(Responder(nodes: LoadedNodesBody, vm: GuestsBody));

            Assert.True(snapshot.Hosts.Available);
            Assert.Equal(["pve", "pve2"], snapshot.Hosts.Entries.Select(x => x.Name));

            var pve = snapshot.Hosts.Entries[0].Properties;
            Assert.Equal("online", pve["status"]);
            Assert.Equal("0.2534", pve["cpu"]);
            Assert.Equal("8", pve["maxcpu"]);
            Assert.Equal("4294967296", pve["mem"]);
            Assert.Equal("17179869184", pve["maxmem"]);
            Assert.Equal("107374182400", pve["maxdisk"]);
            // the template is not a guest
            Assert.Equal("3", pve["vmsTotal"]);
            Assert.Equal("2", pve["vmsRunning"]);

            var pve2 = snapshot.Hosts.Entries[1].Properties;
            Assert.Equal("offline", pve2["status"]);
            Assert.Equal("0", pve2["vmsTotal"]);
            Assert.False(pve2.ContainsKey("cpu"));

            Assert.Contains("node_name = \"pve\"", snapshot.Hosts.Entries[0].Terraform[TerraformSnippets.Bpg]);
            Assert.Contains("target_node = \"pve2\"", snapshot.Hosts.Entries[1].Terraform[TerraformSnippets.Telmate]);
        }

        [Fact]
        public async Task GetInventoryAsync_ListsNodesWithoutCountsWhenTheVmListFails()
        {
            var inner = Responder(nodes: LoadedNodesBody);
            var calls = 0;
            // The templates read the VM list first; fail only the hosts' read of it.
            var snapshot = await Read(request => request.RequestUri.PathAndQuery == "/api2/json/cluster/resources?type=vm" && ++calls == 2
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : inner(request));

            Assert.True(snapshot.VmTemplates.Available);
            Assert.True(snapshot.Hosts.Available);
            Assert.All(snapshot.Hosts.Entries, x => Assert.False(x.Properties.ContainsKey("vmsTotal")));
        }

        [Fact]
        public async Task GetInventoryAsync_HostsNeedTheNodeList()
        {
            var snapshot = await Read(request => request.RequestUri.AbsolutePath == "/api2/json/nodes"
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : DefaultResponder()(request));

            Assert.False(snapshot.Hosts.Available);
            Assert.StartsWith("Host discovery needs the Proxmox node list.", snapshot.Hosts.Error);
        }

        #endregion

        private static Func<HttpRequestMessage, HttpResponseMessage> DefaultResponder() => Responder();

        private static Func<HttpRequestMessage, HttpResponseMessage> Responder(
            string vm = null,
            string storage = null,
            string nodes = null,
            string network = null,
            string isos = null,
            string vnets = null,
            string storageResources = null) =>
            request =>
            {
                var path = request.RequestUri.AbsolutePath;

                if (request.RequestUri.PathAndQuery == "/api2/json/cluster/resources?type=storage")
                {
                    return Json(storageResources ?? StorageResourcesBody);
                }

                if (path.Contains("/storage/") && path.EndsWith("/content"))
                {
                    return Json(isos ?? IsoBody);
                }

                if (path.EndsWith("/network"))
                {
                    return Json(network ?? NetworkBody);
                }

                if (path.EndsWith("/qemu/105/config"))
                {
                    return Json(AlpineConfigBody);
                }

                if (path.EndsWith("/qemu/106/config"))
                {
                    return Json(TinyCoreConfigBody);
                }

                return path switch
                {
                    "/api2/json/access/ticket" => Json(TicketBody),
                    "/api2/json/version" => Json(VersionBody),
                    "/api2/json/cluster/resources" => Json(vm ?? VmBody),
                    "/api2/json/storage" => Json(storage ?? StorageBody),
                    "/api2/json/nodes" => Json(nodes ?? NodesBody),
                    "/api2/json/cluster/sdn/vnets" => Json(vnets ?? EmptyVnetsBody),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound)
                };
            };

        private static Func<HttpRequestMessage, HttpResponseMessage> Track(
            List<string> requested, Func<HttpRequestMessage, HttpResponseMessage> inner) =>
            request =>
            {
                requested.Add(request.RequestUri.AbsolutePath);
                return inner(request);
            };

        [Theory]
        [InlineData(false, "proxmox-inventory")]
        [InlineData(true, "proxmox-inventory-insecure")]
        public async Task GetInventoryAsync_InsecureSkipVerify_IsReadPerConnection(bool insecure, string expected)
        {
            using var handler = new StubHandler(DefaultResponder());
            var factory = new StubHttpClientFactory(handler);
            var client = new ProxmoxInventoryClient(factory, Substitute.For<ILogger<ProxmoxInventoryClient>>());

            var options = Options();
            options.InsecureSkipVerify = insecure;

            await client.GetInventoryAsync(options, CancellationToken.None);

            Assert.Equal(expected, Assert.Single(factory.Names));
        }

        private static async Task<InventorySnapshot> Read(
            Func<HttpRequestMessage, HttpResponseMessage> responder,
            InfrastructureConnectionOptions options = null)
        {
            using var handler = new StubHandler(responder);
            var client = new ProxmoxInventoryClient(
                new StubHttpClientFactory(handler),
                Substitute.For<ILogger<ProxmoxInventoryClient>>());

            return await client.GetInventoryAsync(options ?? Options(), CancellationToken.None);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private static IEnumerable<string> AllErrors(InventorySnapshot snapshot) =>
        [
            snapshot.VmTemplates.Error,
            snapshot.Isos.Error,
            snapshot.Networks.Error,
            snapshot.Datastores.Error
        ];

        private static void AssertAllUnavailable(InventorySnapshot snapshot)
        {
            Assert.False(snapshot.VmTemplates.Available);
            Assert.False(snapshot.Isos.Available);
            Assert.False(snapshot.Networks.Available);
            Assert.False(snapshot.Datastores.Available);
        }

        private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(responder(request));
        }

        /// <summary>
        /// The shared <c>StubHttpClientFactory</c>, plus the names asked for, which the insecure-skip-verify
        /// test reads and the shared one doesn't record.
        /// </summary>
        private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
        {
            public List<string> Names { get; } = [];

            public HttpClient CreateClient(string name)
            {
                Names.Add(name);
                return new(handler, disposeHandler: false);
            }
        }

        #endregion
    }
}
