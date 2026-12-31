using System.Globalization;

namespace SideRow.Desktop;

internal readonly record struct SpriteFrameRect(int X, int Y, int Width, int Height, int Index);

/// <summary>
/// Generates and caches storyboard sprite sheets via FFmpeg for seek-bar hover previews.
/// </summary>
internal static class TimelineThumbnails
{
    public const int DefaultThumbWidth = 160;
    public const int DefaultThumbHeight = 90;
    public const int DefaultColumns = 10;
    public const int DefaultIntervalSeconds = 10;
    public const int MaxThumbs = 200;

    public static int ComputeIntervalSeconds(long durationMs)
    {
        if (durationMs <= 0)
            return DefaultIntervalSeconds;
        var totalSeconds = durationMs / 1000.0;
        var interval = (int)Math.Ceiling(totalSeconds / MaxThumbs);
        return Math.Max(DefaultIntervalSeconds, interval);
    }

    public static (int FrameCount, int Columns, int Rows) ComputeGrid(long durationMs, int intervalSeconds)
    {
        if (durationMs <= 0 || intervalSeconds <= 0)
            return (0, 0, 0);
        var count = (int)Math.Clamp(Math.Ceiling(durationMs / 1000.0 / intervalSeconds), 1, MaxThumbs);
        var cols = Math.Min(DefaultColumns, count);
        var rows = (int)Math.Ceiling((double)count / cols);
        return (count, cols, rows);
    }

    public static SpriteFrameRect? FrameRectForTime(
        long positionMs,
        long durationMs,
        int intervalSeconds,
        int thumbWidth = DefaultThumbWidth,
        int thumbHeight = DefaultThumbHeight)
    {
        if (durationMs <= 0 || intervalSeconds <= 0 || positionMs < 0)
            return null;

        var (count, cols, _) = ComputeGrid(durationMs, intervalSeconds);
        if (count <= 0 || cols <= 0)
            return null;

        var clampedMs = Math.Min(positionMs, durationMs);
        var idx = Math.Clamp((int)(clampedMs / 1000.0 / intervalSeconds), 0, count - 1);
        var col = idx % cols;
        var row = idx / cols;
        return new SpriteFrameRect(col * thumbWidth, row * thumbHeight, thumbWidth, thumbHeight, idx);
    }

    public static string CacheFilePath(string cacheRoot, string fingerprint)
    {
        var safe = new string((fingerprint ?? "").Where(char.IsLetterOrDigit).Take(64).ToArray());
        if (safe.Length == 0)
            safe = "unknown";
        return Path.Combine(cacheRoot, "thumbnails", $"{safe}.jpg");
    }

    public static string[] BuildFfmpegArgs(
        string inputPath,
        string outputPath,
        int intervalSeconds,
        int columns,
        int rows,
        int thumbWidth = DefaultThumbWidth,
        int thumbHeight = DefaultThumbHeight)
    {
        var fps = $"1/{Math.Max(1, intervalSeconds)}";
        var vf = $"fps={fps},scale={thumbWidth}:{thumbHeight}:force_original_aspect_ratio=decrease," +
                 $"pad={thumbWidth}:{thumbHeight}:(ow-iw)/2:(oh-ih)/2,tile={Math.Max(1, columns)}x{Math.Max(1, rows)}";
        return
        [
            "-v", "error",
            "-y",
            "-i", inputPath,
            "-an", "-sn", "-dn",
            "-vf", vf,
            "-frames:v", "1",
            "-q:v", "5",
            outputPath
        ];
    }

    public static string FormatTimestamp(long ms)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return span.TotalHours >= 1
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:D2}:{2:D2}", (int)span.TotalHours, span.Minutes, span.Seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:D2}", span.Minutes, span.Seconds);
    }
}
