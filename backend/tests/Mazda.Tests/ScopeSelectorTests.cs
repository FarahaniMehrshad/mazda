using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.Workspaces;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Workspaces;
using Mazda.Infrastructure.Llm;
using Xunit;
using ScriptedChat = Mazda.Tests.PlannerTests.ScriptedChat;
using Gateway = Mazda.Tests.WorkspaceTests.Gateway;

namespace Mazda.Tests;

/// <summary>The section picker of a workspace run.</summary>
public class ScopeSelectorTests
{
    private static RunScope Scope(int signatures, int functionsEach = 2, string? description = null)
    {
        var owner = Guid.NewGuid();
        var root = Workspace.Create(owner, "Shop", "The shop.", null);
        var sigs = Enumerable.Range(1, signatures).Select(i =>
        {
            var s = Signature.Create(owner, $"Section{i}", null, null, description ?? $"Section {i}. Details.");
            s.MoveToWorkspace(root.Id);
            for (var f = 0; f < functionsEach; f++)
                s.AddFunction(SignatureFunction.Create($"Do{f}", FunctionKind.Action,
                    $"Does thing {f} in section {i}. A second sentence that is left out.", "{}", "{}", "await page.click('x');", f));
            return s;
        }).ToList();
        return WorkspaceScopeResolver.Build(new[] { root }, sigs, new Dictionary<Guid, IReadOnlyList<Signature>>());
    }

    [Fact]
    public void Picked_sections_match_any_case_and_unique_signature_names()
    {
        var valid = new[] { ("Orders", "Orders"), ("Sales_Table", "Table"), ("Shop_Table", "Table"), ("OrdersTable", "Orders Table") };

        var (picked, why) = LlmScopeSelector.Parse("""{"reasoning":"r","signatures":["orders","Orders Table","Table"]}""", valid);
        Assert.Equal(new[] { "Orders", "OrdersTable" }, picked);   // "Table" is two signatures' name: not guessed
        Assert.Equal("r", why);

        var (none, reason) = LlmScopeSelector.Parse("""{"reasoning":"Use the Invoices section","signatures":["Invoices"]}""", valid);
        Assert.Empty(none);
        Assert.Contains("does not have (Invoices)", reason);

        var (declined, own) = LlmScopeSelector.Parse("""{"reasoning":"Nothing here sends invoices.","signatures":[]}""", valid);
        Assert.Empty(declined);
        Assert.Equal("Nothing here sends invoices.", own);
    }

    [Fact]
    public async Task A_small_workspace_uses_every_signature_without_an_llm_call()
    {
        var chat = new ScriptedChat();
        var pick = await new LlmScopeSelector(new Gateway(chat)).SelectAsync(Scope(3), "do it", null, null);
        Assert.Equal(3, pick.Namespaces.Count);
        Assert.Equal(0, chat.Calls);
        Assert.Equal(0, pick.TokensUsed);
    }

    [Fact]
    public async Task The_pick_drops_unknown_namespaces_and_keeps_scope_order()
    {
        var chat = new ScriptedChat("""{"reasoning":"Sections 4 and 2.","signatures":["Section4","Nope","[Section2]"]}""");
        var pick = await new LlmScopeSelector(new Gateway(chat)).SelectAsync(Scope(5), "do it", "http://x/", "X");
        Assert.Equal(new[] { "Section2", "Section4" }, pick.Namespaces);
        Assert.Equal("Sections 4 and 2.", pick.Reasoning);
        Assert.Equal(15, pick.TokensUsed);
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public async Task An_empty_pick_is_kept_with_its_reason()
    {
        var chat = new ScriptedChat("""{"reasoning":"Nothing sends invoices.","signatures":[]}""");
        var pick = await new LlmScopeSelector(new Gateway(chat)).SelectAsync(Scope(5), "send an invoice", null, null);
        Assert.Empty(pick.Namespaces);
        Assert.Equal("Nothing sends invoices.", pick.Reasoning);
    }

    [Fact]
    public async Task Unreadable_output_is_an_error_not_an_empty_pick()
    {
        var chat = new ScriptedChat("not json");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LlmScopeSelector(new Gateway(chat)).SelectAsync(Scope(5), "x", null, null));
    }

    [Fact]
    public void The_outline_has_names_first_sentences_and_namespaces_only()
    {
        var outline = LlmScopeSelector.BuildOutline(Scope(4), LlmScopeSelector.OutlineBudgetChars);
        Assert.Contains("workspace Shop: The shop.", outline);
        Assert.Contains("signature Section1 [Section1]: Section 1.", outline);
        Assert.Contains("does Do0: Does thing 0 in section 1.", outline);
        Assert.DoesNotContain("second sentence", outline);
        Assert.DoesNotContain("page.click", outline);   // never bodies
    }

    [Fact]
    public void Past_the_budget_function_lines_go_and_every_signature_stays()
    {
        var scope = Scope(30, functionsEach: 40);
        var full = LlmScopeSelector.BuildOutline(scope, int.MaxValue);
        var cut = LlmScopeSelector.BuildOutline(scope, full.Length - 1);
        Assert.True(cut.Length < full.Length);
        Assert.DoesNotContain("Do0", cut);
        for (var i = 1; i <= 30; i++) Assert.Contains($"[Section{i}]", cut);
    }
}
