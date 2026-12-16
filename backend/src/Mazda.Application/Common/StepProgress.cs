namespace Mazda.Application.Common;

/// <summary>One step of a long job, as the page shows it.</summary>
public sealed record ProgressStepDto(string Key, string Text, string Detail, DateTime StartedAt, DateTime? EndedAt, bool Failed = false);

/// <summary>
/// What a long job (learning from a recording, building functions) has done
/// so far, step by step, so the page can show real progress instead of one
/// "waiting for the AI" line. Thread-safe: the job writes while requests read.
/// </summary>
public sealed class StepProgress
{
    private sealed class Step
    {
        public required string Key;
        public required string Text;
        public string Detail = "";
        public DateTime StartedAt;
        public DateTime? EndedAt;
        public bool Failed;
    }

    private readonly object _gate = new();
    private readonly List<Step> _steps = new();

    /// <summary>When learning ended (ok or not); null while it runs.</summary>
    public DateTime? FinishedAt { get; private set; }

    /// <summary>Ends the open step and starts the next.</summary>
    public void Begin(string key, string text, string detail = "")
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (_steps.Count > 0) _steps[^1].EndedAt ??= now;
            _steps.Add(new Step { Key = key, Text = text, Detail = detail, StartedAt = now });
        }
    }

    /// <summary>Replaces what the open (or last) step says about itself.</summary>
    public void Detail(string detail)
    {
        lock (_gate)
            if (_steps.Count > 0) _steps[^1].Detail = detail;
    }

    /// <summary>Ends learning; a failure marks the step it happened in.</summary>
    public void Finish(bool ok, string? detail = null)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (_steps.Count > 0)
            {
                var last = _steps[^1];
                last.EndedAt ??= now;
                if (!ok) last.Failed = true;
                if (!string.IsNullOrWhiteSpace(detail)) last.Detail = detail;
            }
            FinishedAt = now;
        }
    }

    public IReadOnlyList<ProgressStepDto> Snapshot()
    {
        lock (_gate)
            return _steps.Select(s => new ProgressStepDto(s.Key, s.Text, s.Detail, s.StartedAt, s.EndedAt, s.Failed)).ToList();
    }
}
