using System.Globalization;

namespace SideRow.Desktop;

internal sealed record PointerSample(
    string PeerId,
    string Sender,
    double NormX,
    double NormY,
    long CreatedMonoMs);

/// <summary>
/// Tracks short-lived normalized frame pointer highlights shared while playback is paused.
/// </summary>
internal sealed class LaserPointerTracker
{
    public const long FadeDurationMs = 2_400;
    public const long MinSendIntervalMs = 33;
    public const int MaxActivePoints = 24;
    public const int MaxSenderLength = 32;

    private readonly List<PointerSample> active = [];
    private readonly Dictionary<string, long> lastSentMono = new(StringComparer.Ordinal);

    public int ActiveCount => active.Count;

    public bool TryAdd(
        string peerId,
        string sender,
        double normX,
        double normY,
        long nowMonoMs,
        bool bypassRateLimit = false)
    {
        if (string.IsNullOrWhiteSpace(peerId) ||
            !double.IsFinite(normX) ||
            !double.IsFinite(normY))
            return false;

        if (!bypassRateLimit &&
            lastSentMono.TryGetValue(peerId, out var prev) &&
            nowMonoMs - prev < MinSendIntervalMs)
            return false;

        Prune(nowMonoMs);
        lastSentMono[peerId] = nowMonoMs;

        var clampedX = Math.Clamp(normX, 0.0, 1.0);
        var clampedY = Math.Clamp(normY, 0.0, 1.0);
        var cleanSender = SanitizeSender(sender);

        while (active.Count >= MaxActivePoints)
            active.RemoveAt(0);

        active.Add(new PointerSample(peerId, cleanSender, clampedX, clampedY, nowMonoMs));
        return true;
    }

    public PointerSample[] PruneAndSnapshot(long nowMonoMs)
    {
        Prune(nowMonoMs);
        return [.. active];
    }

    public void RemovePeer(string peerId)
    {
        active.RemoveAll(s => s.PeerId == peerId);
        lastSentMono.Remove(peerId);
    }

    public void Clear()
    {
        active.Clear();
        lastSentMono.Clear();
    }

    public static double Opacity(PointerSample sample, long nowMonoMs)
    {
        var elapsed = nowMonoMs - sample.CreatedMonoMs;
        if (elapsed < 0 || elapsed >= FadeDurationMs)
            return 0.0;
        var ratio = 1.0 - (double)elapsed / FadeDurationMs;
        return Math.Clamp(ratio * ratio, 0.0, 1.0);
    }

    public static string SerializeCoords(double normX, double normY) =>
        $"{Math.Clamp(normX, 0.0, 1.0).ToString("F4", CultureInfo.InvariantCulture)}," +
        $"{Math.Clamp(normY, 0.0, 1.0).ToString("F4", CultureInfo.InvariantCulture)}";

    public static bool TryParseCoords(string? raw, out double normX, out double normY)
    {
        normX = 0;
        normY = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var parts = raw.Split(',');
        if (parts.Length != 2)
            return false;

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return false;

        if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0.0 || x > 1.0 || y < 0.0 || y > 1.0)
            return false;

        normX = x;
        normY = y;
        return true;
    }

    private void Prune(long nowMonoMs) =>
        active.RemoveAll(s => nowMonoMs - s.CreatedMonoMs >= FadeDurationMs);

    private static string SanitizeSender(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        var clean = raw.Trim().Where(c => !char.IsControl(c)).Take(MaxSenderLength).ToArray();
        return new string(clean).Trim();
    }
}
