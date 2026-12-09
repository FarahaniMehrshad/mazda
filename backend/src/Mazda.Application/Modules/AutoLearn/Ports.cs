using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Modules.AutoLearn;

namespace Mazda.Application.Modules.AutoLearn;

// ── Persistence ──────────────────────────────────────────────────────

public interface IAutoLearnRepository
{
    Task AddAsync(AutoLearnRun run, CancellationToken ct = default);
    Task<AutoLearnRun?> FindAsync(Guid id, Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<AutoLearnRun>> ListBySignatureAsync(Guid signatureId, Guid ownerId, CancellationToken ct = default);
    /// <summary>The owner's run that is still exploring or analyzing, if any.</summary>
    Task<AutoLearnRun?> FindLiveForOwnerAsync(Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<AutoLearnSection>> ListSectionsAsync(Guid runId, CancellationToken ct = default);
    Task<IReadOnlyList<AutoLearnSection>> ListSectionsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct = default);
    Task<AutoLearnSection?> FindSectionAsync(Guid sectionId, CancellationToken ct = default);
    Task AddSectionAsync(AutoLearnSection section, CancellationToken ct = default);
    Task RemoveAsync(AutoLearnRun run, CancellationToken ct = default);
}

// ── The browser driver ───────────────────────────────────────────────

/// <summary>
/// One command for the driver process. <see cref="Op"/> is one of observe,
/// click, hover, type, press, select, scroll, drag, navigate, back, wait, screenshot.
/// </summary>
public sealed record DriverCommand(
    string Op,
    string? Ref = null,
    string? Text = null,
    bool Submit = false,
    string? Key = null,
    string? Option = null,
    string? Direction = null,
    string? Url = null,
    int? Ms = null,
    /// drag: the ref to drop on.
    string? To = null,
    /// drag: visible text to drop on, for a drop area that has no ref.
    string? ToText = null);

/// <summary>
/// What a command did. Every successful command returns the page as it is
/// afterwards, except screenshot, which returns only <see cref="Image"/> (JPEG).
/// </summary>
/// <param name="ActMs">How long the action took, settling included.</param>
/// <param name="LookMs">How long reading the page afterwards took.</param>
/// <param name="Settle">Why waiting for the page to settle after the action ran out of time; null when it settled.</param>
/// <param name="Drawn">The charts the action redrew (a canvas or a large SVG), which the page's text does not show.
/// <see cref="Image"/> is then a picture of just them, when that is small enough to help.</param>
public sealed record DriverResult(bool Ok, PageSnapshot? Snapshot, string? Note, string? Error, byte[]? Image = null,
    int? ActMs = null, int? LookMs = null, string? Settle = null, DrawnChange? Drawn = null)
{
    public static DriverResult Fail(string error) => new(false, null, null, error);
}

/// <summary>A live driver process attached to the user's tab. Commands run one at a time.</summary>
public interface IBrowserDriver : IAsyncDisposable
{
    bool IsAlive { get; }
    Task<DriverResult> SendAsync(DriverCommand command, CancellationToken ct = default);
}

/// <summary>Starts driver processes (Playwright over CDP, on the attached tab).</summary>
public interface IBrowserDriverHost
{
    /// <summary>Returns once the driver is attached and ready, or throws with the reason.</summary>
    /// <param name="allowedOrigins">The app's sites: an action that leaves them is followed by a return to the last page on them.</param>
    Task<IBrowserDriver> StartAsync(Guid id, CdpTarget target, IReadOnlyList<string> allowedOrigins, CancellationToken ct = default);
}

// ── The agent that drives the browser (Claude Code or Codex through the bridge) ──

public sealed record AgentTaskSpec(
    Guid RunId,
    /// Identifies this agent call (one section, usually).
    Guid TaskId,
    /// Bearer token for this call's MCP requests; valid only while the call runs.
    string McpToken,
    string SystemPrompt,
    string Prompt,
    int MaxTurns,
    int TimeoutSec);

/// <param name="Type">text | tool | tool_result | info | usage (the CLI's 5-hour usage changed)</param>
public sealed record AgentEvent(string Type, string Text, string? Tool = null, bool IsError = false);

public sealed record AgentOutcome(bool Ok, string? Text, decimal? CostUsd, int Turns, string? Error);

public interface IBrowserAgent
{
    /// <summary>Null when an agent can run now, else why not (wrong provider, bridge too old or down, …).</summary>
    Task<string?> UnavailableReasonAsync(CancellationToken ct = default);

    /// <summary>Runs one agent call to the end. Cancelling stops the agent.</summary>
    Task<AgentOutcome> RunTaskAsync(AgentTaskSpec spec, Action<AgentEvent> onEvent, CancellationToken ct = default);

    /// <summary>
    /// How many LLM calls the agent's backend runs at once (the bridge's
    /// CLAUDE_BRIDGE_MAX_PARALLEL), or null when it does not say. The agent and
    /// the run's recording analyses share these slots.
    /// </summary>
    Task<int?> ParallelCallsAsync(CancellationToken ct = default) => Task.FromResult<int?>(null);
}

/// <summary>A chart an action redrew: its card's first line of text (usually its title), and whether it is on screen.</summary>
public sealed record DrawnArea(string? Label, bool OnScreen);

/// <summary>
/// The charts an action redrew. <paramref name="Why"/> says why no picture
/// came with them: <c>many</c> (a layout change: too many or too large),
/// <c>offscreen</c>, or <c>hover</c> (the hover was not over that chart).
/// </summary>
public sealed record DrawnChange(IReadOnlyList<DrawnArea> Areas, string? Why);
