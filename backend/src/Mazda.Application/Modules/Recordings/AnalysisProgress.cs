namespace Mazda.Application.Modules.Recordings;

/// <summary>
/// Moments of one analysis a caller can follow (the Learn page's steps).
/// Optional: analysis works the same without it.
/// </summary>
public interface IAnalysisProgress
{
    /// <summary>The AI is about to read this many episodes.</summary>
    void Asking(int episodes);
    /// <summary>The AI answered: elements it proposes and transitions between UI states.</summary>
    void Answered(int elements, int transitions);
    /// <summary>The answer was checked against the recordings.</summary>
    void Checked(int confirmed, int setAside);
}
