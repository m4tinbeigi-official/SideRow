namespace SideRow.Desktop.Tests;

public class LaserPointerTests
{
    [Fact]
    public void Clamps_coordinates_rejects_non_finite_and_rate_limits()
    {
        var tracker = new LaserPointerTracker();
        Assert.False(tracker.TryAdd("p1", "Maya", double.NaN, 0.5, 1_000));
        Assert.False(tracker.TryAdd("p1", "Maya", 0.5, double.PositiveInfinity, 1_000));

        Assert.True(tracker.TryAdd("p1", "Maya", 1.8, -0.2, 1_000));
        var sample = Assert.Single(tracker.PruneAndSnapshot(1_000));
        Assert.Equal(1.0, sample.NormX);
        Assert.Equal(0.0, sample.NormY);

        // Throttled inside MinSendIntervalMs.
        Assert.False(tracker.TryAdd("p1", "Maya", 0.4, 0.4, 1_010));
        Assert.True(tracker.TryAdd("p1", "Maya", 0.4, 0.4, 1_000 + LaserPointerTracker.MinSendIntervalMs));
    }

    [Fact]
    public void Fades_and_expires_after_duration()
    {
        var tracker = new LaserPointerTracker();
        Assert.True(tracker.TryAdd("p1", "Daniel", 0.25, 0.75, 500));
        var sample = Assert.Single(tracker.PruneAndSnapshot(500));
        Assert.Equal(1.0, LaserPointerTracker.Opacity(sample, 500));
        Assert.InRange(LaserPointerTracker.Opacity(sample, 500 + LaserPointerTracker.FadeDurationMs / 2), 0.24, 0.26);
        Assert.Empty(tracker.PruneAndSnapshot(500 + LaserPointerTracker.FadeDurationMs));
    }

    [Fact]
    public void Coords_roundtrip_and_reject_out_of_range()
    {
        var encoded = LaserPointerTracker.SerializeCoords(0.2612, 0.3845);
        Assert.True(LaserPointerTracker.TryParseCoords(encoded, out var x, out var y));
        Assert.InRange(x, 0.261, 0.262);
        Assert.InRange(y, 0.384, 0.385);
        Assert.False(LaserPointerTracker.TryParseCoords("1.2,0.5", out _, out _));
        Assert.False(LaserPointerTracker.TryParseCoords("bad", out _, out _));
    }
}
