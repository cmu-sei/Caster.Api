// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services.Terraform;
using Caster.Api.Features.Designs;
using Caster.Api.Features.Files;
using Caster.Api.Infrastructure.Options;
using Caster.Api.Tests.Features.Designs;

namespace Caster.Api.Tests.Features.Files;

/// <summary>
/// <c>AiTerraformDraftBuilder.Review</c> - turning the model's files into a draft the designer can apply:
/// only files it may write, matched to the directory's own, with what the plan would reject called out.
/// </summary>
public class AiTerraformDraftBuilderTests
{
    private static readonly AiContextFile Main = new(Guid.NewGuid(), "main.tf", "variable \"vm_count\" {}\n", "lab", Editable: true);
    private static readonly AiContextFile Provider = new(Guid.NewGuid(), "provider.tf", "provider \"proxmox\" {}\nvariable \"node\" {}\n", "range", Editable: false);

    [Fact]
    public void Review_matches_a_file_to_the_directory_file_it_replaces()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"main.tf","content":"variable \"vm_count\" { default = 2 }\n"}]}""");

        var file = Assert.Single(draft.Files);
        Assert.Equal(Main.Id, file.ExistingFileId);
        Assert.Equal(Main.Content, file.ExistingContent);
        Assert.Equal(AiTerraformDraftBuilder.ContentHash(Main.Content), file.ExistingContentHash);
    }

    [Fact]
    public void Review_leaves_a_new_file_unmatched()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"network.tf","purpose":"lab network","content":"resource \"a\" \"b\" {}\n"}]}""");

        var file = Assert.Single(draft.Files);
        Assert.Null(file.ExistingFileId);
        Assert.Equal("lab network", file.Purpose);
    }

    [Fact]
    public void Review_drops_an_unchanged_file()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"main.tf","content":"variable \"vm_count\" {}\n"}]}""");

        Assert.Empty(draft.Files);
        Assert.Contains(draft.Warnings, w => w.Contains("main.tf is unchanged"));
    }

    [Theory]
    [InlineData("../escape.tf")]
    [InlineData("sub/dir.tf")]
    [InlineData(".hidden.tf")]
    [InlineData("")]
    public void Review_drops_a_file_with_a_bad_name(string name)
    {
        var draft = Review($$"""{"summary":"s","files":[{"name":"{{name}}","content":"x"}]}""");

        Assert.Empty(draft.Files);
        Assert.Contains(draft.Warnings, w => w.StartsWith("Dropped a file named"));
    }

    [Fact]
    public void Review_drops_the_second_file_of_a_name()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"a.tf","content":"# 1"},{"name":"A.tf","content":"# 2"}]}""");

        Assert.Equal("# 1", Assert.Single(draft.Files).Content);
    }

    [Fact]
    public void Review_warns_about_a_name_declared_in_a_parent_directory()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"vars.tf","content":"variable \"node\" {}\n"}]}""");

        Assert.Contains(draft.Warnings, w => w.Contains("variable \"node\" is declared more than once") && w.Contains("range/provider.tf"));
    }

    [Fact]
    public void Review_does_not_count_the_declarations_of_a_replaced_file()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"main.tf","content":"variable \"vm_count\" { default = 3 }\n"}]}""");

        Assert.DoesNotContain(draft.Warnings, w => w.Contains("declared more than once"));
    }

    [Fact]
    public void Review_does_not_count_a_commented_out_declaration()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"old.tf","content":"# variable \"node\" {}\n"}]}""");

        Assert.DoesNotContain(draft.Warnings, w => w.Contains("declared more than once"));
    }

    [Fact]
    public void Review_warns_about_a_literal_credential()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"p.tf","content":"api_token = \"abcd1234\"\n"}]}""");

        Assert.Contains(draft.Warnings, w => w.Contains("api_token is set to a literal value"));
    }

    [Fact]
    public void Review_accepts_a_credential_from_a_variable()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"p.tf","content":"api_token = \"${var.token}\"\npassword = var.password\n"}]}""");

        Assert.DoesNotContain(draft.Warnings, w => w.Contains("literal value"));
    }

    [Fact]
    public void Review_keeps_the_models_notes_as_warnings()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"n.tf","content":"# n"}],"notes":["Set var.node to the Proxmox node name."]}""");

        Assert.Contains("Set var.node to the Proxmox node name.", draft.Warnings);
    }

    [Fact]
    public void The_prompt_shows_a_file_that_sets_a_credential_without_its_value()
    {
        var file = new AiContextFile(Guid.NewGuid(), "secrets.tf", "locals {}\nadmin_password = \"Pr0d-Secret!\"\ntoken = var.token\n", "lab", false);

        var prompt = AiTerraformDraftBuilder.BuildUserPrompt("add a vm", [file], [], null);

        Assert.DoesNotContain("Pr0d-Secret!", prompt);
        Assert.Contains("admin_password = \"[redacted]\"", prompt);
        Assert.Contains("token = var.token", prompt);
        Assert.Contains("=== secrets.tf (read-only, from lab; credential values are hidden) ===", prompt);
    }

    /// <summary>The directory's own credential file is not mistaken for a parent's file of the same name, and is not drafted.</summary>
    [Fact]
    public void Review_drops_a_file_the_model_rewrites_when_the_directorys_own_copy_sets_a_credential()
    {
        var own = new AiContextFile(Guid.NewGuid(), "provider.tf", "password = \"Pr0d-Secret!\"\n", "lab", false, "sets a credential");

        var draft = AiTerraformDraftBuilder.Review(JsonDocument.Parse("""{"summary":"s","files":[{"name":"provider.tf","content":"# changed\n"},{"name":"vm.tf","content":"# vm\n"}]}""").RootElement, [own]);

        Assert.Equal(["vm.tf"], draft.Files.Select(f => f.Name));
        Assert.Contains("Dropped provider.tf: it sets a credential, so it cannot be changed here.", draft.Warnings);
        Assert.DoesNotContain(draft.Warnings, w => w.Contains("parent directory"));
    }

    /// <summary>
    /// An answer cut short or malformed, with a file's content missing or not a string, is no proposal to clear that file:
    /// the file is dropped with a warning, and the existing file is left alone.
    /// </summary>
    [Theory]
    [InlineData("""{"summary":"s","files":[{"name":"main.tf"},{"name":"vm.tf","content":"# vm\n"}]}""")]
    [InlineData("""{"summary":"s","files":[{"name":"main.tf","content":null},{"name":"vm.tf","content":"# vm\n"}]}""")]
    [InlineData("""{"summary":"s","files":[{"name":"main.tf","content":42},{"name":"vm.tf","content":"# vm\n"}]}""")]
    public void Review_drops_a_file_whose_content_is_missing_or_not_a_string(string answer)
    {
        var existing = new AiContextFile(Guid.NewGuid(), "main.tf", "# main\n", "lab", true);

        var draft = AiTerraformDraftBuilder.Review(JsonDocument.Parse(answer).RootElement, [existing]);

        Assert.Equal(["vm.tf"], draft.Files.Select(f => f.Name));
        Assert.Contains("Dropped main.tf: the answer gave no content for it.", draft.Warnings);
    }

    /// <summary>The cases a line-start, four-character, no-escape pattern missed.</summary>
    [Theory]
    [InlineData("pin_password = \"abc\"\n", "abc")]
    [InlineData("provider \"x\" { api_token = \"tok-123456\" }\n", "tok-123456")]
    [InlineData("settings = { user = \"u\", db_password = \"p4ssw0rd!\" }\n", "p4ssw0rd!")]
    [InlineData("admin_password = \"ab\\\"cdef-ghijk\"\n", "cdef-ghijk")]
    public void Redaction_hides_a_short_one_line_or_escaped_credential(string content, string secret)
    {
        Assert.True(AiTerraformDraftBuilder.HoldsLiteralSecret(content));
        var shown = AiTerraformDraftBuilder.ForModel(content);

        Assert.DoesNotContain(secret, shown);
        Assert.Contains("[redacted]", shown);
    }

    [Theory]
    [InlineData("admin_password = var.admin_password\n")]
    [InlineData("db_password = \"${var.db_password}\"\n")]
    [InlineData("password = \"\"\n")]
    [InlineData("# password = \"commented-out\"\n")]
    public void Redaction_leaves_a_variable_an_interpolation_an_empty_value_and_a_comment_alone(string content)
    {
        Assert.False(AiTerraformDraftBuilder.HoldsLiteralSecret(content));
        Assert.Equal(content, AiTerraformDraftBuilder.ForModel(content));
    }

    /// <summary>Run output is redacted by an unanchored pattern, so a long run of name characters must not make it quadratic.</summary>
    [Fact]
    public void Redacting_text_is_fast_on_a_long_run_of_name_characters()
    {
        var text = new string('a', 50_000);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var shown = AiTerraformDraftBuilder.RedactText(text);

        watch.Stop();
        Assert.Equal(text, shown);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Redacting_text_is_fast_on_a_long_identifier_holding_many_credential_names()
    {
        var text = "Error on line 2: " + string.Concat(Enumerable.Repeat("token", 40_000)) + " = var.input";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var shown = AiTerraformDraftBuilder.RedactText(text);

        watch.Stop();
        Assert.Equal(text, shown);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Redacting_text_hides_a_credential_after_a_line_number_and_keeps_other_arguments()
    {
        var shown = AiTerraformDraftBuilder.RedactText("on main.tf line 4: 4: admin_password = \"hunter22\" name = \"web\"");

        Assert.DoesNotContain("hunter22", shown);
        Assert.Contains("name = \"web\"", shown);
    }

    /// <summary>Terraform's unterminated-string diagnostic quotes the next line too, so an ordinary value must not swallow it.</summary>
    [Fact]
    public void Redacting_text_finds_a_credential_after_an_unfinished_string()
    {
        var shown = AiTerraformDraftBuilder.RedactText("name = \"unfinished\nadmin_password = \"LiveCredential123\"\n");

        Assert.DoesNotContain("LiveCredential123", shown);
    }

    [Fact]
    public void Redaction_leaves_a_file_with_no_literal_credential_as_it_is()
    {
        const string content = "variable \"password\" {\n  sensitive = true\n}\nadmin_password = var.admin_password\nname = \"web\"\n";

        Assert.Equal(content, AiTerraformDraftBuilder.ForModel(content));
    }

    [Fact]
    public void Review_lists_the_models_assumptions_apart_from_its_warnings()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"n.tf","content":"# n"}],"assumptions":["Reuses var.attacker_template for the second attacker.","  ","Puts it on red-net."],"notes":["Set var.node."]}""");

        Assert.Equal(["Reuses var.attacker_template for the second attacker.", "Puts it on red-net."], draft.Assumptions);
        Assert.DoesNotContain(draft.Warnings, w => w.Contains("attacker_template") || w.Contains("red-net"));
        Assert.Contains("Set var.node.", draft.Warnings);
    }

    [Fact]
    public void Review_without_assumptions_leaves_the_list_empty()
    {
        Assert.Empty(Review("""{"summary":"s","files":[{"name":"n.tf","content":"# n"}]}""").Assumptions);
    }

    [Fact]
    public void BuildToolSchema_asks_for_assumptions_and_the_prompt_says_what_they_are()
    {
        Assert.True(AiTerraformDraftBuilder.BuildToolSchema()["properties"]!.AsObject().ContainsKey("assumptions"));
        Assert.Contains("In assumptions, list each decision the request did not settle", AiTerraformDraftBuilder.BuildSystemPrompt([], null, []));
    }

    [Fact]
    public void Review_of_no_files_says_so()
    {
        var draft = Review("""{"summary":"nothing to do","files":[]}""");

        Assert.Contains("The draft changes no files.", draft.Warnings);
    }

    [Theory]
    [InlineData("resource \"a\" \"b\" {\n  tags = { x = [1, (2)] }\n}\n")]
    [InlineData("locals {\n  s = \"brace } in a string\"\n}\n")]
    [InlineData("locals {\n  s = \"${var.a}-${join(\",\", var.b)}\"\n}\n")]
    [InlineData("# } a comment\n// ] another\n/* ) and\n a block */\nx = 1\n")]
    [InlineData("locals {\n  script = <<-EOT\n    if [ -z \"$X\" ]; then {\n  EOT\n}\n")]
    [InlineData("a {\n  b {\n  }\n} # c\n")]
    [InlineData("a { x = 1 }")]
    public void Parse_accepts_valid_hcl(string content) =>
        Assert.NotNull(TerraformHcl.Parse(content, out _));

    [Theory]
    [InlineData("resource \"a\" \"b\" {\n")]
    [InlineData("x = [1, 2}\n")]
    [InlineData("x = \"unterminated\n")]
    [InlineData("x = <<EOT\nnever ends\n")]
    [InlineData("resource \"a\" \"b\" {\n  x = 1\n")]
    [InlineData("a {\n  b {\n    x = 1\n  }\n")]
    public void Parse_rejects_broken_hcl_and_says_why(string content)
    {
        Assert.Null(TerraformHcl.Parse(content, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Review_warns_about_a_file_that_is_not_valid_hcl()
    {
        var draft = Review("""{"summary":"s","files":[{"name":"bad.tf","content":"resource \"a\" \"b\" {\n"}]}""");

        Assert.Contains(draft.Warnings, w => w.StartsWith("bad.tf: it is not valid HCL"));
    }

    [Fact]
    public void Review_does_not_take_two_aliased_providers_for_duplicates()
    {
        const string providers = "provider \"vsphere\" {\n  alias = \"primary\"\n}\nprovider \"vsphere\" {\n  alias = \"secondary\"\n}\n";
        var draft = Review(JsonSerializer.Serialize(new { summary = "s", files = new[] { new { name = "providers.tf", content = providers } } }));

        Assert.DoesNotContain(draft.Warnings, w => w.Contains("vsphere"));
    }

    [Fact]
    public void Review_warns_about_two_providers_with_the_same_alias()
    {
        const string providers = "provider \"vsphere\" {\n  alias = \"a\"\n}\nprovider \"vsphere\" {\n  alias = \"a\"\n}\n";
        var draft = Review(JsonSerializer.Serialize(new { summary = "s", files = new[] { new { name = "providers.tf", content = providers } } }));

        Assert.Contains(draft.Warnings, w => w.Contains("vsphere"));
    }

    [Fact]
    public void BuildUserPrompt_marks_which_files_may_change()
    {
        var prompt = AiTerraformDraftBuilder.BuildUserPrompt("add a vm", [Main, Provider], ["base: module \"net\" (network)"], Main);

        Assert.Contains("=== main.tf (editable, this directory) ===", prompt);
        Assert.Contains("=== provider.tf (read-only, from range) ===", prompt);
        Assert.Contains("The designer is editing main.tf.", prompt);
        Assert.Contains("base: module \"net\" (network)", prompt);
    }

    [Fact]
    public void Review_checks_the_drafted_names_against_the_inventory()
    {
        var draft = ReviewWithInventory("""
            {"summary":"s","files":[{"name":"vm.tf","content":"resource \"proxmox_virtual_environment_vm\" \"web\" {\n  clone {\n    vm_id = 9000\n  }\n  network_device {\n    bridge = \"vmbr0\"\n  }\n  network_device {\n    bridge = \"dmz\"\n  }\n}\n"}],
             "topology":{"segments":[],"machines":[]}}
            """);

        Assert.True(draft.Inventory.Checked);
        Assert.Equal(["9000", "vmbr0"], draft.Inventory.Found.Select(f => f.Name).Order());
        Assert.Equal("dmz", Assert.Single(draft.Inventory.Unknown).Name);
        Assert.Contains(draft.Warnings, w => w.StartsWith("vm.tf proxmox_virtual_environment_vm.web: network 'dmz' is not in the Proxmox inventory"));
    }

    [Fact]
    public void Review_accepts_a_network_the_draft_creates()
    {
        var draft = ReviewWithInventory("""
            {"summary":"s","files":[{"name":"net.tf","content":"resource \"proxmox_virtual_environment_sdn_vnet\" \"dmz\" {\n  id = \"dmz\"\n}\nresource \"proxmox_virtual_environment_vm\" \"web\" {\n  network_device {\n    bridge = \"dmz\"\n  }\n}\n"}],
             "topology":{"segments":[{"name":"dmz","role":"Dmz","network":"dmz"}],"machines":[]}}
            """);

        Assert.Empty(draft.Inventory.Unknown);
    }

    [Theory]
    [InlineData("resource \"proxmox_virtual_environment_sdn_vnet\" \"range_net\" {\n  id = var.vnet_name\n  zone = \"crucible\"\n}\n")]
    [InlineData("module \"range_net\" {\n  source = \"git::https://example.com/crucible-modules/proxmox-network?ref=v1\"\n}\n")]
    public void Review_does_not_check_segment_networks_when_the_draft_creates_networks(string net)
    {
        var json = JsonSerializer.Serialize(new
        {
            summary = "s",
            files = new[] { new { name = "net.tf", content = net } },
            topology = new
            {
                segments = new[] { new { name = "red", role = "Attacker", network = "Created by range_net (vnet in zone crucible)" } },
                machines = Array.Empty<object>()
            }
        });

        var draft = ReviewWithInventory(json);

        Assert.Empty(draft.Inventory.Unknown);
        Assert.DoesNotContain(draft.Warnings, w => w.Contains("not in the Proxmox inventory"));
    }

    [Fact]
    public void Review_still_checks_segment_networks_when_the_draft_creates_none()
    {
        var draft = ReviewWithInventory("""
            {"summary":"s","files":[{"name":"vars.tf","content":"variable \"x\" {}\n"}],
             "topology":{"segments":[{"name":"dmz","role":"Dmz","network":"nosuchbridge"}],"machines":[]}}
            """);

        Assert.Equal("nosuchbridge", Assert.Single(draft.Inventory.Unknown).Name);
    }

    [Fact]
    public void Review_returns_the_topology_plan_and_its_problems()
    {
        var draft = Review("""
            {"summary":"s","files":[{"name":"n.tf","content":"# n"}],
             "topology":{"segments":[{"name":"a","role":"Server","cidr":"10.0.0.0/16"},{"name":"b","role":"Server","cidr":"10.0.1.0/24"}],"machines":[]}}
            """);

        Assert.Equal(2, draft.Topology.Segments.Count);
        Assert.NotNull(draft.Topology.Totals);
        Assert.Contains(draft.Warnings, w => w.Contains("overlap"));
        Assert.Null(draft.Inventory);
    }

    [Fact]
    public void Review_says_when_a_draft_of_machines_gives_no_plan()
    {
        var withMachine = Review("""{"summary":"s","files":[{"name":"vm.tf","content":"resource \"vsphere_virtual_machine\" \"a\" {}\n"}]}""");
        var withoutMachine = Review("""{"summary":"s","files":[{"name":"vars.tf","content":"variable \"x\" {}\n"}]}""");

        Assert.Contains(AiTopology.NoPlan, withMachine.Warnings);
        Assert.DoesNotContain(AiTopology.NoPlan, withoutMachine.Warnings);
    }

    [Fact]
    public void BuildSystemPrompt_carries_the_topology_guidance_and_the_inventory()
    {
        var prompt = AiTerraformDraftBuilder.BuildSystemPrompt([], "Infrastructure inventory: what exists on the hypervisor now.\n");

        Assert.Contains("Range topology:", prompt);
        Assert.Contains("RFC 1918", prompt);
        Assert.Contains("Infrastructure inventory: what exists on the hypervisor now.", prompt);
    }

    [Fact]
    public void BuildSystemPrompt_asks_for_guest_agents_and_the_vnc_clipboard()
    {
        var prompt = AiTerraformDraftBuilder.BuildSystemPrompt([], null, []);

        Assert.Contains("open-vm-tools", prompt);
        Assert.Contains("qemu-guest-agent", prompt);
        Assert.Contains("spice-vdagent", prompt);
        Assert.Contains("agent { enabled = true }", prompt);
        Assert.Contains("enable_vnc_clipboard", prompt);
        Assert.Contains("clipboard = \"vnc\"", prompt);
        Assert.Contains("cannot live-migrate", prompt);
    }

    [Fact]
    public void BuildSystemPrompt_names_the_provider_variables_the_runs_set()
    {
        var prompt = AiTerraformDraftBuilder.BuildSystemPrompt([], null, ["PROXMOX_VE_API_TOKEN", "PROXMOX_VE_ENDPOINT"]);

        Assert.Contains("Caster sets these environment variables for every Terraform run", prompt);
        Assert.Contains("PROXMOX_VE_API_TOKEN, PROXMOX_VE_ENDPOINT", prompt);
        Assert.Contains("provider \"proxmox\" {}", prompt);
        Assert.DoesNotContain("environment variables for every", AiTerraformDraftBuilder.BuildSystemPrompt([], null, []));
    }

    [Fact]
    public void BuildToolSchema_offers_the_topology_plan()
    {
        Assert.True(AiTerraformDraftBuilder.BuildToolSchema()["properties"]!.AsObject().ContainsKey(AiTopology.ToolProperty));
    }

    private static AiTerraformDraft Review(string json) =>
        AiTerraformDraftBuilder.Review(JsonDocument.Parse(json).RootElement, new List<AiContextFile> { Main, Provider });

    private static AiTerraformDraft ReviewWithInventory(string json)
    {
        var inventory = AiInventory.Load(AiInventoryTests.Service(("default", InfrastructureProviders.Proxmox, AiInventoryTests.Proxmox())), [Hypervisors.Proxmox]);
        return AiTerraformDraftBuilder.Review(JsonDocument.Parse(json).RootElement, new List<AiContextFile> { Main, Provider }, inventory, [Hypervisors.Proxmox]);
    }
}
