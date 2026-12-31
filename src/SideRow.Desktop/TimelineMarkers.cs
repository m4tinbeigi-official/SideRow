using System.Text.Json;

namespace SideRow.Desktop;

internal enum TimelineMarkerKind
{
    ReactionBurst = 0,
    PinnedMoment = 1
}

internal sealed record TimelineMarker(
    long PositionMs,
    TimelineMarkerKind Kind,
    string Label,
    int Count);

/// <summary>
/// Tracks reaction peaks and user-pinned movie moments along the playback timeline.
/// </summary>
internal sealed class TimelineMarkerStore
{
    public const long BucketWindowMs = 10_000;
    public const int PeakThreshold = 3;
    public const int MaxMarkers = 200;
    public const int MaxLabelLength = 80;

    private readonly Dictionary<long, int> reactionBuckets = new();
    private readonly List<TimelineMarker> pinned = [];

    public int PinnedCount => pinned.Count;

    public void RecordReaction(long positionMs)
    {
        if (positionMs < 0)
            return;

        var bucket = (positionMs / BucketWindowMs) * BucketWindowMs;
        reactionBuckets[bucket] = reactionBuckets.TryGetValue(bucket, out var count)
            ? count + 1
            : 1;
    }

    public bool PinMoment(long positionMs, string label)
    {
        if (positionMs < 0 || pinned.Count >= MaxMarkers)
            return false;

        var clean = SanitizeLabel(label);
        if (clean.Length == 0)
            clean = "Pinned moment";

        var existingIdx = pinned.FindIndex(m => Math.Abs(m.PositionMs - positionMs) <= 1_500);
        var marker = new TimelineMarker(positionMs, TimelineMarkerKind.PinnedMoment, clean, 1);
        if (existingIdx >= 0)
            pinned[existingIdx] = marker;
        else
            pinned.Add(marker);
        return true;
    }

    public bool RemovePinNear(long positionMs, long toleranceMs = 2_000)
    {
        var idx = pinned.FindIndex(m => Math.Abs(m.PositionMs - positionMs) <= toleranceMs);
        if (idx < 0)
            return false;
        pinned.RemoveAt(idx);
        return true;
    }

    public TimelineMarker[] BuildMarkers()
    {
        var peaks = reactionBuckets
            .Where(kv => kv.Value >= PeakThreshold)
            .OrderByDescending(kv => kv.Value)
            .Take(MaxMarkers)
            .Select(kv => new TimelineMarker(
                kv.Key,
                TimelineMarkerKind.ReactionBurst,
                "Reaction peak",
                kv.Value));

        return peaks
            .Concat(pinned)
            .OrderBy(m => m.PositionMs)
            .ThenBy(m => m.Kind)
            .Take(MaxMarkers)
            .ToArray();
    }

    public string ExportJson() =>
        JsonSerializer.Serialize(BuildMarkers(), JsonSerializerOptions.Web);

    public int ImportJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return 0;

        TimelineMarker[]? items;
        try
        {
            items = JsonSerializer.Deserialize<TimelineMarker[]>(json, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return 0;
        }

        if (items is null)
            return 0;

        var added = 0;
        foreach (var item in items.Take(MaxMarkers))
        {
            if (item is null || item.PositionMs < 0)
                continue;

            if (item.Kind == TimelineMarkerKind.PinnedMoment)
            {
                if (PinMoment(item.PositionMs, item.Label))
                    added++;
            }
            else
            {
                var bucket = (item.PositionMs / BucketWindowMs) * BucketWindowMs;
                var count = Math.Clamp(item.Count, 1, 999);
                reactionBuckets[bucket] = Math.Max(
                    reactionBuckets.TryGetValue(bucket, out var prev) ? prev : 0,
                    count);
                added++;
            }
        }
        return added;
    }

    public void Clear()
    {
        reactionBuckets.Clear();
        pinned.Clear();
    }

    public static string SanitizeLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var chars = raw.Trim().Where(c => !char.IsControl(c)).Take(MaxLabelLength).ToArray();
        return new string(chars).Trim();
    }
}
