using Mazda.Domain.Common;

namespace Mazda.Domain.Modules.AutoLearn;

/// <summary>
/// One "learn automatically" run: the agent explores the app freely for the
/// minutes the author chose, one section (area + intent) at a time.
///
///   Running    exploring
///   Analyzing  the time is up; the last sections' recordings are still being analyzed
///   Completed  done, every section analyzed (or failed to)
///   Failed     could not go on (browser gone, bridge down, â€¦)
///   Stopped    the author stopped it
/// </summary>
public enum AutoLearnStatus { Running, Analyzing, Completed, Failed, Stopped }

/// <summary>Why exploring ended.</summary>
public enum AutoLearnStopReason { None, Time, Covered, User, Error, UsageLimit }

public enum AutoLearnSectionOutcome
{
    /// <summary>Still being explored.</summary>
    Open,
    /// <summary>The agent says it learned what it set out to.</summary>
    Learned,
    /// <summary>The agent learned part of it.</summary>
    Partial,
    /// <summary>The agent could not do what it tried.</summary>
    Failed,
    /// <summary>Closed by Mazda: the size limit (continued in the next part), the time budget, a stop, or the agent ended without closing it.</summary>
    CutShort,
}

/// <summary>Where a section's own analysis stands (each section's recording is analyzed alone).</summary>
public enum AutoLearnAnalysis { None, Queued, Running, Ready, Failed }

public class AutoLearnRun : Entity
{
    public Guid OwnerId { get; private set; }
    public Guid SignatureId { get; private set; }
    public AutoLearnStatus Status { get; private set; } = AutoLearnStatus.Running;
    public AutoLearnStopReason StopReason { get; private set; } = AutoLearnStopReason.None;
    /// <summary>The page the tab was on when the run started.</summary>
    public string StartUrl { get; private set; } = string.Empty;
    public string AllowedOriginsJson { get; private set; } = "[]";
    /// <summary>Optional hint from the author: what to explore first.</summary>
    public string Focus { get; private set; } = string.Empty;
    public int BudgetMinutes { get; private set; }
    /// <summary>When the author accepted responsibility for whatever the agent does.</summary>
    public DateTime RiskAcceptedAt { get; private set; }
    /// <summary>The agent's cost, summed over its calls (analysis is in the ledger on its own).</summary>
    public decimal CostUsd { get; private set; }
    public string Error { get; private set; } = string.Empty;
    public DateTime StartedAt { get; private set; }
    public DateTime? ExploredAt { get; private set; }
    public DateTime? FinishedAt { get; private set; }

    public const int MinMinutes = 1;
    public const int MaxMinutes = 120;
    public const int MaxUrl = 2000;
    public const int MaxFocus = 4000;

    private AutoLearnRun() { }

    public static AutoLearnRun Start(Guid ownerId, Guid signatureId, string startUrl, string allowedOriginsJson, int minutes, string? focus)
    {
        if (ownerId == Guid.Empty) throw new ArgumentException("ownerId required.");
        if (signatureId == Guid.Empty) throw new ArgumentException("signatureId required.");
        var now = DateTime.UtcNow;
        return new AutoLearnRun
        {
            OwnerId = ownerId,
            SignatureId = signatureId,
            StartUrl = startUrl is { Length: > MaxUrl } ? startUrl[..MaxUrl] : startUrl ?? string.Empty,
            AllowedOriginsJson = string.IsNullOrWhiteSpace(allowedOriginsJson) ? "[]" : allowedOriginsJson,
            BudgetMinutes = Math.Clamp(minutes, MinMinutes, MaxMinutes),
            Focus = Clip(focus, MaxFocus),
            RiskAcceptedAt = now,
            StartedAt = now,
        };
    }

    public bool IsLive => Status is AutoLearnStatus.Running or AutoLearnStatus.Analyzing;

    /// <summary>When exploring must end.</summary>
    public DateTime Deadline => StartedAt.AddMinutes(BudgetMinutes);

    public void AddCost(decimal? usd)
    {
        if (usd is not { } c || c <= 0) return;
        CostUsd += c;
        Touch();
    }

    /// <summary>Exploring is over; the analyses still queued finish next.</summary>
    public void EndExploring(AutoLearnStopReason reason)
    {
        if (StopReason == AutoLearnStopReason.None) StopReason = reason;
        ExploredAt ??= DateTime.UtcNow;
        if (Status == AutoLearnStatus.Running) Status = AutoLearnStatus.Analyzing;
        Touch();
    }

    public void Finish(AutoLearnStatus status, string? error = null)
    {
        Status = status;
        Error = error ?? string.Empty;
        if (StopReason == AutoLearnStopReason.None)
            StopReason = status switch
            {
                AutoLearnStatus.Stopped => AutoLearnStopReason.User,
                AutoLearnStatus.Failed => AutoLearnStopReason.Error,
                _ => AutoLearnStopReason.Time,
            };
        ExploredAt ??= DateTime.UtcNow;
        FinishedAt = DateTime.UtcNow;
        Touch();
    }

    internal static string Clip(string? s, int max) { s = s?.Trim() ?? string.Empty; return s.Length > max ? s[..max] : s; }
}

/// <summary>
/// One part of the exploration: an area of the app and the one thing the agent
/// tried there. Each section is its own small recording. A section that grows
/// past the size limit continues in the next part (same area and intent).
/// </summary>
public class AutoLearnSection : Entity
{
    public Guid RunId { get; private set; }
    public int Ordinal { get; private set; }
    /// <summary>The part of the app, e.g. "Todo list", "Edit dialog", "Stats page".</summary>
    public string Area { get; private set; } = string.Empty;
    /// <summary>What the agent set out to do there.</summary>
    public string Intent { get; private set; } = string.Empty;
    /// <summary>1 for a new section; 2, 3, â€¦ for continuations after the size limit.</summary>
    public int Part { get; private set; } = 1;
    public AutoLearnSectionOutcome Outcome { get; private set; } = AutoLearnSectionOutcome.Open;
    /// <summary>The agent's account of what it did.</summary>
    public string Summary { get; private set; } = string.Empty;
    /// <summary>What the agent learned about how the app behaves.</summary>
    public string Learned { get; private set; } = string.Empty;
    /// <summary>Why Mazda closed it, for <see cref="AutoLearnSectionOutcome.CutShort"/>.</summary>
    public string Note { get; private set; } = string.Empty;
    public Guid? RecordingId { get; private set; }
    public int ActionCount { get; private set; }
    public AutoLearnAnalysis Analysis { get; private set; } = AutoLearnAnalysis.None;
    public string AnalysisError { get; private set; } = string.Empty;
    public DateTime StartedAt { get; private set; }
    public DateTime? FinishedAt { get; private set; }

    public const int MaxArea = 120;
    public const int MaxIntent = 500;
    public const int MaxText = 2000;

    private AutoLearnSection() { }

    public static AutoLearnSection Open(Guid runId, int ordinal, string area, string intent, int part = 1) => new()
    {
        RunId = runId,
        Ordinal = ordinal,
        Area = AutoLearnRun.Clip(string.IsNullOrWhiteSpace(area) ? "Page" : area, MaxArea),
        Intent = AutoLearnRun.Clip(string.IsNullOrWhiteSpace(intent) ? "Look around" : intent, MaxIntent),
        Part = Math.Max(1, part),
        StartedAt = DateTime.UtcNow,
    };

    public bool IsOpen => Outcome == AutoLearnSectionOutcome.Open;

    /// <summary>The recording's intent: what the analyzer reads as the author's goal.</summary>
    public string RecordingIntent => Part > 1 ? $"{Area}: {Intent} (part {Part})" : $"{Area}: {Intent}";

    public void AttachRecording(Guid recordingId) { RecordingId = recordingId; Touch(); }

    public void Close(AutoLearnSectionOutcome outcome, int actions, string? summary = null, string? learned = null, string? note = null)
    {
        if (!IsOpen) return;
        Outcome = outcome == AutoLearnSectionOutcome.Open ? AutoLearnSectionOutcome.CutShort : outcome;
        ActionCount = actions;
        Summary = AutoLearnRun.Clip(summary, MaxText);
        Learned = AutoLearnRun.Clip(learned, MaxText);
        Note = AutoLearnRun.Clip(note, MaxText);
        FinishedAt = DateTime.UtcNow;
        Touch();
    }

    public void SetAnalysis(AutoLearnAnalysis state, string? error = null)
    {
        Analysis = state;
        AnalysisError = AutoLearnRun.Clip(error, MaxText);
        Touch();
    }
}
