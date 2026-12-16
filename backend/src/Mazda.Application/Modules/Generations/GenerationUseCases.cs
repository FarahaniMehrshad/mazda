using Mazda.Application.Common.Usage;
using Mazda.Application.Common.Tracing;
using System.Text.Json;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.Cdp;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.Generations;
using Mazda.Application.Modules.Workspaces;

namespace Mazda.Application.Modules.Generations;

/// <summary>
/// DTO the frontend renders on the Runs page. Every JSON blob is opaque —
/// the shape is documented in the Generation aggregate. The frontend
/// parses each blob into its own typed model.
/// </summary>
public record GenerationDto(
    Guid Id,
    Guid? SignatureId,
    string Prompt,
    string? GatheredStateJson,
    string? PlanJson,
    string? ExecutionEnvelopeJson,
    GenerationStatus Status,
    string? FailureReason,
    int TokensUsed,
    ExecutionStatus ExecutionStatus,
    int? ExitCode,
    string? ExecutionLog,
    DateTime? ExecutionStartedAt,
    DateTime? ExecutionEndedAt,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    bool HasForensics = false,
    Guid? WorkspaceId = null,
    string? ScopeJson = null);

internal static class GenerationMapper
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static GenerationDto ToDto(this Generation g) => new(
        g.Id, g.SignatureId, g.Prompt,
        g.GatheredStateJson, g.PlanJson, g.ExecutionEnvelopeJson,
        g.Status, g.FailureReason, g.TokensUsed,
        g.ExecutionStatus, g.ExitCode, g.ExecutionLog,
        g.ExecutionStartedAt, g.ExecutionEndedAt,
        g.CreatedAt, g.UpdatedAt,
        HasForensics: !string.IsNullOrEmpty(g.ForensicsJson),
        WorkspaceId: g.WorkspaceId,
        ScopeJson: g.ScopeJson);

    /// <summary>
    /// Wire form of a <see cref="GatheredState"/>. Uses <c>state</c> as the
    /// inline JSON element so the frontend sees the same nested shape as
    /// the harness produced (rather than a doubly-escaped JSON string).
    /// </summary>
    public static string SerializeGatheredState(GatheredState s) =>
        JsonSerializer.Serialize(new
        {
            signature = s.SignatureLabel,
            capturedAt = s.CapturedAt,
            state = JsonDocument.Parse(string.IsNullOrWhiteSpace(s.StateJson) ? "{}" : s.StateJson).RootElement,
        }, JsonOpts);

    public static string SerializePlan(Plan p) =>
        JsonSerializer.Serialize(new
        {
            reasoning = p.Reasoning,
            steps = p.Steps.Select(step => new
            {
                id = step.Id,
                call = step.Call,
                args = JsonDocument.Parse(string.IsNullOrWhiteSpace(step.ArgsJson) ? "{}" : step.ArgsJson).RootElement,
            }),
        }, JsonOpts);

    public static string SerializeEnvelope(ExecutionEnvelope e) =>
        JsonSerializer.Serialize(new
        {
            outcome = e.Outcome.ToString().ToLowerInvariant(),
            stepsTotal = e.StepsTotal,
            stepsExecuted = e.StepsExecuted,
            steps = e.Steps.Select(s => new
            {
                id = s.Id,
                call = s.Call,
                status = s.Status.ToString().ToLowerInvariant(),
                durationMs = s.DurationMs,
                error = s.Error is null ? null : new
                {
                    kind = s.Error.Kind.ToString(),
                    message = s.Error.Message,
                    stack = s.Error.Stack,
                    pageUrl = s.Error.PageUrl,
                    pageTitle = s.Error.PageTitle,
                },
            }),
            // Inline the state + plan blobs so a saved envelope is
            // self-contained — the Runs page can render a historical run
            // without a second round-trip.
            capturedState = JsonDocument.Parse(SerializeGatheredState(e.CapturedState)).RootElement,
            plan = JsonDocument.Parse(SerializePlan(e.Plan)).RootElement,
        }, JsonOpts);

    /// <summary>
    /// Round-trip a persisted plan JSON back into a <see cref="Plan"/> so
    /// the interpreter can execute it. We only need the shape the
    /// interpreter operates on; the persisted form is a superset (also
    /// carries the reasoning), which we preserve.
    /// </summary>
    public static Plan DeserializePlan(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? reasoning = root.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.String
            ? r.GetString() : null;
        var steps = new List<PlanStep>();
        if (root.TryGetProperty("steps", out var ss) && ss.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in ss.EnumerateArray())
            {
                var id = s.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() ?? "" : "";
                var call = s.TryGetProperty("call", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                var args = s.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a.GetRawText() : "{}";
                steps.Add(new PlanStep(id, call, args));
            }
        }
        return new Plan(reasoning, steps);
    }

    public static GatheredState DeserializeState(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var signatureLabel = root.TryGetProperty("signature", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
        var capturedAt = root.TryGetProperty("capturedAt", out var c) && c.ValueKind == JsonValueKind.String
            ? c.GetDateTime() : DateTime.UtcNow;
        var stateJson = root.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.Object
            ? s.GetRawText() : "{}";
        return new GatheredState(signatureLabel, capturedAt, stateJson);
    }
}

// ── Plan a run: create Generation + gather state + generate plan ─────
// Synchronous end-to-end (gather is one Playwright round-trip, plan is one
// LLM call). Returns a Ready generation whose GatheredStateJson + PlanJson
// are populated; execution is a separate ExecuteRunCommand so the user
// gets a chance to review the plan before it runs.

/// <summary>Plan a run on a signature or on a workspace: give exactly one of the two ids.</summary>
public record PlanRunCommand(Guid? SignatureId, string Prompt, Guid? WorkspaceId = null) : IRequest<Result<GenerationDto>>;

public class PlanRunValidator : AbstractValidator<PlanRunCommand>
{
    public PlanRunValidator()
    {
        RuleFor(x => x).Must(x => (x.SignatureId is { } s && s != Guid.Empty) ^ (x.WorkspaceId is { } w && w != Guid.Empty))
            .WithMessage("Give either a signature or a workspace to run, not both.");
        RuleFor(x => x.Prompt).NotEmpty().MaximumLength(50_000);
    }
}

public class PlanRunHandler(
    ISignatureRepository signatures,
    IWorkspaceRepository workspaces,
    IGenerationRepository generations,
    RunScopeLoader scopes,
    IStateGatherer gatherer,
    IPlanGenerator planner,
    IScopeSelector selector,
    IUserSettingsRepository userSettings,
    ICdpClient cdp,
    ITraceStore traces,
    ICurrentUser me,
    IUnitOfWork uow,
    RunStops stops) : IRequestHandler<PlanRunCommand, Result<GenerationDto>>
{
    public async Task<Result<GenerationDto>> Handle(PlanRunCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<GenerationDto>(Error.Validation("Not authenticated."));
        var owner = me.UserId.Value;

        RunScope? scope;
        Generation gen;
        Guid targetId;
        if (cmd.WorkspaceId is { } wsId && wsId != Guid.Empty)
        {
            if (await workspaces.FindByIdAsync(wsId, owner, ct) is null)
                return Result.Failure<GenerationDto>(Error.NotFound("Workspace"));
            scope = await scopes.ForWorkspaceAsync(wsId, owner, ct);
            if (scope is null || !scope.HasActions)
                return Result.Failure<GenerationDto>(Error.Validation(
                    "No signature in this workspace has action functions yet. Build the functions of its signatures first."));
            gen = Generation.CreateForWorkspace(owner, wsId, cmd.Prompt);
            targetId = wsId;
        }
        else
        {
            var sig = await signatures.FindByIdAsync(cmd.SignatureId!.Value, owner, ct);
            if (sig is null) return Result.Failure<GenerationDto>(Error.NotFound("Signature"));

            // A signature without a catalogue can't be planned against — the
            // planner has nothing to compose. Fail early with a clear message
            // rather than making an LLM call that would return an empty plan.
            if (sig.Functions.Count == 0)
                return Result.Failure<GenerationDto>(Error.Validation(
                    "Signature has no function catalogue. Generate one via " +
                    "POST /api/signatures/{id}/functions/generate first."));
            scope = await scopes.ForSignatureAsync(sig.Id, owner, ct);
            gen = Generation.Create(owner, sig.Id, cmd.Prompt);
            targetId = sig.Id;
        }

        gen.MarkGenerating();
        await generations.AddAsync(gen, ct);
        await uow.SaveChangesAsync(ct);

        LlmUsageContext.SetSubject(LlmUsageKinds.Run, gen.Id, cmd.Prompt.Length > 120 ? cmd.Prompt[..120] + "…" : cmd.Prompt);
        var trace = TraceContext.Begin("plan", "gather + plan: " + (cmd.Prompt.Length > 80 ? cmd.Prompt[..80] + "…" : cmd.Prompt));
        var root = trace.Span("gather state and plan");
        // The author can stop it from the Run page (POST …/plan/stop); the AI call ends with it.
        using var stop = stops.BeginPlan(owner, targetId, ct);
        ct = stop.Token;
        try
        {
            CdpTarget target;
            using (trace.Span("find the attached browser tab", TraceCategory.Startup))
            {
                var (t, cdpError) = await CdpTargetResolver.ResolveValidatedAsync(
                    userSettings, cdp, owner, ct);
                if (cdpError is not null)
                {
                    gen.MarkFailed(cdpError);
                    await uow.SaveChangesAsync(ct);
                    return Result.Failure<GenerationDto>(Error.Validation(cdpError));
                }
                target = t;
            }

            var tokens = 0;
            if (scope!.Kind == RunScopeKind.Workspace)
            {
                ScopeSelection pick;
                using (trace.Span("pick sections (LLM)"))
                {
                    var page = await WorkspaceRunSteps.CurrentPageAsync(cdp, target, ct);
                    pick = await selector.SelectAsync(scope, cmd.Prompt, page?.Url, page?.Title, ct);
                }
                tokens += pick.TokensUsed;
                scope = scope.NarrowForPlanning(pick.Namespaces);
                gen.RecordScope(scope.ToStoredJson(pick.Reasoning));
                if (pick.Namespaces.Count == 0)
                {
                    gen.RecordPlan(GenerationMapper.SerializePlan(new Plan(pick.Reasoning, Array.Empty<PlanStep>())));
                    gen.MarkDeclined(string.IsNullOrWhiteSpace(pick.Reasoning)
                        ? "Nothing in this workspace can do this request."
                        : pick.Reasoning!, tokens);
                    using (trace.Span("save", TraceCategory.Db))
                        await uow.SaveChangesAsync(ct);
                    return Result.Success(gen.ToDto());
                }
                using (trace.Span("save", TraceCategory.Db))
                    await uow.SaveChangesAsync(ct);
            }

            GatheredState state;
            using (trace.Span("gather state"))
                state = await gatherer.GatherAsync(scope, target, ct);
            gen.RecordGatheredState(GenerationMapper.SerializeGatheredState(state));
            // Persist between phases so the UI can render the state
            // snapshot even if the plan call hangs or the browser is slow.
            using (trace.Span("save", TraceCategory.Db))
                await uow.SaveChangesAsync(ct);

            PlanGenerationResult planResult;
            using (trace.Span("plan (LLM)"))
                planResult = await planner.GeneratePlanAsync(scope, state, cmd.Prompt, ct);
            tokens += planResult.TokensUsed;
            gen.RecordPlan(GenerationMapper.SerializePlan(planResult.Plan));
            if (planResult.Plan.NothingToDo is { } nothing) gen.MarkDeclined(nothing, tokens);
            else gen.MarkReady(tokens);
            using (trace.Span("save", TraceCategory.Db))
                await uow.SaveChangesAsync(ct);

            return Result.Success(gen.ToDto());
        }
        // Whatever the stop broke (the AI call, the page read), it is a stop, not a failure.
        catch (Exception) when (stop.Stopped)
        {
            gen.MarkStopped("You stopped the planning. Nothing was done on the page.");
            await uow.SaveChangesAsync(CancellationToken.None);
            return Result.Success(gen.ToDto());
        }
        catch (HarnessException ex)
        {
            gen.MarkFailed($"Gather failed: {ex.Message}");
            await uow.SaveChangesAsync(CancellationToken.None);
            return Result.Failure<GenerationDto>(Error.External($"Runner harness failed: {ExceptionMessage.Describe(ex)}"));
        }
        catch (InvalidOperationException ex)
        {
            // Structural failures from the planner (empty catalogue, malformed
            // LLM output, unknown call in the plan). These are actionable by
            // the user — regenerate the catalogue, tweak the prompt — so
            // surface as validation, not as a 5xx.
            gen.MarkFailed(ex.Message);
            await uow.SaveChangesAsync(CancellationToken.None);
            return Result.Failure<GenerationDto>(Error.Validation(ex.Message));
        }
        catch (Exception ex)
        {
            gen.MarkFailed(ExceptionMessage.Describe(ex));
            await uow.SaveChangesAsync(CancellationToken.None);
            return Result.Failure<GenerationDto>(Error.External(ExceptionMessage.Describe(ex)));
        }
        finally
        {
            root.Dispose();
            await traces.SaveAsync(trace, owner, gen.Id, CancellationToken.None);
        }
    }
}

/// <summary>Small steps the Run page and MCP share for workspace runs.</summary>
public static class WorkspaceRunSteps
{
    /// <summary>The attached tab's address and title, for the section picker. Null when unknown.</summary>
    public static async Task<CdpTab?> CurrentPageAsync(ICdpClient cdp, CdpTarget target, CancellationToken ct)
    {
        try
        {
            var tabs = await cdp.ListTabsAsync(target.Port, ct);
            return target.TargetId is { } id ? tabs.FirstOrDefault(t => t.TargetId == id) : tabs.FirstOrDefault();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null; // only a hint for the picker; never fail the run over it
        }
    }
}

// ── Execute a planned run ────────────────────────────────────────────
// Fire-and-forget: kicks off the interpreter on a background task, returns
// the DTO immediately. The frontend subscribes to the SSE stream on
// /api/generations/{id}/execution/stream for per-step events and refetches
// the generation when the stream closes.

public record ExecuteRunCommand(Guid GenerationId) : IRequest<Result<GenerationDto>>;

public class ExecuteRunValidator : AbstractValidator<ExecuteRunCommand>
{
    public ExecuteRunValidator()
    {
        RuleFor(x => x.GenerationId).NotEmpty();
    }
}

public class ExecuteRunHandler(
    IGenerationRepository generations,
    RunScopeLoader scopes,
    IPlanInterpreter interpreter,
    IExecutionRegistry registry,
    IUserSettingsRepository userSettings,
    ICurrentUser me,
    IUnitOfWork uow,
    ITraceStore traces,
    IServiceScopeFactory scopeFactory,
    RunStops stops) : IRequestHandler<ExecuteRunCommand, Result<GenerationDto>>
{
    // The CancellationToken parameter is deliberately named `_ct` (not `_`)
    // because inside the method we `_ = Task.Run(...)` to discard the
    // fire-and-forget task; a `_`-named parameter would shadow that
    // discard target and cause a CS0029 "cannot convert Task to
    // CancellationToken" at compile time.
    public async Task<Result<GenerationDto>> Handle(ExecuteRunCommand cmd, CancellationToken _ct)
    {
        if (me.UserId is null) return Result.Failure<GenerationDto>(Error.Validation("Not authenticated."));

        var gen = await generations.FindByIdAsync(cmd.GenerationId, me.UserId.Value, CancellationToken.None);
        if (gen is null) return Result.Failure<GenerationDto>(Error.NotFound("Generation"));
        if (gen.Status != GenerationStatus.Ready)
            return Result.Failure<GenerationDto>(Error.Validation(
                $"Run must be Ready to execute (currently {gen.Status}). Call PlanRun first."));
        if (string.IsNullOrWhiteSpace(gen.PlanJson) || string.IsNullOrWhiteSpace(gen.GatheredStateJson))
            return Result.Failure<GenerationDto>(Error.Validation(
                "Run has no persisted plan / gathered state."));
        if (registry.IsRunning(gen.Id))
            return Result.Failure<GenerationDto>(Error.Validation("This run is already executing."));

        // A workspace run executes with the signatures it planned with, under
        // the same names (stored at planning time).
        var runScope = await scopes.ForGenerationAsync(gen, CancellationToken.None);
        if (runScope is null)
            return Result.Failure<GenerationDto>(gen.WorkspaceId is null
                ? Error.NotFound("Signature")
                : Error.Validation("A section this workspace run was planned with is gone (or none was stored). Plan it again."));

        // Deserialize the persisted artefacts once up front, so a corrupt
        // blob fails cleanly here (400) rather than crashing the background
        // task with an opaque error.
        Plan plan;
        GatheredState state;
        try
        {
            plan = GenerationMapper.DeserializePlan(gen.PlanJson!);
            state = GenerationMapper.DeserializeState(gen.GatheredStateJson!);
        }
        catch (Exception ex)
        {
            return Result.Failure<GenerationDto>(Error.Validation(
                $"Persisted plan / gathered state is unparseable: {ex.Message}"));
        }

        gen.MarkExecutionStarted();
        await uow.SaveChangesAsync(CancellationToken.None);
        // Wipe any previous-run state so old log lines do not leak into the
        // new SSE stream and Append is re-enabled for this generation.
        registry.Reset(gen.Id);

        var dto = gen.ToDto();
        var runId = gen.Id;
        var ownerId = me.UserId.Value;

        // Resolve the CDP attachment HERE, not inside the Task below: the
        // MediatR request scope (and userSettings with it) is disposed the
        // moment this handler returns.
        var target = await CdpTargetResolver.ResolveAsync(userSettings, ownerId, _ct);

        // Fire-and-forget — the interpreter streams per-step events into
        // IExecutionRegistry via IScriptRunner.RunAsync. The SSE endpoint
        // reads from there; we persist the terminal state in a fresh scope
        // because the MediatR request scope dies as soon as we return.
        var label = "run: " + string.Join(", ", plan.Steps.Select(x => x.Call).Take(6)) + (plan.Steps.Count > 6 ? ", …" : "");
        // The author can stop it from the Run page (POST /api/generations/{id}/stop).
        var stop = stops.BeginExecution(runId);
        _ = Task.Run(async () =>
        {
            RunnerCompletion completion = new(RunnerExitKind.Errored, -1, string.Empty);
            var trace = TraceContext.Begin("execute", label);
            var root = trace.Span("run the plan");
            try
            {
                var envelope = await interpreter.ExecuteAsync(runId, runScope, plan, state, target, stop.Token);

                // Terminal execution status derived from the envelope's outcome.
                // We fold Ok → Passed and Failed → FailedTest because the
                // existing UI + SSE machinery already knows those enum values.
                // A harness-level failure would have thrown HarnessException
                // and never reached this path.
                // Stopped by the author: the steps that ran are kept, the rest did not run.
                var terminal = stop.Stopped ? ExecutionStatus.Cancelled : envelope.Outcome switch
                {
                    RunOutcome.Ok => ExecutionStatus.Passed,
                    _ => ExecutionStatus.FailedTest,
                };
                var envelopeJson = GenerationMapper.SerializeEnvelope(envelope);

                using var scope = scopeFactory.CreateScope();
                var repo = scope.ServiceProvider.GetRequiredService<IGenerationRepository>();
                var sUow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var fresh = await repo.FindByIdAsync(runId, ownerId, CancellationToken.None);
                if (fresh is not null)
                {
                    fresh.RecordExecutionEnvelope(envelopeJson);
                    fresh.RecordForensics(envelope.ForensicsJson);
                    // Exit code is synthetic — the runner doesn't surface its
                    // real code through IPlanInterpreter. 0 for pass, 1 for
                    // any failure. Keeps the DTO shape unsurprising.
                    fresh.MarkExecutionFinished(terminal, terminal == ExecutionStatus.Passed ? 0 : 1,
                        terminal == ExecutionStatus.Cancelled ? "You stopped the run.\n" + envelope.RunLog : envelope.RunLog);
                    await sUow.SaveChangesAsync(CancellationToken.None);
                }

                completion = new RunnerCompletion(
                    terminal switch
                    {
                        ExecutionStatus.Passed => RunnerExitKind.Passed,
                        ExecutionStatus.Cancelled => RunnerExitKind.Cancelled,
                        _ => RunnerExitKind.FailedTest,
                    },
                    terminal == ExecutionStatus.Passed ? 0 : 1,
                    string.Empty);
            }
            catch (Exception) when (stop.Stopped)
            {
                await PersistTerminal(runId, ownerId, ExecutionStatus.Cancelled, -1, "You stopped the run.");
                completion = new RunnerCompletion(RunnerExitKind.Cancelled, -1, "You stopped the run.");
            }
            catch (HarnessException ex)
            {
                await PersistTerminal(runId, ownerId, ExecutionStatus.Errored, -1, ex.ToString());
                completion = new RunnerCompletion(RunnerExitKind.Errored, -1, ex.ToString());
            }
            catch (Exception ex)
            {
                await PersistTerminal(runId, ownerId, ExecutionStatus.Errored, -1, ex.ToString());
                completion = new RunnerCompletion(RunnerExitKind.Errored, -1, ex.ToString());
            }
            finally
            {
                stop.Dispose();
                root.Dispose();
                await traces.SaveAsync(trace, ownerId, runId, CancellationToken.None);
                // Signal end-of-stream to SSE subscribers ONLY AFTER the
                // terminal status has been persisted. Otherwise the client
                // refetches on 'end' and races the DB write — the frontend
                // gets stuck showing Running when the DB is already terminal.
                registry.Complete(runId, completion);
            }
        });

        return Result.Success(dto);

        async Task PersistTerminal(Guid id, Guid owner, ExecutionStatus status, int code, string log)
        {
            using var scope = scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<IGenerationRepository>();
            var sUow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var fresh = await repo.FindByIdAsync(id, owner, CancellationToken.None);
            if (fresh is null) return;
            fresh.MarkExecutionFinished(status, code, log);
            await sUow.SaveChangesAsync(CancellationToken.None);
        }
    }
}

// ── Stop planning, or stop a run ─────────────────────────────────────

/// <summary>Stops the author's planning on this signature or workspace (the AI call ends too).</summary>
public record StopPlanCommand(Guid TargetId) : IRequest<Result<bool>>;

public class StopPlanHandler(RunStops stops, ICurrentUser me) : IRequestHandler<StopPlanCommand, Result<bool>>
{
    public Task<Result<bool>> Handle(StopPlanCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Task.FromResult(Result.Failure<bool>(Error.Validation("Not authenticated.")));
        return Task.FromResult(stops.StopPlan(me.UserId.Value, cmd.TargetId)
            ? Result.Success(true)
            : Result.Failure<bool>(Error.Conflict("Nothing is being planned here.")));
    }
}

/// <summary>Stops a run in the browser. The step that is running is cut off; the rest do not run.</summary>
public record StopRunCommand(Guid GenerationId) : IRequest<Result<bool>>;

public class StopRunHandler(RunStops stops, IGenerationRepository generations, ICurrentUser me) : IRequestHandler<StopRunCommand, Result<bool>>
{
    public async Task<Result<bool>> Handle(StopRunCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<bool>(Error.Validation("Not authenticated."));
        var gen = await generations.FindByIdAsync(cmd.GenerationId, me.UserId.Value, ct);
        if (gen is null) return Result.Failure<bool>(Error.NotFound("Run"));
        return stops.StopExecution(gen.Id)
            ? Result.Success(true)
            : Result.Failure<bool>(Error.Conflict("This run is not running."));
    }
}

// ── Get ──────────────────────────────────────────────────────────────
public record GetGenerationQuery(Guid Id) : IRequest<Result<GenerationDto>>;

public class GetGenerationHandler(IGenerationRepository repo, ICurrentUser me)
    : IRequestHandler<GetGenerationQuery, Result<GenerationDto>>
{
    public async Task<Result<GenerationDto>> Handle(GetGenerationQuery q, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<GenerationDto>(Error.Validation("Not authenticated."));
        var g = await repo.FindByIdAsync(q.Id, me.UserId.Value, ct);
        return g is null
            ? Result.Failure<GenerationDto>(Error.NotFound("Generation"))
            : Result.Success(g.ToDto());
    }
}

// ── Forensics (failed-step page snapshot) ───────────────────────────
public record GetGenerationForensicsQuery(Guid Id) : IRequest<Result<JsonElement>>;

public class GetGenerationForensicsHandler(IGenerationRepository repo, ICurrentUser me)
    : IRequestHandler<GetGenerationForensicsQuery, Result<JsonElement>>
{
    public async Task<Result<JsonElement>> Handle(GetGenerationForensicsQuery q, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<JsonElement>(Error.Validation("Not authenticated."));
        var g = await repo.FindByIdAsync(q.Id, me.UserId.Value, ct);
        if (g is null || string.IsNullOrEmpty(g.ForensicsJson))
            return Result.Failure<JsonElement>(Error.NotFound("Forensics"));
        // Bundle + the same plain-text digest the MCP tool returns, so the
        // UI's "Copy for LLM" and the agent see identical text.
        var node = System.Text.Json.Nodes.JsonNode.Parse(g.ForensicsJson) as System.Text.Json.Nodes.JsonObject;
        if (node is null) return Result.Failure<JsonElement>(Error.NotFound("Forensics"));
        node["report"] = ForensicsFormatter.Report(g.ForensicsJson, g.ExecutionEnvelopeJson, g.ExecutionLog);
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return Result.Success(doc.RootElement.Clone());
    }
}

// Filtered view of the failed run's network log (see forensics bundle).
public record SearchRunNetworkQuery(Guid Id, string? UrlContains, string? Step, bool FailedOnly)
    : IRequest<Result<JsonElement>>;

public class SearchRunNetworkHandler(IGenerationRepository repo, ICurrentUser me)
    : IRequestHandler<SearchRunNetworkQuery, Result<JsonElement>>
{
    public async Task<Result<JsonElement>> Handle(SearchRunNetworkQuery q, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<JsonElement>(Error.Validation("Not authenticated."));
        var g = await repo.FindByIdAsync(q.Id, me.UserId.Value, ct);
        if (g is null || string.IsNullOrEmpty(g.ForensicsJson))
            return Result.Failure<JsonElement>(Error.NotFound("Forensics"));

        using var doc = JsonDocument.Parse(g.ForensicsJson);
        var rows = new List<JsonElement>();
        if (doc.RootElement.TryGetProperty("network", out var net) && net.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in net.EnumerateArray())
            {
                string? Str(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                if (!string.IsNullOrEmpty(q.UrlContains)
                    && (Str("url")?.Contains(q.UrlContains, StringComparison.OrdinalIgnoreCase) != true)) continue;
                if (!string.IsNullOrEmpty(q.Step) && Str("step") != q.Step) continue;
                if (q.FailedOnly)
                {
                    var status = r.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Number ? st.GetInt32() : 0;
                    if (Str("failure") is null && status < 400) continue;
                }
                rows.Add(r.Clone());
            }
        }
        var json = JsonSerializer.Serialize(new { count = rows.Count, requests = rows });
        using var outDoc = JsonDocument.Parse(json);
        return Result.Success(outDoc.RootElement.Clone());
    }
}

// ── List recent (for the Runs page) ─────────────────────────────────
public record ListRecentGenerationsQuery(int Take = 20) : IRequest<Result<IReadOnlyList<GenerationDto>>>;

public class ListRecentGenerationsHandler(IGenerationRepository repo, ICurrentUser me)
    : IRequestHandler<ListRecentGenerationsQuery, Result<IReadOnlyList<GenerationDto>>>
{
    public async Task<Result<IReadOnlyList<GenerationDto>>> Handle(ListRecentGenerationsQuery q, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<IReadOnlyList<GenerationDto>>(Error.Validation("Not authenticated."));
        var list = await repo.ListRecentAsync(me.UserId.Value, q.Take, ct);
        return Result.Success<IReadOnlyList<GenerationDto>>(list.Select(g => g.ToDto()).ToList());
    }
}
