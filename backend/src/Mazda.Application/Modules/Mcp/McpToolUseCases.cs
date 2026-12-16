using System.Text;
using System.Text.Json;
using FluentValidation;
using MediatR;
using Mazda.Application.Common.Usage;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.Cdp;
using Mazda.Application.Modules.Generations;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Generations;
using Mazda.Domain.Modules.Mcp;
using Mazda.Application.Modules.Workspaces;

namespace Mazda.Application.Modules.Mcp;

// ── DTOs ──────────────────────────────────────────────────────────

/// <summary>
/// A tool runs a signature or a workspace: exactly one of the two ids is set.
/// <see cref="TargetName"/> is that signature's or workspace's name.
/// </summary>
public record McpToolDto(
    Guid Id,
    Guid? SignatureId,
    Guid? WorkspaceId,
    string TargetName,
    string Name,
    string DisplayName,
    string Description,
    string DefaultPrompt,
    bool Enabled,
    DateTime CreatedAt,
    DateTime UpdatedAt);

internal static class McpToolMapper
{
    public static McpToolDto ToDto(this McpTool t, string targetName) => new(
        t.Id, t.SignatureId, t.WorkspaceId, targetName,
        t.Name, t.DisplayName, t.Description,
        t.DefaultPrompt,
        t.Enabled, t.CreatedAt, t.UpdatedAt);

    // Tool names must be MCP-shape: lowercase, alphanumerics + underscores.
    // We sanitize on the way in so the user can type freely in the UI and the
    // server still produces a spec-compliant name.
    public static string SanitizeName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else if (ch is ' ' or '-' or '_' or '.') sb.Append('_');
            // drop everything else
        }
        var result = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(result) ? "tool" : result;
    }
}

/// <summary>Looks up what a tool runs: a signature or a workspace of the owner.</summary>
public sealed class McpTargets(ISignatureRepository signatures, IWorkspaceRepository workspaces)
{
    public static bool ExactlyOne(Guid? signatureId, Guid? workspaceId)
        => (signatureId is { } s && s != Guid.Empty) ^ (workspaceId is { } w && w != Guid.Empty);

    /// <summary>The target's name, or null when it does not exist (or is not the owner's).</summary>
    public async Task<string?> NameAsync(Guid? signatureId, Guid? workspaceId, Guid ownerId, CancellationToken ct)
    {
        if (signatureId is { } sid && sid != Guid.Empty)
            return (await signatures.FindByIdAsync(sid, ownerId, ct))?.Name;
        if (workspaceId is { } wid && wid != Guid.Empty)
            return (await workspaces.FindByIdAsync(wid, ownerId, ct))?.Name;
        return null;
    }
}

// ── List ──────────────────────────────────────────────────────────

public record ListMcpToolsQuery() : IRequest<Result<IReadOnlyList<McpToolDto>>>;

public class ListMcpToolsHandler(
    IMcpToolRepository tools,
    ISignatureRepository signatures,
    IWorkspaceRepository workspaces,
    ICurrentUser me) : IRequestHandler<ListMcpToolsQuery, Result<IReadOnlyList<McpToolDto>>>
{
    public async Task<Result<IReadOnlyList<McpToolDto>>> Handle(ListMcpToolsQuery _, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<IReadOnlyList<McpToolDto>>(Error.Validation("Not authenticated."));
        var list = await tools.ListAsync(me.UserId.Value, ct);
        // Resolve each tool's signature name so the UI can display it without
        // a per-tool round-trip. Repositories are small enough that listing
        // once and indexing is fine here.
        var sigs = await signatures.ListAsync(me.UserId.Value, ct);
        var byId = sigs.ToDictionary(s => s.Id, s => s.Name);
        foreach (var w in await workspaces.ListAsync(me.UserId.Value, ct)) byId[w.Id] = w.Name;
        var dtos = list.Select(t => t.ToDto(byId.GetValueOrDefault(t.SignatureId ?? t.WorkspaceId ?? Guid.Empty, "(deleted)"))).ToList();
        return Result.Success<IReadOnlyList<McpToolDto>>(dtos);
    }
}

// ── Get ───────────────────────────────────────────────────────────

public record GetMcpToolQuery(Guid Id) : IRequest<Result<McpToolDto>>;

public class GetMcpToolHandler(
    IMcpToolRepository tools,
    McpTargets targets,
    ICurrentUser me) : IRequestHandler<GetMcpToolQuery, Result<McpToolDto>>
{
    public async Task<Result<McpToolDto>> Handle(GetMcpToolQuery q, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<McpToolDto>(Error.Validation("Not authenticated."));
        var t = await tools.FindByIdAsync(q.Id, me.UserId.Value, ct);
        if (t is null) return Result.Failure<McpToolDto>(Error.NotFound("Tool"));
        return Result.Success(t.ToDto(await targets.NameAsync(t.SignatureId, t.WorkspaceId, me.UserId.Value, ct) ?? "(deleted)"));
    }
}

// ── Create ────────────────────────────────────────────────────────

public record CreateMcpToolCommand(
    Guid? SignatureId,
    string Name,
    string DisplayName,
    string? Description,
    string? DefaultPrompt,
    bool Enabled,
    Guid? WorkspaceId = null) : IRequest<Result<McpToolDto>>;

public class CreateMcpToolValidator : AbstractValidator<CreateMcpToolCommand>
{
    public CreateMcpToolValidator()
    {
        RuleFor(x => x).Must(x => McpTargets.ExactlyOne(x.SignatureId, x.WorkspaceId))
            .WithMessage("Pick either a signature or a workspace for the tool to run.");
        RuleFor(x => x.Name).NotEmpty().MaximumLength(80);
        RuleFor(x => x.DisplayName).MaximumLength(120);
        RuleFor(x => x.Description).MaximumLength(10_000).When(x => x.Description is not null);
        RuleFor(x => x.DefaultPrompt).MaximumLength(50_000).When(x => x.DefaultPrompt is not null);
    }
}

public class CreateMcpToolHandler(
    IMcpToolRepository tools,
    McpTargets targets,
    ICurrentUser me,
    IUnitOfWork uow) : IRequestHandler<CreateMcpToolCommand, Result<McpToolDto>>
{
    public async Task<Result<McpToolDto>> Handle(CreateMcpToolCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<McpToolDto>(Error.Validation("Not authenticated."));
        var targetName = await targets.NameAsync(cmd.SignatureId, cmd.WorkspaceId, me.UserId.Value, ct);
        if (targetName is null) return Result.Failure<McpToolDto>(Error.NotFound(cmd.WorkspaceId is null ? "Signature" : "Workspace"));

        var canonical = McpToolMapper.SanitizeName(cmd.Name);
        var existing = await tools.FindByNameAsync(canonical, me.UserId.Value, ct);
        if (existing is not null) return Result.Failure<McpToolDto>(Error.Validation($"Tool name '{canonical}' is already taken."));

        var tool = McpTool.Create(
            me.UserId.Value, cmd.SignatureId, cmd.WorkspaceId, canonical,
            string.IsNullOrWhiteSpace(cmd.DisplayName) ? canonical : cmd.DisplayName,
            cmd.Description, cmd.DefaultPrompt, cmd.Enabled);
        await tools.AddAsync(tool, ct);
        await uow.SaveChangesAsync(ct);
        return Result.Success(tool.ToDto(targetName));
    }
}

// ── Update ────────────────────────────────────────────────────────

public record UpdateMcpToolCommand(
    Guid Id,
    Guid? SignatureId,
    string Name,
    string DisplayName,
    string? Description,
    string? DefaultPrompt,
    bool Enabled,
    Guid? WorkspaceId = null) : IRequest<Result<McpToolDto>>;

public class UpdateMcpToolValidator : AbstractValidator<UpdateMcpToolCommand>
{
    public UpdateMcpToolValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x).Must(x => McpTargets.ExactlyOne(x.SignatureId, x.WorkspaceId))
            .WithMessage("Pick either a signature or a workspace for the tool to run.");
        RuleFor(x => x.Name).NotEmpty().MaximumLength(80);
        RuleFor(x => x.DisplayName).MaximumLength(120);
        RuleFor(x => x.Description).MaximumLength(10_000).When(x => x.Description is not null);
        RuleFor(x => x.DefaultPrompt).MaximumLength(50_000).When(x => x.DefaultPrompt is not null);
    }
}

public class UpdateMcpToolHandler(
    IMcpToolRepository tools,
    McpTargets targets,
    ICurrentUser me,
    IUnitOfWork uow) : IRequestHandler<UpdateMcpToolCommand, Result<McpToolDto>>
{
    public async Task<Result<McpToolDto>> Handle(UpdateMcpToolCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<McpToolDto>(Error.Validation("Not authenticated."));
        var tool = await tools.FindByIdAsync(cmd.Id, me.UserId.Value, ct);
        if (tool is null) return Result.Failure<McpToolDto>(Error.NotFound("Tool"));
        var targetName = await targets.NameAsync(cmd.SignatureId, cmd.WorkspaceId, me.UserId.Value, ct);
        if (targetName is null) return Result.Failure<McpToolDto>(Error.NotFound(cmd.WorkspaceId is null ? "Signature" : "Workspace"));

        var canonical = McpToolMapper.SanitizeName(cmd.Name);
        if (canonical != tool.Name)
        {
            var clash = await tools.FindByNameAsync(canonical, me.UserId.Value, ct);
            if (clash is not null && clash.Id != tool.Id)
                return Result.Failure<McpToolDto>(Error.Validation($"Tool name '{canonical}' is already taken."));
        }

        tool.Rename(canonical, string.IsNullOrWhiteSpace(cmd.DisplayName) ? canonical : cmd.DisplayName);
        tool.Retarget(cmd.SignatureId, cmd.WorkspaceId);
        tool.SetDescription(cmd.Description);
        tool.SetDefaultPrompt(cmd.DefaultPrompt);
        tool.SetEnabled(cmd.Enabled);
        await uow.SaveChangesAsync(ct);
        return Result.Success(tool.ToDto(targetName));
    }
}

// ── Delete ────────────────────────────────────────────────────────

public record DeleteMcpToolCommand(Guid Id) : IRequest<Result>;

public class DeleteMcpToolHandler(
    IMcpToolRepository tools,
    ICurrentUser me,
    IUnitOfWork uow) : IRequestHandler<DeleteMcpToolCommand, Result>
{
    public async Task<Result> Handle(DeleteMcpToolCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure(Error.Validation("Not authenticated."));
        var tool = await tools.FindByIdAsync(cmd.Id, me.UserId.Value, ct);
        if (tool is null) return Result.Failure(Error.NotFound("Tool"));
        await tools.RemoveAsync(tool, ct);
        await uow.SaveChangesAsync(ct);
        return Result.Success();
    }
}

// ── Invoke (the big one) ──────────────────────────────────────────
// Under the function-catalogue architecture this runs the whole pipeline
// (gather → plan → execute) synchronously on behalf of an MCP tool call.
// MCP is a request/response protocol — the caller stays blocked until the
// plan finishes executing, so we bypass the fire-and-forget ExecuteRun
// path and call the runtime services directly.
//
// The Generation row is attributed to the MCP tool so the Runs page can
// surface which agent invoked which plan.

public record McpInvocationResult(
    Guid GenerationId,
    bool IsError,
    string Status,         // "Passed" / "FailedTest" / "Errored" / "Failed" / "Declined" (no plan: nothing was done)
    int? ExitCode,
    string Summary,        // 1-2 line human summary
    string FullLog)        // Full envelope + optional error stack — the transport surfaces this to the agent.
{
    /// <summary>
    /// For failed runs: the same text <c>get_run_failure</c> returns (failing
    /// step, page URL, failed requests, console, accessibility tree), so the
    /// agent doesn't need a second call for the common case.
    /// </summary>
    public string? FailureReport { get; init; }
}

// One prompt, one planner call. The transport still accepts the legacy
// setup_prompt / test_prompt argument pair and joins them before getting
// here — see McpServer.CallTool — so old clients keep working without the
// domain carrying a split that stopped meaning anything.
public record InvokeMcpToolCommand(
    Guid ToolId,
    string? Prompt) : IRequest<Result<McpInvocationResult>>;

public class InvokeMcpToolHandler(
    IMcpToolRepository tools,
    IGenerationRepository generations,
    RunScopeLoader scopes,
    IScopeSelector selector,
    ICdpClient cdp,
    IStateGatherer gatherer,
    IPlanGenerator planner,
    IPlanInterpreter interpreter,
    IUserSettingsRepository userSettings,
    ICurrentUser me,
    IUnitOfWork uow) : IRequestHandler<InvokeMcpToolCommand, Result<McpInvocationResult>>
{
    public async Task<Result<McpInvocationResult>> Handle(InvokeMcpToolCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<McpInvocationResult>(Error.Validation("Not authenticated."));
        var owner = me.UserId.Value;

        var tool = await tools.FindByIdAsync(cmd.ToolId, owner, ct);
        if (tool is null) return Result.Failure<McpInvocationResult>(Error.NotFound("Tool"));
        if (!tool.Enabled) return Result.Failure<McpInvocationResult>(Error.Validation("Tool is disabled."));

        RunScope? scope = tool.WorkspaceId is { } wsId
            ? await scopes.ForWorkspaceAsync(wsId, owner, ct)
            : await scopes.ForSignatureAsync(tool.SignatureId!.Value, owner, ct);
        if (scope is null)
            return Result.Failure<McpInvocationResult>(Error.NotFound(tool.WorkspaceId is null ? "Signature" : "Workspace"));
        if (!scope.HasActions)
            return Result.Failure<McpInvocationResult>(Error.Validation(tool.WorkspaceId is null
                ? "Signature has no function catalogue. Generate one first."
                : "No signature in this workspace has action functions yet."));

        // Caller's prompt wins; the tool's default is the fallback.
        var prompt = !string.IsNullOrWhiteSpace(cmd.Prompt)
            ? cmd.Prompt!.Trim()
            : tool.DefaultPrompt;
        if (string.IsNullOrWhiteSpace(prompt))
            return Result.Failure<McpInvocationResult>(Error.Validation(
                "Provide `prompt` — this tool has no default configured."));

        // Materialise the Generation row up front so the run is visible on
        // the Runs page even if the pipeline fails mid-way.
        var gen = tool.WorkspaceId is { } ws
            ? Generation.CreateForWorkspace(owner, ws, prompt)
            : Generation.Create(owner, tool.SignatureId!.Value, prompt);
        LlmUsageContext.SetSubject(LlmUsageKinds.Mcp, gen.Id, $"MCP {tool.Name}: " + (prompt.Length > 100 ? prompt[..100] + "…" : prompt));
        gen.AttributeToMcp(tool.Id);
        gen.MarkGenerating();
        await generations.AddAsync(gen, ct);
        await uow.SaveChangesAsync(ct);

        try
        {
            var target = await CdpTargetResolver.ResolveAsync(userSettings, owner, ct);
            var tokens = 0;

            // 0 — Workspace: pick the sections the request needs.
            if (scope.Kind == RunScopeKind.Workspace)
            {
                var page = await WorkspaceRunSteps.CurrentPageAsync(cdp, target, ct);
                var pick = await selector.SelectAsync(scope, prompt, page?.Url, page?.Title, ct);
                tokens += pick.TokensUsed;
                scope = scope.NarrowForPlanning(pick.Namespaces);
                gen.RecordScope(scope.ToStoredJson(pick.Reasoning));
                if (pick.Namespaces.Count == 0)
                {
                    var why = string.IsNullOrWhiteSpace(pick.Reasoning)
                        ? "Nothing in this workspace can do this request." : pick.Reasoning!;
                    gen.RecordPlan(GenerationMapper.SerializePlan(new Plan(pick.Reasoning, Array.Empty<PlanStep>())));
                    gen.MarkDeclined(why, tokens);
                    await uow.SaveChangesAsync(ct);
                    return Result.Success(new McpInvocationResult(gen.Id, true, "Declined", null, why, why));
                }
                await uow.SaveChangesAsync(ct);
            }

            // 1 — Gather state.
            var state = await gatherer.GatherAsync(scope, target, ct);
            gen.RecordGatheredState(GenerationMapper.SerializeGatheredState(state));
            await uow.SaveChangesAsync(ct);

            // 2 — Ask the planner.
            var planResult = await planner.GeneratePlanAsync(scope, state, prompt, ct);
            tokens += planResult.TokensUsed;
            gen.RecordPlan(GenerationMapper.SerializePlan(planResult.Plan));
            if (planResult.Plan.NothingToDo is { } nothing)
            {
                gen.MarkDeclined(nothing, tokens);
                await uow.SaveChangesAsync(ct);
                return Result.Success(new McpInvocationResult(gen.Id, true, "Declined", null, nothing, nothing));
            }
            gen.MarkReady(tokens);
            await uow.SaveChangesAsync(ct);

            // 3 — Execute. Synchronous by design (MCP is request/response).
            gen.MarkExecutionStarted();
            await uow.SaveChangesAsync(ct);
            var envelope = await interpreter.ExecuteAsync(gen.Id, scope, planResult.Plan, state, target, ct);

            var envelopeJson = GenerationMapper.SerializeEnvelope(envelope);
            gen.RecordExecutionEnvelope(envelopeJson);
            gen.RecordForensics(envelope.ForensicsJson);
            var terminal = envelope.Outcome switch
            {
                RunOutcome.Ok => ExecutionStatus.Passed,
                _ => ExecutionStatus.FailedTest,
            };
            gen.MarkExecutionFinished(terminal, terminal == ExecutionStatus.Passed ? 0 : 1, envelope.RunLog);
            await uow.SaveChangesAsync(ct);

            var isError = terminal != ExecutionStatus.Passed;
            var summary = terminal == ExecutionStatus.Passed
                ? $"Plan succeeded: {envelope.StepsExecuted}/{envelope.StepsTotal} steps."
                : $"Plan failed after {envelope.StepsExecuted}/{envelope.StepsTotal} steps.";
            // FullLog carries the envelope JSON so the MCP client surface
            // (which just prints it back to the agent) has the structured
            // per-step data available. Not human-friendly, but it IS the
            // audit record.
            return Result.Success(new McpInvocationResult(
                gen.Id, isError, terminal.ToString(),
                terminal == ExecutionStatus.Passed ? 0 : 1,
                summary, envelopeJson)
            {
                FailureReport = isError
                    ? ForensicsFormatter.Report(envelope.ForensicsJson, envelopeJson, envelope.RunLog)
                    : null,
            });
        }
        catch (HarnessException ex)
        {
            gen.MarkFailed($"Runner harness failed: {ex.Message}");
            await uow.SaveChangesAsync(ct);
            return Result.Success(new McpInvocationResult(
                gen.Id, true, "Errored", -1,
                $"Runner harness failed: {ex.Message}", ex.ToString()));
        }
        catch (Exception ex)
        {
            gen.MarkFailed($"MCP invocation failed: {ex.Message}");
            await uow.SaveChangesAsync(ct);
            return Result.Success(new McpInvocationResult(
                gen.Id, true, "Failed", null,
                $"Pipeline failed: {ex.Message}", ex.ToString()));
        }
    }
}

// ── Helper for the MCP transport layer ────────────────────────────
// The transport (HTTP endpoint) needs both the enabled tools AND their
// backing signatures so it can build rich tool descriptions (including the
// list of element selectors the LLM can reference in its prompts). One
// dedicated query keeps the transport thin.

public record ListMcpToolDescriptorsQuery() : IRequest<Result<IReadOnlyList<McpToolDescriptor>>>;

public record McpToolDescriptor(
    Guid Id,
    string Name,
    string DisplayName,
    string Description,
    string DefaultPrompt,
    /// The name of the signature or workspace the tool runs.
    string TargetName,
    /// The ACTION functions the tool can use, serialised for the tool
    /// description. For a workspace, the workspace tree with each section's
    /// actions. This is the vocabulary the planner actually understands —
    /// see the handler.
    string CatalogueJson,
    /// True when there is no action yet: the tool is listed but any call will
    /// fail, and the description says so rather than letting an agent
    /// discover it the hard way.
    bool CatalogueEmpty,
    /// True when the tool runs a workspace (several sections) rather than one component.
    bool IsWorkspace = false);

public class ListMcpToolDescriptorsHandler(
    IMcpToolRepository tools,
    ISignatureRepository signatures,
    RunScopeLoader scopes,
    ICurrentUser me) : IRequestHandler<ListMcpToolDescriptorsQuery, Result<IReadOnlyList<McpToolDescriptor>>>
{
    public async Task<Result<IReadOnlyList<McpToolDescriptor>>> Handle(ListMcpToolDescriptorsQuery _, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<IReadOnlyList<McpToolDescriptor>>(Error.Validation("Not authenticated."));
        var enabled = await tools.ListEnabledAsync(me.UserId.Value, ct);
        var sigs = await signatures.ListAsync(me.UserId.Value, ct);
        var byId = sigs.ToDictionary(s => s.Id);

        var descriptors = new List<McpToolDescriptor>(enabled.Count);
        foreach (var t in enabled)
        {
            if (t.WorkspaceId is { } wsId)
            {
                var scope = await scopes.ForWorkspaceAsync(wsId, me.UserId.Value, ct);
                if (scope is null) continue;
                descriptors.Add(new McpToolDescriptor(
                    t.Id, t.Name, t.DisplayName, t.Description, t.DefaultPrompt,
                    scope.Name, WorkspaceCatalogueJson(scope), !scope.HasActions, IsWorkspace: true));
                continue;
            }
            if (t.SignatureId is not { } sigId || !byId.TryGetValue(sigId, out var sig)) continue;

            // Advertise the ACTION CATALOGUE, not the element list.
            //
            // This used to ship selectors and user flows and tell the calling
            // agent to reference them when writing its prompt. That was the
            // vocabulary of the old architecture, where the runtime LLM wrote
            // Playwright. It no longer is: IPlanGenerator never sees a
            // selector — it picks action functions by name and fills their
            // arguments. An agent told to think in selectors writes prompts
            // the planner has nothing to map onto.
            //
            // State functions are excluded for the same reason they are hidden
            // from the planner: they run automatically during gather, and
            // showing them invites an agent to ask for reads the plan format
            // cannot express.
            var actions = sig.Functions
                .Where(f => f.Kind == FunctionKind.Action)
                .OrderBy(f => f.Order)
                .ToList();

            var ctx = JsonSerializer.Serialize(new
            {
                component = sig.Name,
                componentType = sig.Type,
                whatItIs = string.IsNullOrWhiteSpace(sig.HumanDescription) ? null : sig.HumanDescription,
                availableActions = actions.Select(f => new
                {
                    name = f.Name,
                    description = f.Description,
                    parameters = McpJson.TryParseJson(f.ParametersJsonSchema),
                    preconditions = string.IsNullOrWhiteSpace(f.Preconditions) ? null : f.Preconditions,
                }),
            }, new JsonSerializerOptions { WriteIndented = false });

            descriptors.Add(new McpToolDescriptor(
                t.Id, t.Name, t.DisplayName, t.Description,
                t.DefaultPrompt, sig.Name, ctx, actions.Count == 0));
        }
        return Result.Success<IReadOnlyList<McpToolDescriptor>>(descriptors);
    }

    /// <summary>
    /// A workspace as the calling agent sees it: each section with its
    /// description and what its components can do (action names and
    /// descriptions, parameter names only, to keep the tool description short).
    /// </summary>
    internal static string WorkspaceCatalogueJson(RunScope scope)
    {
        object Sig(ScopedSignature s) => new
        {
            component = s.Signature.Name,
            whatItIs = string.IsNullOrWhiteSpace(s.Signature.HumanDescription) ? null : s.Signature.HumanDescription,
            actions = s.Signature.Functions.Where(f => f.Kind == FunctionKind.Action).OrderBy(f => f.Order)
                .Select(f => new { name = f.Name, description = f.Description, takes = ParamNames(f.ParametersJsonSchema) }),
        };
        object Ws(ScopeWorkspace w) => new
        {
            section = w.Name,
            whatItIs = string.IsNullOrWhiteSpace(w.Description) ? null : w.Description,
            components = scope.Signatures.Where(s => s.WorkspaceId == w.Id).Select(Sig),
            sections = scope.Workspaces.Where(c => c.ParentId == w.Id).Select(Ws),
        };
        var top = scope.Workspaces.First(w => w.Id == scope.TargetId);
        return JsonSerializer.Serialize(Ws(top), new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });
    }

    private static IReadOnlyList<string> ParamNames(string schema)
    {
        if (McpJson.TryParseJson(schema) is not { } el || el.ValueKind != JsonValueKind.Object
            || !el.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
            return Array.Empty<string>();
        return props.EnumerateObject().Select(p => p.Name).ToList();
    }
}

internal static class McpJson
{
    /// <summary>
    /// Inline a stored JSON string into an anonymous object so it serialises
    /// as structure rather than an escaped blob. Null on unparseable input —
    /// a missing key reads better to an LLM than an error string.
    /// </summary>
    public static JsonElement? TryParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }
}
