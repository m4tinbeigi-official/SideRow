namespace SideRow.Desktop.Tests;

public class IntroDetectorTests
{
    [Fact]
    public void Finds_shared_opening_shifted_by_cold_open_length()
    {
        var seed = 42;
        sbyte Next()
        {
            seed = unchecked(seed * 1_664_525 + 1_013_904_223);
            return (sbyte)((seed >> 16) % 100 - 50);
        }

        // 30 s shared intro (150 frames at 200 ms step).
        var intro = Enumerable.Range(0, 150).Select(_ => Next()).ToArray();
        var epA = Enumerable.Range(0, 60).Select(_ => Next())
            .Concat(intro)
            .Concat(Enumerable.Range(0, 120).Select(_ => Next()))
            .ToArray();
        var epB = Enumerable.Range(0, 140).Select(_ => Next())
            .Concat(intro)
            .Concat(Enumerable.Range(0, 120).Select(_ => Next()))
            .ToArray();

        var found = IntroDetector.FindSharedIntro(epA, epB);
        Assert.NotNull(found);
        Assert.InRange(found!.StartMs, 11_000, 13_000);
        Assert.InRange(found.EndMs, 41_000, 43_000);
        Assert.True(found.Confidence >= IntroDetector.MinMatchRatio);
    }

    [Fact]
    public void Returns_null_when_episodes_are_too_short()
    {
        var shortEnv = new sbyte[10];
        Assert.Null(IntroDetector.FindSharedIntro(shortEnv, shortEnv));
    }
}
