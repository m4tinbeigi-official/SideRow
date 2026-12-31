using System.Globalization;

namespace SideRow.Desktop;

internal enum MomentClipFormat
{
    Mp4 = 0,
    Gif = 1
}

internal readonly record struct ClipWindow(long StartMs, long DurationMs);

/// <summary>
/// Builds safe FFmpeg commands to export short shareable MP4 or GIF clips from the current scene.
/// </summary>
internal static class MomentClipper
{
    public const long DefaultMp4Ms = 10_000;
    public const long DefaultGifMs = 6_000;
    public const long MinClipMs = 1_000;
    public const long MaxClipMs = 30_000;

    public static ClipWindow ComputeWindow(long currentPositionMs, long mediaDurationMs, long requestedLengthMs)
    {
        var length = Math.Clamp(requestedLengthMs, MinClipMs, MaxClipMs);
        var end = mediaDurationMs > 0
            ? Math.Clamp(currentPositionMs, 0, mediaDurationMs)
            : Math.Max(0, currentPositionMs);
        var start = Math.Max(0, end - length);
        var actualDuration = Math.Max(MinClipMs, end - start);
        if (mediaDurationMs > 0 && start + actualDuration > mediaDurationMs)
            actualDuration = Math.Max(0, mediaDurationMs - start);
        return new ClipWindow(start, actualDuration);
    }

    public static string BuildOutputFileName(string mediaTitle, long startMs, MomentClipFormat format)
    {
        var clean = new string((mediaTitle ?? "clip")
            .Trim()
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ' ? c : '_')
            .Take(48)
            .ToArray())
            .Trim(' ', '_', '.');
        if (clean.Length == 0)
            clean = "clip";
        var seconds = Math.Max(0, startMs / 1000);
        var ext = format == MomentClipFormat.Gif ? "gif" : "mp4";
        return $"{clean}_{seconds}s.{ext}";
    }

    public static string[] BuildFfmpegArgs(
        string inputPath,
        string outputPath,
        ClipWindow window,
        MomentClipFormat format,
        string? subtitlePath = null)
    {
        var startSec = (window.StartMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture);
        var durSec = (window.DurationMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture);

        var subFilter = string.IsNullOrWhiteSpace(subtitlePath)
            ? ""
            : $",subtitles=filename={EscapeFilterPath(subtitlePath)}";

        if (format == MomentClipFormat.Gif)
        {
            var vf = $"fps=12,scale=480:-1:flags=lanczos{subFilter},split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse";
            return
            [
                "-v", "error",
                "-y",
                "-ss", startSec,
                "-i", inputPath,
                "-t", durSec,
                "-an",
                "-vf", vf,
                outputPath
            ];
        }

        var args = new List<string>
        {
            "-v", "error",
            "-y",
            "-ss", startSec,
            "-i", inputPath,
            "-t", durSec,
            "-map", "0:v:0",
            "-map", "0:a:0?"
        };
        if (subFilter.Length > 0)
            args.AddRange(["-vf", subFilter.TrimStart(',')]);
        args.AddRange(
        [
            "-c:v", "libx264",
            "-preset", "fast",
            "-crf", "23",
            "-c:a", "aac",
            "-b:a", "128k",
            "-movflags", "+faststart",
            outputPath
        ]);
        return [.. args];
    }

    public static string EscapeFilterPath(string path)
    {
        if (path.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new ArgumentException("Subtitle path cannot contain control characters.", nameof(path));

        // Escape both FFmpeg filter option syntax (:, ') and filtergraph syntax (\, ', :, ,, ;, [, ]).
        var normalized = path.Replace("\\", "/", StringComparison.Ordinal)
            .Replace(":", "\\:", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal);
        return normalized
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal)
            .Replace(":", "\\:", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal);
    }
}
