namespace SideRow.Desktop.Tests;

public class MomentClipperTests
{
    [Fact]
    public void Computes_clamped_window_near_start_and_end()
    {
        var start = MomentClipper.ComputeWindow(3_000, 120_000, 10_000);
        Assert.Equal(0, start.StartMs);
        Assert.Equal(3_000, start.DurationMs);

        var mid = MomentClipper.ComputeWindow(45_000, 120_000, 10_000);
        Assert.Equal(35_000, mid.StartMs);
        Assert.Equal(10_000, mid.DurationMs);
    }

    [Fact]
    public void Sanitizes_output_name_and_builds_gif_and_mp4_commands()
    {
        var name = MomentClipper.BuildOutputFileName("Film: Part/1?", 42_500, MomentClipFormat.Gif);
        Assert.Equal("Film_ Part_1_42s.gif", name);

        var gifArgs = MomentClipper.BuildFfmpegArgs("/m.mkv", "/out.gif", new(10_000, 6_000), MomentClipFormat.Gif);
        Assert.Contains("-an", gifArgs);
        Assert.Contains(gifArgs, a => a.Contains("palettegen"));

        var mp4Args = MomentClipper.BuildFfmpegArgs("/m.mkv", "/out.mp4", new(10_000, 10_000), MomentClipFormat.Mp4, "/sub's:1,[test];x.srt");
        Assert.Contains("+faststart", mp4Args);
        Assert.Contains(mp4Args, a => a == @"subtitles=filename=/sub\\\'s\\\:1\,\[test\]\;x.srt");
        Assert.Throws<ArgumentException>(() => MomentClipper.EscapeFilterPath("/sub\n.srt"));
        Assert.Throws<ArgumentException>(() => MomentClipper.EscapeFilterPath("/sub\0.srt"));
    }
}
