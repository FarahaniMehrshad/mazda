using System.Collections.Concurrent;
using Mazda.Domain.Modules.Settings;

namespace Mazda.Application.Common.Usage;

/// <summary>
/// How much of a CLI subscription's 5-hour window is used (0–100), as the
/// CLI (<see cref="LlmProviders.ClaudeCode"/> or <see cref="LlmProviders.Codex"/>)
/// last reported it.
/// </summary>
public sealed record SubscriptionUsageReading(string Provider, double FiveHourPercent, DateTimeOffset? ResetsAt, DateTimeOffset ReadAt)
{
    public string Describe()
    {
        var at = ResetsAt is { } r ? $"; it resets at {r.ToLocalTime():HH:mm}" : "";
        return $"{LlmProviders.DisplayName(Provider)}'s 5-hour usage is at {FiveHourPercent:0}%{at}";
    }
}

/// <summary>
/// The latest 5-hour usage each CLI reported, from any bridge call (agent
/// turns and plain completions). Each window is account-wide, so the latest
/// reading is the one that counts. Singleton.
/// </summary>
public sealed class SubscriptionUsageMonitor
{
    private readonly ConcurrentDictionary<string, SubscriptionUsageReading> _last = new(StringComparer.Ordinal);

    /// <summary>The provider's latest reading, or null when none is known or its window has reset since.</summary>
    public SubscriptionUsageReading? Current(string provider)
    {
        if (!_last.TryGetValue(provider, out var r)) return null;
        return r.ResetsAt is { } at && at <= DateTimeOffset.UtcNow ? null : r;
    }

    public void Report(SubscriptionUsageReading reading) => _last[reading.Provider] = reading;

    /// <summary>
    /// Why learning automatically with <paramref name="provider"/> must stop
    /// now, or null. <paramref name="stopAtPercent"/> 0 never stops.
    /// </summary>
    public string? StopReason(string provider, int stopAtPercent)
    {
        if (stopAtPercent <= 0 || Current(provider) is not { } r || r.FiveHourPercent < stopAtPercent) return null;
        return $"{r.Describe()}, the limit set in Settings is {stopAtPercent}%.";
    }

    /// <summary>A bridge window (utilization 0–1, resetsAt in Unix seconds) as a reading, or null when it has no utilization.</summary>
    public static SubscriptionUsageReading? FromBridge(string provider, double? utilization, long? resetsAt)
    {
        if (utilization is not { } u || double.IsNaN(u)) return null;
        DateTimeOffset? resets = resetsAt is > 0 ? DateTimeOffset.FromUnixTimeSeconds(resetsAt.Value) : null;
        return new SubscriptionUsageReading(provider, Math.Clamp(u * 100, 0, 1000), resets, DateTimeOffset.UtcNow);
    }
}
