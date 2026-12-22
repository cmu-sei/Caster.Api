// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Caster.Api.Domain.Services.Terraform;
using TerraformDotnet.Hcl.Nodes;

namespace Caster.Api.Domain.Services.Modules;

/// <summary>
/// Reads the provider source addresses (such as <c>bpg/proxmox</c>) a Module root
/// declares under <c>terraform { required_providers { ... } }</c>, from its <c>.tf</c>
/// and <c>.tf.json</c> files. Only the root's own files are read, not nested modules.
/// </summary>
public static class TerraformProviderReader
{
    /// <summary>
    /// Lower-cased, distinct and sorted. Empty when the root declares none, as a Module
    /// that only uses built-in or implicit providers does.
    /// </summary>
    public static string[] Read(string directory)
    {
        var sources = new SortedSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(directory))
            return [];

        foreach (var path in Directory.EnumerateFiles(directory))
        {
            try
            {
                if (path.EndsWith(".tf.json", StringComparison.OrdinalIgnoreCase))
                    ReadJson(File.ReadAllBytes(path), sources);
                else if (path.EndsWith(".tf", StringComparison.OrdinalIgnoreCase))
                    ReadHcl(File.ReadAllText(path), sources);
            }
            catch (JsonException)
            {
                // A file that does not parse declares nothing we can use; the variables
                // and outputs files report their own errors.
            }
        }

        return sources.ToArray();
    }

    /// <summary>
    /// The sources of <c>terraform { required_providers { name = { source = "..." } } }</c>, through the shared parser. A
    /// file that is not valid HCL declares nothing we can use, as with a <c>.tf.json</c> that does not parse.
    /// </summary>
    public static void ReadHcl(string text, ISet<string> sources)
    {
        var file = TerraformHcl.Parse(text);
        foreach (var terraform in file?.Body.Blocks.Where(b => b.Type == "terraform") ?? [])
            foreach (var required in terraform.Body.Blocks.Where(b => b.Type == "required_providers"))
                foreach (var provider in required.Body.Attributes)
                    if (provider.Value is HclObjectExpression o
                        && o.Elements.FirstOrDefault(e => Key(e) == "source") is { } source
                        && TerraformHcl.Literal(source.Value) is { } address
                        && !string.IsNullOrWhiteSpace(address))
                        sources.Add(address.Trim().ToLowerInvariant());
    }

    // an object key, written bare (source = ...) or quoted ("source" = ...)
    private static string Key(HclObjectElement element) => element.Key switch
    {
        HclVariableExpression v => v.Name,
        var e => TerraformHcl.Literal(e)
    };

    public static void ReadJson(byte[] json, ISet<string> sources)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("terraform", out var terraform))
            return;

        // "terraform" may be one block or a list of them, and so may "required_providers".
        foreach (var block in Blocks(terraform))
        {
            if (!block.TryGetProperty("required_providers", out var required))
                continue;

            foreach (var providers in Blocks(required))
            {
                foreach (var provider in providers.EnumerateObject())
                {
                    if (provider.Value.ValueKind == JsonValueKind.Object &&
                        provider.Value.TryGetProperty("source", out var source) &&
                        source.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(source.GetString()))
                    {
                        sources.Add(source.GetString().Trim().ToLowerInvariant());
                    }
                }
            }
        }
    }

    private static IEnumerable<JsonElement> Blocks(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => [element],
            JsonValueKind.Array => element.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object),
            _ => []
        };
}
