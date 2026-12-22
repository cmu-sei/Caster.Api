// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using TerraformDotnet.Hcl.Common;
using TerraformDotnet.Hcl.Exceptions;
using TerraformDotnet.Hcl.Nodes;
using TerraformDotnet.Hcl.Reader;

namespace Caster.Api.Domain.Services.Terraform;

/// <summary>
/// Terraform's native syntax read through one HCL parser, so every check Caster makes of a file sees the same blocks,
/// attributes and expressions that Terraform does: comments, heredocs, strings that hold braces, and blocks of any depth.
/// </summary>
public static class TerraformHcl
{
    /// <summary>The file's syntax tree, or null when it is not valid HCL; <paramref name="error"/> then says why and where.</summary>
    public static HclFile Parse(string content, out string error)
    {
        error = null;
        var bytes = Encoding.UTF8.GetBytes(content ?? "");
        try
        {
            var file = HclFile.Load(bytes);
            if (OpenBlocks(bytes) is > 0 and var open)
            {
                error = open == 1 ? "a block is not closed" : $"{open} blocks are not closed";
                return null;
            }
            return file;
        }
        // a syntax error, or nesting too deep to read
        catch (HclException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public static HclFile Parse(string content) => Parse(content, out _);

    // The parser takes the end of the file for the end of any block still open, so a file cut off partway through a
    // block (a model answer that ran out of tokens) reads as complete. Its tokens show the blocks left open.
    private static int OpenBlocks(byte[] bytes)
    {
        var reader = new Utf8HclReader(bytes, new HclReaderOptions());
        var open = 0;
        while (reader.Read())
        {
            if (reader.TokenType == HclTokenType.BlockStart) open++;
            else if (reader.TokenType == HclTokenType.BlockEnd) open--;
        }
        return open;
    }

    public static HclAttribute Attribute(HclBody body, string name) =>
        body?.Attributes.FirstOrDefault(a => a.Name == name);

    /// <summary>The body's blocks and every block inside them, a dynamic block's content included, depth first.</summary>
    public static IEnumerable<HclBlock> Descendants(HclBody body)
    {
        foreach (var block in body?.Blocks ?? [])
        {
            yield return block;
            foreach (var inner in Descendants(block.Body))
                yield return inner;
        }
    }

    /// <summary>The attributes of the body and of every block inside it.</summary>
    public static IEnumerable<HclAttribute> AllAttributes(HclBody body) =>
        (body?.Attributes ?? []).Concat(Descendants(body).SelectMany(b => b.Body.Attributes));

    /// <summary>
    /// The value of a string or number literal, as Terraform would read it; null for anything else, a string that
    /// interpolates (<c>"web-${var.team}"</c>) included, since its value is only known when Terraform runs.
    /// </summary>
    public static string Literal(HclExpression expression) => expression switch
    {
        HclLiteralExpression { Kind: HclLiteralKind.String, Value: string s } when !Interpolates(s) => s,
        HclLiteralExpression { Kind: HclLiteralKind.Number, Value: var n } when n is not null => Convert.ToString(n, CultureInfo.InvariantCulture),
        HclTemplateExpression { IsHeredoc: false, Parts.Count: 0 } t when !Interpolates(t.RawContent) => t.RawContent,
        _ => null
    };

    /// <summary>
    /// Whether the expression only names something (<c>var.bridge</c>, <c>data.vsphere_network.net.id</c>,
    /// <c>network_device.value</c>), whose value is checked where it is set rather than here.
    /// </summary>
    public static bool IsReference(HclExpression expression) => expression switch
    {
        HclVariableExpression => true,
        HclAttributeAccessExpression a => IsReference(a.Source),
        HclIndexExpression => true,
        HclSplatExpression => true,
        // "${var.uplink}", the older way to write var.uplink
        HclLiteralExpression { Kind: HclLiteralKind.String, Value: string s } => OnlyInterpolatesAName.IsMatch(s),
        HclTemplateExpression { IsHeredoc: false } t => OnlyInterpolatesAName.IsMatch(t.RawContent ?? ""),
        _ => false
    };

    private static readonly Regex OnlyInterpolatesAName =
        new(@"^\$\{\s*[A-Za-z_][\w-]*(?:\.[A-Za-z_][\w-]*|\[[^\]\[]*\])*\s*\}$");

    /// <summary>The text of the node as written, for a message.</summary>
    public static string Text(string content, HclNode node)
    {
        var bytes = Encoding.UTF8.GetBytes(content ?? "");
        var start = Math.Clamp(node.Start.Offset, 0, bytes.Length);
        var end = Math.Clamp(node.End.Offset, start, bytes.Length);
        return Encoding.UTF8.GetString(bytes, start, end - start).Trim();
    }

    private static bool Interpolates(string value) =>
        value != null && (value.Contains("${", StringComparison.Ordinal) || value.Contains("%{", StringComparison.Ordinal));
}
