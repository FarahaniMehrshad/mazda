using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common.Tracing;
using Mazda.Application.Modules.Generations;
using Mazda.Application.Modules.Workspaces;
using Mazda.Domain.Modules.Generations;
using Mazda.Domain.Modules.Identity;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Workspaces;
using Mazda.Infrastructure.Llm;
using Mazda.Infrastructure.Runner;
using Xunit;
using Fake = Mazda.Tests.ValidationTests.Fake;
using ScriptedChat = Mazda.Tests.PlannerTests.ScriptedChat;

namespace Mazda.Tests;

/// <summary>Workspaces: the tree, the scope a workspace run uses, and how a run goes through it.</summary>
public class WorkspaceTests
{
    private static readonly Guid Owner = Guid.NewGuid();

    // Shop ─┬─ Nav (sig)
    //       ├─ Sales ─┬─ Customers (sig, "Table" component too)
    //       │         └─ Orders (sig)
    //       └─ Catalog ── Products (sig, "Table" component too)
    private sealed class Tree
    {
        public readonly Workspace Shop = Workspace.Create(Owner, "Shop", "A small shop back office.", null);
        public readonly Workspace Sales, Catalog;
        public readonly Signature Nav, Customers, Orders, Products, CustomersTable, ProductsTable, Toast;

        public Tree()
        {
            Sales = Workspace.Create(Owner, "Sales", "Customers and their orders.", Shop.Id);
            Catalog = Workspace.Create(Owner, "Catalog", "What the shop sells.", Shop.Id);
            Nav = Sig("Nav", Shop, "OpenSection");
            Customers = Sig("Customers", Sales, "AddCustomer", "GetCustomers");
            // A toast component outside the workspace, embedded by Orders.
            Toast = Sig("Toast", null, "Dismiss");
            Orders = Sig("Orders", Sales, new[] { Toast }, "AddOrder");
            Products = Sig("Products", Catalog, "AddProduct");
            CustomersTable = Sig("Table", Sales, "SortBy");
            ProductsTable = Sig("Table", Catalog, "SortBy");
        }

        public IReadOnlyList<Workspace> All => new[] { Shop, Sales, Catalog };
        public IReadOnlyList<Signature> InTree => new[] { Nav, Customers, Orders, Products, CustomersTable, ProductsTable };
        public RunScope Scope() => WorkspaceScopeResolver.Build(
            WorkspaceTree.Subtree(All, Shop.Id), InTree,
            new Dictionary<Guid, IReadOnlyList<Signature>> { [Orders.Id] = new[] { Toast } });
    }

    internal static Signature Sig(string name, Workspace? ws, params string[] functions)
        => Sig(name, ws, Array.Empty<Signature>(), functions);

    /// <summary>Dependencies go in first: adding one clears the catalogue (it changes the effective signature).</summary>
    internal static Signature Sig(string name, Workspace? ws, Signature[] dependsOn, params string[] functions)
    {
        var s = Signature.Create(Owner, name, null, null, $"The {name} component. More text here.");
        if (ws is not null) s.MoveToWorkspace(ws.Id);
        foreach (var d in dependsOn) s.AddDependency(d.Id);
        for (var i = 0; i < functions.Length; i++)
        {
            var kind = functions[i].StartsWith("Get") ? FunctionKind.State : FunctionKind.Action;
            s.AddFunction(SignatureFunction.Create(functions[i], kind, $"{functions[i]} on {name}. Second sentence.",
                """{"type":"object","properties":{"index":{"type":"integer"}}}""",
                kind == FunctionKind.State ? "{}" : """{"type":"null"}""",
                kind == FunctionKind.State ? "return 1;" : "await page.click('x');", i));
        }
        return s;
    }

    // ── The tree ─────────────────────────────────────────────────────

    [Fact]
    public void A_workspace_cannot_move_into_itself_or_its_own_workspaces()
    {
        var t = new Tree();
        Assert.NotNull(WorkspaceTree.CheckMove(t.All, t.Shop, t.Shop.Id));
        Assert.NotNull(WorkspaceTree.CheckMove(t.All, t.Shop, t.Sales.Id));
        Assert.NotNull(WorkspaceTree.CheckMove(t.All, t.Sales, Guid.NewGuid()));   // no such workspace
        Assert.Null(WorkspaceTree.CheckMove(t.All, t.Catalog, t.Sales.Id));
        Assert.Null(WorkspaceTree.CheckMove(t.All, t.Sales, null));                // to the top
        Assert.Throws<InvalidOperationException>(() => t.Sales.MoveTo(t.Sales.Id));
    }

    [Fact]
    public void Nesting_stops_at_the_maximum_depth()
    {
        var chain = new List<Workspace> { Workspace.Create(Owner, "L1", null, null) };
        for (var i = 2; i <= Workspace.MaxDepth; i++)
            chain.Add(Workspace.Create(Owner, $"L{i}", null, chain[^1].Id));
        var loose = Workspace.Create(Owner, "Loose", null, null);
        var all = chain.Append(loose).ToList();

        Assert.Equal(Workspace.MaxDepth, WorkspaceTree.Depth(all, chain[^1].Id));
        Assert.NotNull(WorkspaceTree.CheckMove(all, loose, chain[^1].Id));
        Assert.Null(WorkspaceTree.CheckMove(all, loose, chain[^2].Id));
    }

    [Fact]
    public void Subtree_lists_parents_before_children_and_ignores_other_branches()
    {
        var t = new Tree();
        var other = Workspace.Create(Owner, "Other", null, null);
        var sub = WorkspaceTree.Subtree(t.All.Append(other).ToList(), t.Shop.Id);
        Assert.Equal(new[] { "Shop", "Catalog", "Sales" }, sub.Select(w => w.Name));
        Assert.Equal(new[] { "Sales" }, WorkspaceTree.Subtree(t.All, t.Sales.Id).Select(w => w.Name));
    }

    // ── The scope of a workspace run ─────────────────────────────────

    [Fact]
    public void Every_signature_gets_a_unique_namespace_and_same_names_are_told_apart_by_workspace()
    {
        var scope = new Tree().Scope();
        var names = scope.Signatures.Select(s => s.Namespace).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.Contains("Nav", names);
        Assert.Contains("Sales_Table", names);
        Assert.Contains("Catalog_Table", names);
        Assert.Contains("Toast", names);
        Assert.Contains("Sales_Table.SortBy", scope.Functions.Select(f => f.QualifiedName));
        Assert.Contains("Catalog_Table.SortBy", scope.Functions.Select(f => f.QualifiedName));
        Assert.All(scope.Functions, f => Assert.Contains('.', f.QualifiedName));
    }

    [Fact]
    public void Signatures_come_in_tree_order_and_dependencies_last()
    {
        var scope = new Tree().Scope();
        Assert.Equal(new[] { "Nav", "Products", "Catalog_Table", "Customers", "Orders", "Sales_Table", "Toast" },
            scope.Signatures.Select(s => s.Namespace));
        var toast = scope.Signatures.Single(s => s.Namespace == "Toast");
        Assert.Null(toast.WorkspaceId);                       // it lives outside the workspace
        Assert.Single(toast.UsedBy);
    }

    [Fact]
    public void Signatures_without_functions_are_left_out_and_a_shared_dependency_appears_once()
    {
        var t = new Tree();
        var empty = Sig("Empty", t.Sales);
        var customers = Sig("Customers", t.Sales, new[] { t.Toast }, "AddCustomer");
        var inTree = t.InTree.Where(s => s != t.Customers).Append(customers).Append(empty).ToList();
        var scope = WorkspaceScopeResolver.Build(
            WorkspaceTree.Subtree(t.All, t.Shop.Id), inTree,
            new Dictionary<Guid, IReadOnlyList<Signature>>
            {
                [t.Orders.Id] = new[] { t.Toast },
                [customers.Id] = new[] { t.Toast },
            });
        Assert.DoesNotContain(scope.Signatures, s => s.Signature.Name == "Empty");
        var toast = Assert.Single(scope.Signatures, s => s.Signature.Name == "Toast");
        Assert.Equal(2, toast.UsedBy.Count);
    }

    [Fact]
    public void Picking_only_sections_that_read_plans_with_the_whole_workspace()
    {
        var t = new Tree();
        var report = Sig("Report", t.Sales, "GetTotals");
        var scope = WorkspaceScopeResolver.Build(
            WorkspaceTree.Subtree(t.All, t.Shop.Id), t.InTree.Append(report).ToList(),
            new Dictionary<Guid, IReadOnlyList<Signature>> { [t.Orders.Id] = new[] { t.Toast } });

        var readOnly = scope.NarrowForPlanning(new[] { "Report" });
        Assert.True(readOnly.HasActions);
        Assert.Equal(scope.Signatures.Count, readOnly.Signatures.Count);

        var withActions = scope.NarrowForPlanning(new[] { "Report", "Orders" });
        Assert.Equal(new[] { "Orders", "Report", "Toast" }, withActions.Signatures.Select(s => s.Namespace).OrderBy(n => n));
    }

    [Fact]
    public void Narrowing_keeps_the_picked_signatures_and_what_they_embed()
    {
        var scope = new Tree().Scope().Narrow(new[] { "Orders" });
        Assert.Equal(new[] { "Orders", "Toast" }, scope.Signatures.Select(s => s.Namespace));
        Assert.Equal(3, scope.Workspaces.Count);              // the tree stays, so paths still read

        var none = new Tree().Scope().Narrow(new[] { "Customers" });
        Assert.DoesNotContain(none.Signatures, s => s.Namespace == "Toast");
    }

    [Fact]
    public void A_signature_run_keeps_the_names_plans_have_always_used()
    {
        var t = new Tree();
        var scope = RunScope.ForSignature(t.Orders, new[] { t.Toast });
        Assert.Equal(new[] { "AddOrder", "Toast.Dismiss" }, scope.Functions.Select(f => f.QualifiedName));
        Assert.Equal("Orders@0.1.0", scope.Label);
        Assert.Equal("Toast", RunScope.SanitizeNamespace("To ast"));
        Assert.Equal("My_Cart", RunScope.SanitizeNamespace("My-Cart"));
        Assert.Equal("dep", RunScope.SanitizeNamespace("  "));
    }

    [Fact]
    public void Paths_read_from_the_root_workspace_down()
    {
        var t = new Tree();
        var scope = t.Scope();
        Assert.Equal(new[] { "Shop", "Sales" }, scope.PathOf(t.Sales.Id));
        Assert.Empty(scope.PathOf(null));
    }

    [Fact]
    public async Task Execution_rebuilds_the_stored_scope_even_after_a_rename()
    {
        var t = new Tree();
        var narrowed = t.Scope().Narrow(new[] { "Orders" });
        var gen = Generation.CreateForWorkspace(Owner, t.Shop.Id, "add an order");
        gen.RecordScope(narrowed.ToStoredJson("Orders does it."));
        t.Orders.Rename("Order list");     // renamed between planning and running

        var sigs = Fake.Of<ISignatureRepository>((m, a) => m.Name switch
        {
            nameof(ISignatureRepository.FindManyByIdsAsync) => Task.FromResult<IReadOnlyList<Signature>>(
                new[] { t.Orders, t.Toast }.Where(s => ((IReadOnlyCollection<Guid>)a![0]!).Contains(s.Id)).ToList()),
            _ => throw new NotSupportedException(m.Name),
        });
        var none = Fake.Of<IEffectiveSignatureResolver>((m, a) => throw new NotSupportedException(m.Name));
        var ws = Fake.Of<IWorkspaceRepository>((m, a) => throw new NotSupportedException(m.Name));
        var loader = new RunScopeLoader(sigs, none, new WorkspaceScopeResolver(ws, sigs, none));

        var scope = await loader.ForGenerationAsync(gen);
        Assert.NotNull(scope);
        Assert.Equal(RunScopeKind.Workspace, scope!.Kind);
        Assert.Equal(new[] { "Orders.AddOrder", "Toast.Dismiss" }, scope.Functions.Select(f => f.QualifiedName));
        Assert.Equal("Orders does it.", RunScope.ParseStored(gen.ScopeJson)!.Reasoning);
    }

    [Fact]
    public async Task A_run_planned_with_a_signature_deleted_since_is_not_executed()
    {
        var t = new Tree();
        var gen = Generation.CreateForWorkspace(Owner, t.Shop.Id, "add an order");
        gen.RecordScope(t.Scope().Narrow(new[] { "Customers", "Orders" }).ToStoredJson("Both."));

        // Orders (and the Toast it embeds) were deleted after planning.
        var sigs = Fake.Of<ISignatureRepository>((m, a) => m.Name switch
        {
            nameof(ISignatureRepository.FindManyByIdsAsync) => Task.FromResult<IReadOnlyList<Signature>>(
                new[] { t.Customers }.Where(s => ((IReadOnlyCollection<Guid>)a![0]!).Contains(s.Id)).ToList()),
            _ => throw new NotSupportedException(m.Name),
        });
        var none = Fake.Of<IEffectiveSignatureResolver>((m, a) => throw new NotSupportedException(m.Name));
        var ws = Fake.Of<IWorkspaceRepository>((m, a) => throw new NotSupportedException(m.Name));
        var loader = new RunScopeLoader(sigs, none, new WorkspaceScopeResolver(ws, sigs, none));

        Assert.Null(await loader.ForGenerationAsync(gen));
    }

    // ── Planner and harness on a workspace scope ─────────────────────

    [Fact]
    public void The_planner_sees_the_workspace_tree_with_names_descriptions_and_functions()
    {
        var scope = new Tree().Scope().Narrow(new[] { "Nav", "Orders" });
        var payload = LlmPlanGenerator.BuildPayload(scope, new GatheredState("x", DateTime.UtcNow, "{}"));
        Assert.Contains("\"workspace\"", payload);
        Assert.Contains("A small shop back office.", payload);
        Assert.Contains("Customers and their orders.", payload);
        Assert.Contains("The Orders component.", payload);
        Assert.Contains("\"Orders.AddOrder\"", payload);
        Assert.Contains("AddOrder on Orders.", payload);
        Assert.Contains("\"Nav.OpenSection\"", payload);
        Assert.Contains("\"embeddedComponents\"", payload);    // Toast, used by Orders
        Assert.DoesNotContain("Products.AddProduct", payload);  // not picked
    }

    [Fact]
    public void A_signature_run_payload_keeps_its_old_shape()
    {
        var t = new Tree();
        var payload = LlmPlanGenerator.BuildPayload(RunScope.ForSignature(t.Orders, new[] { t.Toast }),
            new GatheredState("x", DateTime.UtcNow, "{}"));
        Assert.Contains("\"signature\"", payload);
        Assert.Contains("\"actions\"", payload);
        Assert.Contains("\"AddOrder\"", payload);
        Assert.Contains("\"Toast.Dismiss\"", payload);
        Assert.DoesNotContain("\"workspace\"", payload);
    }

    [Fact]
    public async Task A_workspace_plan_must_use_qualified_names()
    {
        var scope = new Tree().Scope().Narrow(new[] { "Orders" });
        var ok = await new LlmPlanGenerator(new Gateway(new ScriptedChat(
            """{"reasoning":"Add it.","steps":[{"id":"s1","call":"Orders.AddOrder","args":{}}]}""")))
            .GeneratePlanAsync(scope, new GatheredState("x", DateTime.UtcNow, "{}"), "add an order");
        Assert.Equal("Orders.AddOrder", Assert.Single(ok.Plan.Steps).Call);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new LlmPlanGenerator(new Gateway(new ScriptedChat(
            """{"reasoning":"Add it.","steps":[{"id":"s1","call":"AddOrder","args":{}}]}""")))
            .GeneratePlanAsync(scope, new GatheredState("x", DateTime.UtcNow, "{}"), "add an order"));
    }

    [Fact]
    public void The_execute_harness_dispatches_qualified_names_of_the_picked_signatures_only()
    {
        var scope = new Tree().Scope().Narrow(new[] { "Orders" });
        var plan = new Plan(null, new[] { new PlanStep("s1", "Orders.AddOrder", "{}") });
        var spec = FunctionHarnessBuilder.BuildExecuteHarness(scope, plan, new CdpTarget(9333, null));
        Assert.Contains("'Orders.AddOrder': __mz_action_Orders_AddOrder", spec);
        Assert.Contains("'Toast.Dismiss'", spec);
        Assert.DoesNotContain("Customers.AddCustomer", spec);
        Assert.DoesNotContain("Nav.OpenSection", spec);
    }

    // ── A workspace run, end to end with fakes ───────────────────────

    [Fact]
    public async Task A_workspace_run_picks_sections_then_gathers_and_plans_only_with_them()
    {
        var t = new Tree();
        RunScope? gathered = null, planned = null;
        var (handler, saved) = Handler(t,
            pick: new ScopeSelection(new[] { "Orders" }, "Only Orders adds orders.", 7),
            gather: s => gathered = s,
            plan: s =>
            {
                planned = s;
                return new PlanGenerationResult(new Plan("Add it.", new[] { new PlanStep("s1", "Orders.AddOrder", "{}") }), 20);
            });

        var result = await handler.Handle(new PlanRunCommand(null, "add an order", t.Shop.Id), CancellationToken.None);

        Assert.True(result.IsSuccess, result.IsSuccess ? "" : result.Error.Message);
        Assert.Equal(GenerationStatus.Ready, saved()!.Status);
        Assert.Equal(t.Shop.Id, result.Value.WorkspaceId);
        Assert.Null(result.Value.SignatureId);
        Assert.Equal(27, saved()!.TokensUsed);                // picker + planner
        Assert.Equal(new[] { "Orders", "Toast" }, gathered!.Signatures.Select(s => s.Namespace));
        Assert.Same(gathered, planned);
        Assert.Contains("Only Orders adds orders.", saved()!.ScopeJson);
    }

    [Fact]
    public async Task A_workspace_run_with_no_fitting_section_is_declined_before_touching_the_page()
    {
        var t = new Tree();
        var touched = false;
        var (handler, saved) = Handler(t,
            pick: new ScopeSelection(Array.Empty<string>(), "Nothing here manages invoices.", 5),
            gather: _ => touched = true,
            plan: _ => throw new InvalidOperationException("should not plan"));

        var result = await handler.Handle(new PlanRunCommand(null, "send an invoice", t.Shop.Id), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(touched);
        Assert.Equal(GenerationStatus.Declined, saved()!.Status);
        Assert.Contains("invoices", saved()!.FailureReason);
    }

    [Fact]
    public void A_run_targets_a_signature_or_a_workspace_never_both()
    {
        var v = new PlanRunValidator();
        Assert.True(v.Validate(new PlanRunCommand(Guid.NewGuid(), "x")).IsValid);
        Assert.True(v.Validate(new PlanRunCommand(null, "x", Guid.NewGuid())).IsValid);
        Assert.False(v.Validate(new PlanRunCommand(Guid.NewGuid(), "x", Guid.NewGuid())).IsValid);
        Assert.False(v.Validate(new PlanRunCommand(null, "x")).IsValid);
    }

    private static (PlanRunHandler Handler, Func<Generation?> Saved) Handler(
        Tree t, ScopeSelection pick, Action<RunScope> gather, Func<RunScope, PlanGenerationResult> plan)
    {
        Generation? saved = null;
        var sigs = Fake.Of<ISignatureRepository>((m, a) => m.Name switch
        {
            nameof(ISignatureRepository.ListByWorkspacesAsync) => Task.FromResult<IReadOnlyList<Signature>>(t.InTree),
            _ => throw new NotSupportedException(m.Name),
        });
        var workspaces = Fake.Of<IWorkspaceRepository>((m, a) => m.Name switch
        {
            nameof(IWorkspaceRepository.FindByIdAsync) => Task.FromResult<Workspace?>(t.All.FirstOrDefault(w => w.Id == (Guid)a![0]!)),
            nameof(IWorkspaceRepository.ListAsync) => Task.FromResult(t.All),
            _ => throw new NotSupportedException(m.Name),
        });
        var effective = Fake.Of<IEffectiveSignatureResolver>((m, a) =>
            Task.FromResult<IReadOnlyList<Signature>?>((Guid)a![0]! == t.Orders.Id ? new[] { t.Toast, t.Orders } : null));
        var handler = new PlanRunHandler(
            sigs,
            workspaces,
            Fake.Of<IGenerationRepository>((m, a) => { saved = (Generation)a![0]!; return Task.CompletedTask; }),
            new RunScopeLoader(sigs, effective, new WorkspaceScopeResolver(workspaces, sigs, effective)),
            Fake.Of<IStateGatherer>((m, a) => { gather((RunScope)a![0]!); return Task.FromResult(new GatheredState("x", DateTime.UtcNow, "{}")); }),
            Fake.Of<IPlanGenerator>((m, a) => Task.FromResult(plan((RunScope)a![0]!))),
            Fake.Of<IScopeSelector>((m, a) => Task.FromResult(pick)),
            Fake.Of<IUserSettingsRepository>((m, a) => Task.FromResult(UserSettings.CreateDefault(Owner))),
            Fake.Of<ICdpClient>((m, a) => Task.FromResult<IReadOnlyList<CdpTab>>(Array.Empty<CdpTab>())),
            Fake.Of<ITraceStore>((m, a) => Task.CompletedTask),
            Fake.Of<ICurrentUser>((m, a) => m.Name == "get_UserId" ? Owner : null),
            Fake.Of<IUnitOfWork>((m, a) => Task.FromResult(1)),
            new RunStops());
        return (handler, () => saved);
    }

    // ── Functions learning may reuse (WorkspaceNeighbours) ───────────

    [Fact]
    public void Learning_reuses_the_whole_app_tree_nearest_first()
    {
        var t = new Tree();
        // The signature that is learning sits one level below Sales.
        var handling = Workspace.Create(Owner, "Order handling", null, t.Sales.Id);
        var self = Sig("Order status", handling);
        var empty = Sig("Empty", t.Sales);
        var tree = WorkspaceTree.Subtree(t.All.Append(handling).ToList(), t.Shop.Id);
        var closures = new Dictionary<Guid, IReadOnlyList<Signature>> { [t.Orders.Id] = new[] { t.Toast } };

        var usable = WorkspaceNeighbours.Build(tree, self.Id, handling.Id, t.InTree.Append(self).Append(empty).ToList(), closures);

        // Sales (1 step), then Shop itself (2), then the cousin Catalog (3), then the shared Toast.
        Assert.Equal(new[] { "Customers", "Orders", "Sales_Table", "Nav", "Products", "Catalog_Table", "Toast" }, usable.Select(u => u.Namespace));
        Assert.Equal(new[] { 1, 1, 1, 2, 3, 3, int.MaxValue }, usable.Select(u => u.Distance));
        Assert.Equal("Shop › Sales", usable[0].Path);
        Assert.Same(t.Toast, Assert.Single(usable.Single(u => u.Namespace == "Orders").Dependencies));

        var catalogue = new UsableCatalogue(usable);
        Assert.Equal("Orders.AddOrder", catalogue.Find("AddOrder")!.QualifiedName);
        Assert.Null(catalogue.Find("SortBy"));   // two tables have it: the full name is needed
        Assert.Contains("Sales_Table.SortBy, Catalog_Table.SortBy", catalogue.NotFound("SortBy"));
    }

    [Fact]
    public void The_top_workspace_is_found_from_any_depth()
    {
        var t = new Tree();
        var deep = Workspace.Create(Owner, "Deep", null, t.Sales.Id);
        var all = t.All.Append(deep).ToList();
        Assert.Equal(t.Shop.Id, WorkspaceNeighbours.TopOf(all, deep.Id));
        Assert.Equal(t.Shop.Id, WorkspaceNeighbours.TopOf(all, t.Shop.Id));
    }

    internal sealed class Gateway(ILlmChat chat) : ILlmGateway
    {
        public Task<ILlmChat> ChatAsync(LlmTier tier, string purpose, CancellationToken ct = default) => Task.FromResult(chat);
    }
}
