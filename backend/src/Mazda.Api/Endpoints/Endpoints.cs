using System.Text;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.Generations;
using Mazda.Application.Modules.Identity;
using Mazda.Application.Modules.Mcp;
using Mazda.Application.Modules.Cdp;
using Mazda.Application.Modules.Recordings;
using Mazda.Application.Modules.Signatures;
using Mazda.Application.Modules.AutoLearn;
using Mazda.Application.Modules.Validation;
using Mazda.Application.Modules.Workspaces;
using Mazda.Infrastructure.Llm;

namespace Mazda.Api.Endpoints;

public static class Endpoints
{
    public static void MapMazdaEndpoints(this IEndpointRouteBuilder app)
    {
        // ── Meta (public) ─────────────────────────────────────────
        // The LLM in effect (Settings over .env), for the model chip in the top bar.
        app.MapGet("/api/meta", async (Mazda.Application.Modules.Settings.ILlmSettingsStore store, CancellationToken ct) =>
        {
            var s = await store.GetAsync(ct);
            var cli = s.IsCli;
            return Results.Ok(new
            {
                provider = s.Provider,
                analyzerModel = s.AnalyzerModel,
                generatorModel = s.GeneratorModel,
                ready = cli ? !string.IsNullOrEmpty(s.ClaudeBridgeToken) : !string.IsNullOrEmpty(s.OpenAiApiKey),
            });
        }).WithTags("Meta");

        // ── Identity (public) ─────────────────────────────────────
        var auth = app.MapGroup("/api/auth").WithTags("Auth");

        auth.MapPost("/register", async (RegisterCommand cmd, ISender s) =>
            (await s.Send(cmd)).ToHttp());

        auth.MapPost("/login", async (LoginCommand cmd, ISender s) =>
            (await s.Send(cmd)).ToHttp());

        // ── Signatures (auth) ─────────────────────────────────────
        var sigs = app.MapGroup("/api/signatures").RequireAuthorization().WithTags("Signatures");

        sigs.MapGet("/", async (ISender s) =>
            (await s.Send(new ListSignaturesQuery())).ToHttp());

        sigs.MapGet("/{id:guid}", async (Guid id, ISender s) =>
            (await s.Send(new GetSignatureQuery(id))).ToHttp());

        sigs.MapPost("/", async (SaveSignatureCommand cmd, ISender s) =>
            (await s.Send(cmd with { Id = null })).ToHttp());

        sigs.MapPut("/{id:guid}", async (Guid id, SaveSignatureCommand cmd, ISender s) =>
            (await s.Send(cmd with { Id = id })).ToHttp());

        sigs.MapDelete("/{id:guid}", async (Guid id, ISender s) =>
            (await s.Send(new DeleteSignatureCommand(id))).ToHttp());

        // The human description is editable for the life of the signature, not
        // just at upload time — it is the operator's channel for context the
        // source code cannot carry (business rules, what a field means, which
        // account the run is against), and the planner reads it on every run.
        // Dedicated endpoint so editing prose does not require re-POSTing the
        // whole element collection through Save.
        sigs.MapPut("/{id:guid}/description", async (Guid id, [FromBody] DescriptionBody body, ISender s) =>
            (await s.Send(new UpdateSignatureDescriptionCommand(id, body.Description))).ToHttp());

        // AutoPilot (a few plain pages, learning by itself) or Manual (everything).
        sigs.MapPatch("/{id:guid}/mode", async (Guid id, [FromBody] ModeBody body, ISender s) =>
            (await s.Send(new SetSignatureModeCommand(id, body.Mode ?? ""))).ToHttp());

        // Put the signature in a workspace (or at the top of the shelf with null).
        sigs.MapPatch("/{id:guid}/workspace", async (Guid id, [FromBody] WorkspaceRefBody body, ISender s) =>
            (await s.Send(new MoveSignatureToWorkspaceCommand(id, body.WorkspaceId))).ToHttp());

        sigs.MapPost("/analyze", async ([FromBody] AnalyzeComponentCommand cmd, ISender s) =>
            (await s.Send(cmd)).ToHttp());

        // Wizard step 2 — re-run the LLM extraction on the persisted source code
        // and replace the interactive slice (informational is preserved).
        sigs.MapPost("/{id:guid}/reanalyze-interactive", async (Guid id, ISender s) =>
            (await s.Send(new ReanalyzeInteractiveCommand(id))).ToHttp());

        // Wizard step 3 — deep informational re-analysis.
        sigs.MapPost("/{id:guid}/analyze-informational", async (Guid id, ISender s) =>
            (await s.Send(new AnalyzeInformationalCommand(id))).ToHttp());

        // Wizard step 4 — element-relationship graph (semantic edges between
        // selectors: labels, grouped-under, controls, refers-to, etc.).
        sigs.MapPost("/{id:guid}/analyze-relationships", async (Guid id, ISender s) =>
            (await s.Send(new AnalyzeRelationshipsCommand(id))).ToHttp());

        sigs.MapPut("/{id:guid}/relationships", async (Guid id, [FromBody] RelationshipsBody body, ISender s) =>
            (await s.Send(new UpdateRelationshipsCommand(id, body.GraphJson))).ToHttp());

        // Wizard step 5 — user flows.
        sigs.MapPost("/{id:guid}/flows/generate", async (Guid id, ISender s) =>
            (await s.Send(new GenerateUserFlowsCommand(id))).ToHttp());

        sigs.MapPut("/{id:guid}/flows", async (Guid id, [FromBody] FlowsBody body, ISender s) =>
            (await s.Send(new UpdateUserFlowsCommand(id, body.FlowsJson))).ToHttp());

        // ── Dependencies — signature → signature(s) it embeds / uses ──
        // The generation pipeline merges every transitive dep's elements into
        // the LLM context, so a test author can reference behaviour of an
        // embedded component without re-declaring its selectors. List returns
        // direct deps only; the resolver expands the transitive closure at
        // generation time.
        sigs.MapGet("/{id:guid}/dependencies", async (Guid id, ISender s) =>
            (await s.Send(new ListSignatureDependenciesQuery(id))).ToHttp());

        sigs.MapPost("/{id:guid}/dependencies", async (Guid id, [FromBody] AddDependencyBody body, ISender s) =>
            (await s.Send(new AddSignatureDependencyCommand(id, body.DependsOnId))).ToHttp());

        sigs.MapDelete("/{id:guid}/dependencies/{depId:guid}", async (Guid id, Guid depId, ISender s) =>
            (await s.Send(new RemoveSignatureDependencyCommand(id, depId))).ToHttp());

        // ── High-level function catalogue (design-time) ───────────
        // The runtime planner LLM composes plans out of these — see
        // SignatureFunctionUseCases. GET returns the current catalogue for
        // the Functions wizard page; POST /generate hands the fully-analyzed
        // signature to the catalogue-generator LLM and wholesale-replaces the
        // stored catalogue with the result.
        sigs.MapGet("/{id:guid}/functions", async (Guid id, ISender s) =>
            (await s.Send(new ListSignatureFunctionsQuery(id))).ToHttp());

        sigs.MapPost("/{id:guid}/functions/generate", async (Guid id, ISender s) =>
            (await s.Send(new GenerateFunctionCatalogueCommand(id))).ToHttp());

        // The functions other signatures of the app already have, which learning reuses.
        sigs.MapGet("/{id:guid}/usable-functions", async (Guid id, ISender s) =>
            (await s.Send(new Mazda.Application.Modules.Workspaces.GetUsableFunctionsQuery(id))).ToHttp());

        // The steps of the build above while its request waits (and for a few minutes after).
        sigs.MapGet("/{id:guid}/functions/generate/progress", async (Guid id, ISender s) =>
            (await s.Send(new GetCatalogueProgressQuery(id))).ToHttp());

        // Hand-authored / hand-tuned function CRUD. Sits alongside the
        // generator so authors can add a helper the LLM missed, tweak a
        // body, or delete a spurious function without regenerating the
        // whole catalogue and losing every other manual edit.
        //
        // POST rebinds the SignatureId from the route (the client sends
        // the rest of the payload in the body).
        sigs.MapPost("/{id:guid}/functions",
            async (Guid id, [FromBody] CreateSignatureFunctionCommand cmd, ISender s) =>
                (await s.Send(cmd with { SignatureId = id })).ToHttp());

        // PUT rebinds BOTH the SignatureId and FunctionId from the route so
        // the client cannot accidentally cross-write onto a different
        // signature or function by sending the wrong id in the body.
        sigs.MapPut("/{id:guid}/functions/{fid:guid}",
            async (Guid id, Guid fid, [FromBody] UpdateSignatureFunctionCommand cmd, ISender s) =>
                (await s.Send(cmd with { SignatureId = id, FunctionId = fid })).ToHttp());

        sigs.MapDelete("/{id:guid}/functions/{fid:guid}",
            async (Guid id, Guid fid, ISender s) =>
                (await s.Send(new DeleteSignatureFunctionCommand(id, fid))).ToHttp());

        // Run ONE function against the CDP-attached browser with caller-supplied
        // args — the Functions page's "Test" affordance. Synchronous and slow by
        // nature (Playwright spawn + real interaction), which the 30m
        // proxy_read_timeout on /api/ in frontend.nginx.conf accommodates.
        //
        // A body that throws still returns 200 with ok:false — the error message
        // IS the answer the author came for. Only an unreachable browser or a
        // spec that won't run produces a 502.
        // Ask the LLM to repair a function that just failed. The client posts
        // back the failure it already holds rather than making us re-run the
        // test to rediscover it. Returns a PROPOSAL — nothing is persisted, so
        // applying an AI edit goes through the same PUT as a hand edit.
        sigs.MapPost("/{id:guid}/functions/{fid:guid}/fix",
            async (Guid id, Guid fid, [FromBody] FixFunctionBody body, ISender s) =>
                (await s.Send(new FixSignatureFunctionCommand(
                    id, fid, body.UserHint, body.ErrorKind, body.ErrorMessage,
                    body.ErrorStack, body.ArgsJson, body.PageUrl, body.PageTitle,
                    body.LogTail, body.FailureReport))).ToHttp());

        sigs.MapPost("/{id:guid}/functions/{fid:guid}/test",
            async (Guid id, Guid fid, [FromBody] TestFunctionBody body, ISender s) =>
                (await s.Send(new TestSignatureFunctionCommand(id, fid, body.ArgsJson ?? "{}"))).ToHttp());

        // ── Runs / Generations (auth) ─────────────────────────────
        // Under the function-catalogue architecture a "run" is one pass
        // through gather → plan → execute. Two endpoints do the work:
        //
        //   POST /plan          — synchronous: create the Generation, run
        //                          gather (Playwright) + plan (LLM), return
        //                          a Ready DTO with GatheredStateJson +
        //                          PlanJson populated. This is where the
        //                          user gets to review the plan before it
        //                          runs.
        //
        //   POST /{id}/execute  — fire-and-forget: kicks off the
        //                          interpreter on a background task. The
        //                          SSE stream at .../execution/stream
        //                          carries __MZ_EVENT__ lines per step.
        //                          Returns the running DTO immediately.
        // ── Workspaces: folders of signatures, one per section of an app ──
        var wss = app.MapGroup("/api/workspaces").RequireAuthorization().WithTags("Workspaces");

        wss.MapGet("/", async (ISender s) =>
            (await s.Send(new ListWorkspacesQuery())).ToHttp());
        wss.MapPost("/", async (CreateWorkspaceCommand cmd, ISender s) =>
            (await s.Send(cmd)).ToHttp());
        wss.MapPut("/{id:guid}", async (Guid id, [FromBody] WorkspaceBody body, ISender s) =>
            (await s.Send(new UpdateWorkspaceCommand(id, body.Name ?? "", body.Description))).ToHttp());
        wss.MapPatch("/{id:guid}/parent", async (Guid id, [FromBody] WorkspaceParentBody body, ISender s) =>
            (await s.Send(new MoveWorkspaceCommand(id, body.ParentId))).ToHttp());
        // Its signatures and child workspaces move up to its parent; nothing is lost.
        wss.MapDelete("/{id:guid}", async (Guid id, ISender s) =>
            (await s.Send(new DeleteWorkspaceCommand(id))).ToHttp());
        // Every function a run of this workspace can use, grouped by workspace and signature.
        wss.MapGet("/{id:guid}/catalogue", async (Guid id, ISender s) =>
            (await s.Send(new GetWorkspaceCatalogueQuery(id))).ToHttp());

        var gens = app.MapGroup("/api/generations").RequireAuthorization().WithTags("Generations");

        gens.MapGet("/recent", async ([FromQuery] int? take, ISender s) =>
            (await s.Send(new ListRecentGenerationsQuery(take ?? 20))).ToHttp());

        gens.MapGet("/{id:guid}", async (Guid id, ISender s) =>
            (await s.Send(new GetGenerationQuery(id))).ToHttp());

        // Page snapshot of the step that failed (aria, DOM, console, screenshot).
        gens.MapGet("/{id:guid}/forensics", async (Guid id, ISender s) =>
            (await s.Send(new GetGenerationForensicsQuery(id))).ToHttp());

        // Filterable view of the network log captured around the failure.
        gens.MapGet("/{id:guid}/forensics/network",
            async (Guid id, [FromQuery] string? urlContains, [FromQuery] string? step, [FromQuery] bool? failedOnly, ISender s) =>
                (await s.Send(new SearchRunNetworkQuery(id, urlContains, step, failedOnly ?? false))).ToHttp());

        gens.MapPost("/plan", async (PlanRunCommand cmd, ISender s) =>
            (await s.Send(cmd)).ToHttp());

        gens.MapPost("/{id:guid}/execute", async (Guid id, ISender s) =>
            (await s.Send(new ExecuteRunCommand(id))).ToHttp());
        gens.MapPost("/{id:guid}/stop", async (Guid id, ISender s) =>
            (await s.Send(new StopRunCommand(id))).ToHttp());
        // Planning answers in its own request, so it is found by signature.
        // Stop the planning on a signature (?signature=) or a workspace (?workspace=).
        gens.MapPost("/plan/stop", async ([FromQuery] Guid? signature, [FromQuery] Guid? workspace, ISender s) =>
            (await s.Send(new StopPlanCommand(signature ?? workspace ?? Guid.Empty))).ToHttp());

        // Where the time went: one trace, or the traces about a subject (function, generation, validation run).
        var traces = app.MapGroup("/api/traces").RequireAuthorization().WithTags("Traces");
        traces.MapGet("/{id:guid}", async (Guid id, ISender s) =>
            (await s.Send(new Mazda.Application.Modules.Traces.GetTraceQuery(id))).ToHttp());
        traces.MapGet("/", async ([FromQuery] Guid subject, ISender s) =>
            (await s.Send(new Mazda.Application.Modules.Traces.ListTracesQuery(subject))).ToHttp());

        // LLM usage: every call with its exact tokens and cost.
        var usage = app.MapGroup("/api/usage").RequireAuthorization().WithTags("Usage");
        // The signed-in user's LLM calls waiting for an answer now (and those that just ended).
        usage.MapGet("/activity", (Mazda.Application.Common.Usage.LlmActivity activity, ICurrentUser me) =>
            me.UserId is { } owner
                ? Results.Ok(activity.For(owner).Select(c => new
                {
                    c.Id, c.Kind, c.SubjectId, c.SubjectLabel, c.Purpose, c.Provider, c.Model,
                    c.StartedAt, c.EndedAt, c.Ok, c.OutputTokens, c.TimeoutSeconds,
                }))
                : Results.Unauthorized());
        usage.MapGet("/calls", async ([FromQuery] Guid subject, ISender s) =>
            (await s.Send(new Mazda.Application.Modules.Usage.GetSubjectUsageQuery(subject))).ToHttp());
        usage.MapGet("/subjects", async ([FromQuery] string? ids, ISender s) =>
        {
            var list = (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => Guid.TryParse(x, out var g) ? g : (Guid?)null).OfType<Guid>().ToList();
            return (await s.Send(new Mazda.Application.Modules.Usage.GetSubjectsUsageQuery(list))).ToHttp();
        });
        usage.MapGet("/summary", async ([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] int? tz, ISender s) =>
            (await s.Send(new Mazda.Application.Modules.Usage.GetUsageSummaryQuery(
                from?.ToUniversalTime(), to?.ToUniversalTime(), tz ?? 0))).ToHttp());

        // ── MCP tools (auth) — REST CRUD ──────────────────────────
        // ── CDP attachment ────────────────────────────────────────
        // Which Chrome, and which tab, MAZDA drives. GET probes the browser
        // and lists its tabs in one call so the panel renders from a single
        // round-trip; an unreachable browser is reported in the payload
        // (available:false + reason) rather than as a failed request, because
        // "Chrome isn't running" is a normal state the UI must render.
        var cdp = app.MapGroup("/api/cdp").RequireAuthorization().WithTags("Cdp");

        cdp.MapGet("/status", async (ISender s) =>
            (await s.Send(new GetCdpStatusQuery())).ToHttp());

        cdp.MapPost("/attach", async ([FromBody] AttachTabBody body, ISender s) =>
            (await s.Send(new AttachCdpTabCommand(body.TargetId))).ToHttp());

        cdp.MapPost("/detach", async (ISender s) =>
            (await s.Send(new DetachCdpTabCommand())).ToHttp());

        cdp.MapPut("/port", async ([FromBody] CdpPortBody body, ISender s) =>
            (await s.Send(new SetCdpPortCommand(body.Port))).ToHttp());

        // ── Settings: the LLM connection (installation-wide) ──────
        var settings = app.MapGroup("/api/settings").RequireAuthorization().WithTags("Settings");

        settings.MapGet("/llm", async (ISender s) =>
            (await s.Send(new Mazda.Application.Modules.Settings.GetLlmSettingsQuery())).ToHttp());

        settings.MapPut("/llm", async ([FromBody] Mazda.Application.Modules.Settings.UpdateLlmSettingsCommand body, ISender s) =>
            (await s.Send(body)).ToHttp());

        settings.MapPost("/llm/test", async (ISender s) =>
            (await s.Send(new Mazda.Application.Modules.Settings.TestLlmConnectionCommand())).ToHttp());

        var mcp = app.MapGroup("/api/mcp-tools").RequireAuthorization().WithTags("McpTools");

        mcp.MapGet("/", async (ISender s) =>
            (await s.Send(new ListMcpToolsQuery())).ToHttp());

        mcp.MapGet("/{id:guid}", async (Guid id, ISender s) =>
            (await s.Send(new GetMcpToolQuery(id))).ToHttp());

        mcp.MapPost("/", async (CreateMcpToolCommand cmd, ISender s) =>
            (await s.Send(cmd)).ToHttp());

        mcp.MapPut("/{id:guid}", async (Guid id, UpdateMcpToolCommand cmd, ISender s) =>
            (await s.Send(cmd with { Id = id })).ToHttp());

        mcp.MapDelete("/{id:guid}", async (Guid id, ISender s) =>
            (await s.Send(new DeleteMcpToolCommand(id))).ToHttp());

        // ── "Learn by watching" recordings ────────────────────────
        // A recording is a long-lived recorder attached to the user's tab.
        // Start/stop are quick; the live feed is the SSE stream below; once
        // Completed, analyze proposes elements + flows and apply merges the
        // accepted ones into the signature.
        sigs.MapGet("/{id:guid}/recordings", async (Guid id, ISender s) =>
            (await s.Send(new ListRecordingsQuery(id))).ToHttp());

        sigs.MapPost("/{id:guid}/recordings", async (Guid id, [FromBody] StartRecordingBody body, ISender s) =>
            (await s.Send(new StartRecordingCommand(
                id, body.Label, body.Intent, body.AllowedOrigins, body.CaptureBodies ?? true, body.MaskAllInputs ?? false))).ToHttp());

        // Analyze several (default: all completed) recordings of the signature
        // together → one consolidated proposal. fresh = ignore elements learned
        // from earlier recordings, so apply can replace them.
        sigs.MapPost("/{id:guid}/recordings/analyze", async (Guid id, [FromBody] AnalyzeRecordingsBody? body, ISender s) =>
            (await s.Send(new AnalyzeSignatureRecordingsCommand(id, body?.RecordingIds, body?.Fresh ?? false))).ToHttp());

        // ── "Learn automatically" ─────────────────────────────────
        // Start: the author accepts responsibility and picks the minutes; the
        // agent then explores the attached tab through the run's MCP endpoint
        // (Mcp/AutoLearnMcp.cs), one section (area + intent) and one recording
        // at a time, each analyzed on its own. Progress is the SSE stream below.
        sigs.MapGet("/{id:guid}/autolearn", async (Guid id, ISender s) =>
            (await s.Send(new ListAutoLearnRunsQuery(id))).ToHttp());
        sigs.MapPost("/{id:guid}/autolearn", async (Guid id, [FromBody] StartAutoLearnBody body, ISender s) =>
            (await s.Send(new StartAutoLearnCommand(id, body.Minutes ?? 10, body.Focus, body.AcceptRisk ?? false, body.AllowedOrigins))).ToHttp());

        var auto = app.MapGroup("/api/autolearn").RequireAuthorization().WithTags("AutoLearn");
        auto.MapGet("/{rid:guid}", async (Guid rid, ISender s) =>
            (await s.Send(new GetAutoLearnRunQuery(rid))).ToHttp());
        auto.MapPost("/{rid:guid}/stop", async (Guid rid, ISender s) =>
            (await s.Send(new StopAutoLearnCommand(rid))).ToHttp());
        // Applies the sections' stored proposals in order (default: every section with one; or one area, or a list).
        auto.MapPost("/{rid:guid}/apply", async (Guid rid, [FromBody] ApplyAutoLearnBody? body, ISender s) =>
            (await s.Send(new ApplyAutoLearnCommand(rid, body?.SectionIds, body?.Area))).ToHttp());
        // The run's recordings stay.
        auto.MapDelete("/{rid:guid}", async (Guid rid, ISender s) =>
            (await s.Send(new DeleteAutoLearnRunCommand(rid))).ToHttp());

        // ── "Validate" ───────────────────────────────────────────
        // Start: the author accepts responsibility; one agent call per function
        // runs it in the attached tab through the run's MCP endpoint (served on
        // the auto-learn route, Mcp/AutoLearnMcp.cs), checks what it did and
        // fixes its body. Progress is the SSE stream below.
        sigs.MapGet("/{id:guid}/validations", async (Guid id, ISender s) =>
            (await s.Send(new ListValidationsQuery(id))).ToHttp());
        sigs.MapPost("/{id:guid}/validations", async (Guid id, [FromBody] StartValidationBody body, ISender s) =>
            (await s.Send(new StartValidationCommand(id, body.FunctionIds, body.Hint, body.AcceptRisk ?? false, body.AllowedOrigins))).ToHttp());

        var vals = app.MapGroup("/api/validations").RequireAuthorization().WithTags("Validation");
        vals.MapGet("/{vid:guid}", async (Guid vid, ISender s) =>
            (await s.Send(new GetValidationQuery(vid))).ToHttp());
        // Ends the run; a fix not yet confirmed by two passing runs is undone.
        vals.MapPost("/{vid:guid}/stop", async (Guid vid, ISender s) =>
            (await s.Send(new StopValidationCommand(vid))).ToHttp());
        // Undoes one fix the run kept (by the function result's id).
        vals.MapPost("/{vid:guid}/revert", async (Guid vid, [FromBody] RevertValidationBody body, ISender s) =>
            (await s.Send(new RevertValidationFixCommand(vid, body.ResultId))).ToHttp());
        // Fixes it kept stay.
        vals.MapDelete("/{vid:guid}", async (Guid vid, ISender s) =>
            (await s.Send(new DeleteValidationCommand(vid))).ToHttp());

        var recs = app.MapGroup("/api/recordings").RequireAuthorization().WithTags("Recordings");

        recs.MapGet("/{rid:guid}", async (Guid rid, ISender s) =>
            (await s.Send(new GetRecordingQuery(rid))).ToHttp());

        recs.MapPost("/{rid:guid}/stop", async (Guid rid, ISender s) =>
            (await s.Send(new StopRecordingCommand(rid))).ToHttp());

        recs.MapGet("/{rid:guid}/events", async (Guid rid, [FromQuery] int? after, [FromQuery] int? take, ISender s) =>
            (await s.Send(new ListRecordingEventsQuery(rid, after ?? 0, take ?? 200))).ToHttp());

        recs.MapGet("/{rid:guid}/episodes", async (Guid rid, ISender s) =>
            (await s.Send(new GetRecordingEpisodesQuery(rid))).ToHttp());

        recs.MapGet("/{rid:guid}/proposal", async (Guid rid, ISender s) =>
            (await s.Send(new GetRecordingProposalQuery(rid))).ToHttp());

        recs.MapPost("/{rid:guid}/analyze", async (Guid rid, ISender s) =>
            (await s.Send(new AnalyzeRecordingCommand(rid))).ToHttp());

        // AutoPilot: learn from a recording again after it could not be learned from.
        recs.MapPost("/{rid:guid}/learn", async (Guid rid, ISender s) =>
            (await s.Send(new RetryLearnRecordingCommand(rid))).ToHttp());

        recs.MapPost("/{rid:guid}/apply", async (Guid rid, [FromBody] ApplyRecordingBody body, ISender s) =>
            (await s.Send(new ApplyRecordingCommand(
                rid, body.AcceptedSelectors ?? Array.Empty<string>(), body.EnrichExisting ?? true, body.ApplyFlows ?? true,
                body.ReplaceLearned ?? false))).ToHttp());

        recs.MapPatch("/{rid:guid}", async (Guid rid, [FromBody] UpdateRecordingBody body, ISender s) =>
            (await s.Send(new UpdateRecordingCommand(rid, body.Label, body.UseForGrounding, body.Intent))).ToHttp());

        recs.MapDelete("/{rid:guid}", async (Guid rid, ISender s) =>
            (await s.Send(new DeleteRecordingCommand(rid))).ToHttp());

        // SSE log stream. Anonymous — the generation id is an unguessable GUID and the
        // stream is read-only. EventSource cannot send Authorization headers anyway.
        app.MapGet("/api/generations/{id:guid}/execution/stream",
            (Guid id, IExecutionRegistry registry, HttpContext ctx, CancellationToken ct) =>
                StreamRegistryAsync(id, registry, ctx, ct))
            .WithTags("Generations");

        // Live auto-learn progress: `__MZ_AL__ {type, …}` lines (task-started,
        // task-recording, agent, tool, finish, analysis, task-finished, run-finished).
        app.MapGet("/api/autolearn/{rid:guid}/stream",
            (Guid rid, IExecutionRegistry registry, HttpContext ctx, CancellationToken ct) =>
                StreamRegistryAsync(rid, registry, ctx, ct, requireKnown: true))
            .WithTags("AutoLearn");

        // Live validation progress: `__MZ_VAL__ {type, …}` lines (run-started, function-started,
        // agent, tool, function-run, body-updated, report, body-reverted, function-finished, run-finished).
        app.MapGet("/api/validations/{vid:guid}/stream",
            (Guid vid, IExecutionRegistry registry, HttpContext ctx, CancellationToken ct) =>
                StreamRegistryAsync(vid, registry, ctx, ct, requireKnown: true))
            .WithTags("Validation");

        // Live recorder feed — same transport, keyed by recording id. Lines are
        // `__MZ_REC__ {json}` compact events (bodies stripped). Only feeds the
        // recorder host registered are streamed: an unknown or already-evicted
        // id gets an immediate `end` (the client then reads the stored
        // recording) instead of allocating an empty feed that never ends.
        app.MapGet("/api/recordings/{rid:guid}/stream",
            (Guid rid, IExecutionRegistry registry, HttpContext ctx, CancellationToken ct) =>
                StreamRegistryAsync(rid, registry, ctx, ct, requireKnown: true))
            .WithTags("Recordings");
    }

    private static async Task StreamRegistryAsync(
        Guid id, IExecutionRegistry registry, HttpContext ctx, CancellationToken ct, bool requireKnown = false)
    {
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        await ctx.Response.Body.FlushAsync(ct);

        if (!requireKnown || registry.Exists(id))
        {
            await foreach (var line in registry.Subscribe(id, ct))
            {
                // SSE: each event is "data: <payload>\n\n". Encode JSON so newlines
                // and ANSI bytes inside the line don't break the framing.
                var payload = System.Text.Json.JsonSerializer.Serialize(line);
                var bytes = Encoding.UTF8.GetBytes($"data: {payload}\n\n");
                await ctx.Response.Body.WriteAsync(bytes, ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        }

        // Final event lets the client close cleanly.
        var endBytes = Encoding.UTF8.GetBytes("event: end\ndata: \"\"\n\n");
        await ctx.Response.Body.WriteAsync(endBytes, ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    // Body records for endpoints whose model-binder needs a shaped payload.
    // Command records defined in Application handle the rest.
    public record FlowsBody(string FlowsJson);
    public record DescriptionBody(string? Description);
    public record ModeBody(string? Mode);
    public record WorkspaceRefBody(Guid? WorkspaceId);
    public record WorkspaceBody(string? Name, string? Description);
    public record WorkspaceParentBody(Guid? ParentId);
    public record RelationshipsBody(string GraphJson);
    public record AddDependencyBody(Guid DependsOnId);
    // Args travel as a JSON *string* rather than a bound object: the shape is
    // per-function (it comes from that function's parameter schema), so there
    // is nothing static to bind to.
    public record TestFunctionBody(string? ArgsJson);
    public record AttachTabBody(string TargetId);
    public record CdpPortBody(int Port);
    public record StartRecordingBody(string? Label, string? Intent, IReadOnlyList<string>? AllowedOrigins, bool? CaptureBodies, bool? MaskAllInputs);
    public record ApplyRecordingBody(IReadOnlyList<string>? AcceptedSelectors, bool? EnrichExisting, bool? ApplyFlows, bool? ReplaceLearned);
    public record StartAutoLearnBody(int? Minutes, string? Focus, bool? AcceptRisk, IReadOnlyList<string>? AllowedOrigins);
    public record ApplyAutoLearnBody(IReadOnlyList<Guid>? SectionIds, string? Area);
    public record StartValidationBody(IReadOnlyList<Guid>? FunctionIds, string? Hint, bool? AcceptRisk, IReadOnlyList<string>? AllowedOrigins);
    public record RevertValidationBody(Guid ResultId);
    public record AnalyzeRecordingsBody(IReadOnlyList<Guid>? RecordingIds, bool? Fresh);
    public record UpdateRecordingBody(string? Label, bool? UseForGrounding, string? Intent);
    public record FixFunctionBody(
        string? UserHint, string? ErrorKind, string? ErrorMessage, string? ErrorStack,
        string? ArgsJson, string? PageUrl, string? PageTitle, string? LogTail,
        string? FailureReport = null);
}
