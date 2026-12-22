// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services.Terraform;
using Caster.Api.Features.Designs;
using TerraformDotnet.Hcl.Nodes;

namespace Caster.Api.Features.Files;

/// <summary>
/// Reads what Terraform says about the range from HCL, through the shared parser (<see cref="TerraformHcl"/>): which
/// hypervisors it builds on, the template, network and datastore names it sets as literals, the ones it sets by an
/// expression that can only be known when Terraform runs, and the networks it creates itself. A file that is not valid
/// HCL says nothing here; the draft reports it on its own.
/// </summary>
public static class AiTerraformReferences
{
    // resources that create a network a machine can then attach to by name, and the argument that names it
    private static readonly Dictionary<string, (string Hypervisor, string[] Names)> NetworkResources = new()
    {
        ["proxmox_virtual_environment_network_linux_bridge"] = (Hypervisors.Proxmox, ["name"]),
        ["proxmox_virtual_environment_network_linux_vlan"] = (Hypervisors.Proxmox, ["name"]),
        ["proxmox_virtual_environment_sdn_vnet"] = (Hypervisors.Proxmox, ["id", "vnet"]),
        ["proxmox_sdn_vnet"] = (Hypervisors.Proxmox, ["id", "vnet"]),
        ["vsphere_distributed_port_group"] = (Hypervisors.VSphere, ["name"]),
        ["vsphere_host_port_group"] = (Hypervisors.VSphere, ["name"]),
    };

    private static readonly Regex ProviderSource = new(@"^(?:[^/]+/)?(?:bpg|telmate|hashicorp|vmware)/(proxmox|vsphere)$", RegexOptions.IgnoreCase);
    private static readonly Regex ProviderType = new(@"^(proxmox|vsphere)(_|$)", RegexOptions.IgnoreCase);

    // a module source whose last path part names a network, e.g. git::https://host/crucible-modules/proxmox-network?ref=v1
    private static readonly Regex NetworkModuleSource = new(@"/[^/?]*network[^/?]*(\?.*)?$", RegexOptions.IgnoreCase);

    /// <summary>
    /// The hypervisors the files build on, from their required providers' sources and their resource, data and provider
    /// types, in <see cref="Hypervisors.All"/> order. Empty when they name neither.
    /// </summary>
    public static string[] DetectHypervisors(IEnumerable<string> contents)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in contents.Select(TerraformHcl.Parse).Where(f => f != null))
        {
            foreach (var block in file.Body.Blocks.Where(b => b.Type == "terraform"))
                foreach (var required in block.Body.Blocks.Where(b => b.Type == "required_providers"))
                    foreach (var provider in required.Body.Attributes)
                        if (provider.Value is HclObjectExpression o
                            && o.Elements.FirstOrDefault(e => Key(e) == "source") is { } source
                            && TerraformHcl.Literal(source.Value) is { } address
                            && ProviderSource.Match(address.Trim()) is { Success: true } m)
                            found.Add(m.Groups[1].Value);

            foreach (var block in file.Body.Blocks.Where(b => b.Type is "resource" or "data" or "provider" && b.Labels.Count > 0))
                if (ProviderType.Match(block.Labels[0]) is { Success: true } m)
                    found.Add(m.Groups[1].Value);
        }
        return Hypervisors.All.Where(h => found.Contains(h)).ToArray();
    }

    /// <summary>
    /// The template, network and datastore names the file sets: as literals, to be looked up, and by an expression,
    /// marked <see cref="AiNameUse.Unresolved"/>. One that only names a variable or a data source is left to where that
    /// is set.
    /// </summary>
    public static IEnumerable<AiNameUse> NameUses(string fileName, string content)
    {
        var file = TerraformHcl.Parse(content);
        if (file == null)
            yield break;

        if (fileName.EndsWith(".tfvars", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var assignment in file.Body.Attributes)
                if (KindOfVariable(assignment.Name) is { } kind && Use(kind, assignment.Value, content, $"{fileName} {assignment.Name}", null) is { } use)
                    yield return use;
            yield break;
        }

        foreach (var block in file.Body.Blocks)
        {
            if (block.Type == "variable" && block.Labels.Count == 1)
            {
                if (KindOfVariable(block.Labels[0]) is { } kind && TerraformHcl.Attribute(block.Body, "default") is { } d
                    && Use(kind, d.Value, content, $"{fileName} variable {block.Labels[0]}", null) is { } use)
                    yield return use;
                continue;
            }
            if (block.Labels.Count != 2)
                continue;
            var (type, where) = (block.Labels[0], $"{fileName} {block.Labels[0]}.{block.Labels[1]}");

            if (block.Type == "data" && type.StartsWith("vsphere_", StringComparison.Ordinal))
            {
                var kind = type switch
                {
                    "vsphere_virtual_machine" => AiInventoryKind.Template,
                    "vsphere_network" => AiInventoryKind.Network,
                    "vsphere_datastore" => AiInventoryKind.Datastore,
                    _ => (AiInventoryKind?)null
                };
                if (kind != null && TerraformHcl.Attribute(block.Body, "name") is { } n && Use(kind.Value, n.Value, content, where, Hypervisors.VSphere) is { } use)
                    yield return use;
                continue;
            }

            if (block.Type == "resource" && type is "proxmox_virtual_environment_vm" or "proxmox_vm_qemu")
            {
                // at any depth: network_device, a dynamic block's content, disk, initialization
                foreach (var attribute in TerraformHcl.AllAttributes(block.Body).Where(a => a.Name == "bridge"))
                    if (Use(AiInventoryKind.Network, attribute.Value, content, where, Hypervisors.Proxmox) is { } use)
                        yield return use;
                // bpg: clone { vm_id = 9000 }; Telmate: clone = "template-name"
                foreach (var clone in TerraformHcl.Descendants(block.Body).Where(b => b.Type == "clone"))
                    if (TerraformHcl.Attribute(clone.Body, "vm_id") is { } id && Use(AiInventoryKind.Template, id.Value, content, where, Hypervisors.Proxmox, byVmId: true) is { } use)
                        yield return use;
                if (TerraformHcl.Attribute(block.Body, "clone") is { } byName && Use(AiInventoryKind.Template, byName.Value, content, where, Hypervisors.Proxmox) is { } named)
                    yield return named;
                foreach (var attribute in TerraformHcl.AllAttributes(block.Body).Where(a => a.Name is "datastore_id" or "storage"))
                    if (Use(AiInventoryKind.Datastore, attribute.Value, content, where, Hypervisors.Proxmox) is { } use)
                        yield return use;
            }
        }
    }

    // a literal is looked up; an expression is reported unchecked; a bare reference is checked where it is set
    private static AiNameUse Use(AiInventoryKind kind, HclExpression value, string content, string where, string hypervisor, bool byVmId = false)
    {
        if (TerraformHcl.Literal(value) is { } literal)
        {
            if (string.IsNullOrWhiteSpace(literal))
                return null;
            return new AiNameUse(kind, literal, where, hypervisor, ByVmId: byVmId || IsVmId(kind, literal));
        }
        if (TerraformHcl.IsReference(value) || value is HclLiteralExpression { Kind: HclLiteralKind.Null })
            return null;
        return new AiNameUse(kind, TerraformHcl.Text(content, value), where, hypervisor, ByVmId: byVmId, Unresolved: true);
    }

    /// <summary>
    /// The networks the files create, named literally, which a draft may use though the inventory does not have them yet.
    /// </summary>
    public static IEnumerable<string> CreatedNetworks(string content)
    {
        var file = TerraformHcl.Parse(content);
        foreach (var block in file?.Body.Blocks ?? [])
            if (block.Type == "resource" && block.Labels.Count == 2 && NetworkResources.TryGetValue(block.Labels[0], out var resource)
                && resource.Names.Select(n => TerraformHcl.Literal(TerraformHcl.Attribute(block.Body, n)?.Value)).FirstOrDefault(n => n != null) is { } name)
                yield return name;
    }

    /// <summary>
    /// Whether the content creates a network: a network resource, named literally or not, or a module whose
    /// source is a network module such as proxmox-network.
    /// </summary>
    public static bool CreatesNetworks(string content)
    {
        var file = TerraformHcl.Parse(content);
        return (file?.Body.Blocks ?? []).Any(b =>
            (b.Type == "resource" && b.Labels.Count == 2 && NetworkResources.ContainsKey(b.Labels[0]))
            || (b.Type == "module" && TerraformHcl.Literal(TerraformHcl.Attribute(b.Body, "source")?.Value) is { } source && NetworkModuleSource.IsMatch(source)));
    }

    /// <summary>
    /// The kind of name a variable holds, from its name: template, network or datastore. Null for any other.
    /// </summary>
    public static AiInventoryKind? KindOfVariable(string name)
    {
        var n = (name ?? "").ToLowerInvariant();
        if (n.Contains("template"))
            return AiInventoryKind.Template;
        if (n.Contains("datastore") || n.Contains("storage"))
            return AiInventoryKind.Datastore;
        if (n.Contains("network") || n.Contains("bridge") || n.Contains("vnet") || n.Contains("port_group") || n.Contains("portgroup"))
            return n.Contains("cidr") || n.Contains("address") || n.Contains("mask") || n.Contains("gateway") ? null : AiInventoryKind.Network;
        return null;
    }

    private static bool IsVmId(AiInventoryKind kind, string value) =>
        kind == AiInventoryKind.Template && value.Length > 0 && value.All(char.IsDigit);

    // an object key, written bare (source = ...) or quoted ("source" = ...)
    private static string Key(HclObjectElement element) => element.Key switch
    {
        HclVariableExpression v => v.Name,
        var e => TerraformHcl.Literal(e)
    };
}
