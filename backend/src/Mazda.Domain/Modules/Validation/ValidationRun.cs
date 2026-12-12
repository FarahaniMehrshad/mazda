using Mazda.Domain.Common;

namespace Mazda.Domain.Modules.Validation;

/// <summary>
/// One validation run: an agent runs each chosen catalogue function on its own
/// against the attached tab, checks that it did its job on the page, and fixes
/// the body when it did not.
///
///   Running    validating, one function at a time
///   Completed  every function got a verdict (or was not reached)
///   Failed     could not go on (browser gone, bridge down, …)
///   Stopped    the author stopped it
/// </summary>
public enum ValidationStatus { Running, Completed, Failed, Stopped }

public enum FunctionVerdict
{
    /// <summary>Not started yet.</summary>
    Pending,
    /// <summary>The agent is on it.</summary>
    Running,
    /// <summary>The body as it was passed twice (with different arguments when it takes any).</summary>
    Works,
    /// <summary>The agent changed the body and the new body passed twice.</summary>
    Fixed,
    /// <summary>The agent could not make it work; the body is as it was.</summary>
    Broken,
    /// <summary>The agent could not test it here (its precondition cannot be reached).</summary>
    Skipped,
    /// <summary>No verdict: the agent ran out of time or turns, or the run ended first.</summary>
    NotReached,
}

public class ValidationRun : Entity
{
    public Guid OwnerId { get; private set; }
    public Guid SignatureId { get; private set; }
    public ValidationStatus Status { get; private set; } = ValidationStatus.Running;
    /// <summary>The page the tab was on when the run started.</summary>
    public string StartUrl { get; private set; } = string.Empty;
    public string AllowedOriginsJson { get; private set; } = "[]";
    /// <summary>Optional note from the author for every function's agent.</summary>
    public string Hint { get; private set; } = string.Empty;
    /// <summary>When the author accepted responsibility for whatever the functions and the agent do.</summary>
    public DateTime RiskAcceptedAt { get; private set; }
    /// <summary>The agent's cost, summed over its calls.</summary>
    public decimal CostUsd { get; private set; }
    public string Error { get; private set; } = string.Empty;
    public DateTime StartedAt { get; private set; }
    public DateTime? FinishedAt { get; private set; }

    public const int MaxUrl = 2000;
    public const int MaxHint = 4000;

    private ValidationRun() { }

    public static ValidationRun Start(Guid ownerId, Guid signatureId, string startUrl, string allowedOriginsJson, string? hint)
    {
        if (ownerId == Guid.Empty) throw new ArgumentException("ownerId required.");
        if (signatureId == Guid.Empty) throw new ArgumentException("signatureId required.");
        var now = DateTime.UtcNow;
        return new ValidationRun
        {
            OwnerId = ownerId,
            SignatureId = signatureId,
            StartUrl = Clip(startUrl, MaxUrl),
            AllowedOriginsJson = string.IsNullOrWhiteSpace(allowedOriginsJson) ? "[]" : allowedOriginsJson,
            Hint = Clip(hint, MaxHint),
            RiskAcceptedAt = now,
            StartedAt = now,
        };
    }

    public bool IsLive => Status == ValidationStatus.Running;

    /// <summary>The agent's cost so far: the sum of the run's rows in the LLM call ledger.</summary>
    public void SetCost(decimal usd)
    {
        if (usd < 0 || usd == CostUsd) return;
        CostUsd = usd;
        Touch();
    }

    public void Finish(ValidationStatus status, string? error = null)
    {
        Status = status;
        Error = error ?? string.Empty;
        FinishedAt = DateTime.UtcNow;
        Touch();
    }

    internal static string Clip(string? s, int max) { s = s?.Trim() ?? string.Empty; return s.Length > max ? s[..max] : s; }
}

/// <summary>One function's result in a validation run.</summary>
public class FunctionValidation : Entity
{
    public Guid RunId { get; private set; }
    public Guid FunctionId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    /// <summary>"state" or "action".</summary>
    public string Kind { get; private set; } = string.Empty;
    public int Ordinal { get; private set; }
    public FunctionVerdict Verdict { get; private set; } = FunctionVerdict.Pending;
    /// <summary>The agent's account: what it did and what it saw.</summary>
    public string Summary { get; private set; } = string.Empty;
    /// <summary>What is wrong (broken), why it was skipped, or why Mazda ended it.</summary>
    public string Problem { get; private set; } = string.Empty;
    /// <summary>Runs of this function the agent made.</summary>
    public int Runs { get; private set; }
    /// <summary>Runs of the final body that passed.</summary>
    public int PassingRuns { get; private set; }
    /// <summary>For <see cref="FunctionVerdict.Fixed"/>: the body before and after the fix.</summary>
    public string BodyBefore { get; private set; } = string.Empty;
    public string BodyAfter { get; private set; } = string.Empty;
    /// <summary>The author undid the fix.</summary>
    public bool Undone { get; private set; }
    public DateTime? StartedAt { get; private set; }
    public DateTime? FinishedAt { get; private set; }

    public const int MaxText = 4000;

    private FunctionValidation() { }

    public static FunctionValidation Create(Guid runId, Guid functionId, string name, string kind, int ordinal) => new()
    {
        RunId = runId,
        FunctionId = functionId,
        Name = name,
        Kind = kind,
        Ordinal = ordinal,
    };

    public bool IsOpen => Verdict is FunctionVerdict.Pending or FunctionVerdict.Running;

    public void Begin()
    {
        Verdict = FunctionVerdict.Running;
        StartedAt = DateTime.UtcNow;
        Touch();
    }

    public void Finish(FunctionVerdict verdict, string? summary, string? problem, int runs, int passingRuns,
        string? bodyBefore = null, string? bodyAfter = null)
    {
        Verdict = verdict is FunctionVerdict.Pending or FunctionVerdict.Running ? FunctionVerdict.NotReached : verdict;
        Summary = ValidationRun.Clip(summary, MaxText);
        Problem = ValidationRun.Clip(problem, MaxText);
        Runs = runs;
        PassingRuns = passingRuns;
        BodyBefore = Verdict == FunctionVerdict.Fixed ? bodyBefore ?? string.Empty : string.Empty;
        BodyAfter = Verdict == FunctionVerdict.Fixed ? bodyAfter ?? string.Empty : string.Empty;
        FinishedAt = DateTime.UtcNow;
        Touch();
    }

    public void MarkUndone() { Undone = true; Touch(); }
}
