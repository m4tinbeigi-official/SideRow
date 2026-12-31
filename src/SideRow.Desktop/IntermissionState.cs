namespace SideRow.Desktop;

internal readonly record struct IntermissionExpiry(bool Expired, bool ShouldAutoResume);

internal readonly record struct IntermissionPayload(
    string Action,
    long DurationMs,
    long ExpiresAtUtcMs,
    bool ResumeOnEnd);

/// <summary>
/// Tracks a room-wide synchronized intermission break with countdown, extension, and auto-resume.
/// </summary>
internal sealed class IntermissionTracker
{
    public const long DefaultDurationMs = 5 * 60 * 1000L;
    public const long MinDurationMs = 30 * 1000L;
    public const long MaxDurationMs = 30 * 60 * 1000L;

    public bool Active { get; private set; }
    public long DurationMs { get; private set; }
    public long DeadlineMonoMs { get; private set; }
    public long ExpiresAtUtcMs { get; private set; }
    public bool ResumeOnEnd { get; private set; }
    public string StartedByPeerId { get; private set; } = "";

    public bool Start(
        string startedByPeerId,
        long durationMs,
        bool wasPlaying,
        long nowMonoMs,
        long nowUtcMs)
    {
        if (string.IsNullOrWhiteSpace(startedByPeerId))
            return false;

        var clamped = Math.Clamp(durationMs, MinDurationMs, MaxDurationMs);
        Active = true;
        StartedByPeerId = startedByPeerId;
        DurationMs = clamped;
        DeadlineMonoMs = nowMonoMs + clamped;
        ExpiresAtUtcMs = nowUtcMs + clamped;
        ResumeOnEnd = wasPlaying;
        return true;
    }

    public bool Extend(long extraMs, long nowMonoMs, long nowUtcMs)
    {
        if (!Active || extraMs <= 0)
            return false;

        var remaining = Math.Max(0, DeadlineMonoMs - nowMonoMs);
        var updatedRemaining = Math.Min(MaxDurationMs, remaining + extraMs);
        DurationMs = Math.Min(MaxDurationMs, DurationMs + extraMs);
        DeadlineMonoMs = nowMonoMs + updatedRemaining;
        ExpiresAtUtcMs = nowUtcMs + updatedRemaining;
        return true;
    }

    public void SuppressAutoResume()
    {
        if (Active)
            ResumeOnEnd = false;
    }

    public long RemainingMs(long nowMonoMs) =>
        Active ? Math.Max(0, DeadlineMonoMs - nowMonoMs) : 0;

    public double ProgressFraction(long nowMonoMs)
    {
        if (!Active || DurationMs <= 0)
            return 0;
        var remaining = RemainingMs(nowMonoMs);
        return Math.Clamp(1.0 - (double)remaining / DurationMs, 0.0, 1.0);
    }

    public IntermissionExpiry CheckExpired(long nowMonoMs)
    {
        if (!Active || nowMonoMs < DeadlineMonoMs)
            return new(false, false);

        var resume = ResumeOnEnd;
        Reset();
        return new(true, resume);
    }

    public void Cancel() => Reset();

    public void Reset()
    {
        Active = false;
        DurationMs = 0;
        DeadlineMonoMs = 0;
        ExpiresAtUtcMs = 0;
        ResumeOnEnd = false;
        StartedByPeerId = "";
    }

    public static string FormatCountdown(long remainingMs)
    {
        var totalSeconds = (int)Math.Ceiling(Math.Max(0, remainingMs) / 1000.0);
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return $"{minutes:D2}:{seconds:D2}";
    }

    public string SerializePayload(string action)
    {
        var cleanAction = action is "start" or "extend" or "cancel" or "resume" ? action : "start";
        return $"{cleanAction}|{DurationMs}|{ExpiresAtUtcMs}|{(ResumeOnEnd ? 1 : 0)}";
    }

    public static bool TryParsePayload(string? raw, out IntermissionPayload payload)
    {
        payload = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var parts = raw.Split('|');
        if (parts.Length != 4)
            return false;

        var action = parts[0];
        if (action is not ("start" or "extend" or "cancel" or "resume"))
            return false;

        if (!long.TryParse(parts[1], out var durationMs) ||
            !long.TryParse(parts[2], out var expiresAtUtcMs))
            return false;

        if (parts[3] is not ("0" or "1"))
            return false;

        if (durationMs < 0 || durationMs > MaxDurationMs || expiresAtUtcMs < 0)
            return false;

        payload = new IntermissionPayload(action, durationMs, expiresAtUtcMs, parts[3] == "1");
        return true;
    }
}
