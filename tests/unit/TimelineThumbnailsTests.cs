namespace SideRow.Desktop.Tests;

public class TimelineThumbnailsTests
{
    [Fact]
    public void Computes_bounded_grid_and_frame_rectangles()
    {
        var twoHoursMs = 2L * 60 * 60 * 1000;
        var interval = TimelineThumbnails.ComputeIntervalSeconds(twoHoursMs);
        var (count, cols, rows) = TimelineThumbnails.ComputeGrid(twoHoursMs, interval);
        Assert.InRange(count, 1, TimelineThumbnails.MaxThumbs);
        Assert.Equal(10, cols);
        Assert.Equal((int)Math.Ceiling(count / 10.0), rows);

        var rect = TimelineThumbnails.FrameRectForTime(interval * 11_000L, twoHoursMs, interval);
        Assert.NotNull(rect);
        Assert.Equal(11, rect!.Value.Index);
        Assert.Equal(160, rect.Value.X);
        Assert.Equal(90, rect.Value.Y);
    }

    [Fact]
    public void Cache_path_sanitizes_fingerprint_and_builds_safe_ffmpeg_args()
    {
        var path = TimelineThumbnails.CacheFilePath("/tmp/cache", "../../abc-123!");
        Assert.EndsWith(Path.Combine("thumbnails", "abc123.jpg"), path);

        var args = TimelineThumbnails.BuildFfmpegArgs("/in.mkv", path, 10, 10, 5);
        Assert.Contains("fps=1/10,scale=160:90:force_original_aspect_ratio=decrease,pad=160:90:(ow-iw)/2:(oh-ih)/2,tile=10x5", args);
        Assert.Contains("-an", args);
    }
}
