namespace SideRow.Desktop.Tests;

public class TimelineSyncTests
{
    private readonly TimelineSync sync = new();

    // Feeds one sample with exactly this round trip and clock offset:
    // 10 ms of host processing, the rest split around the offset.
    private void Sample(long rtt, long offset)
    {
        const long t0 = 100_000;
        var t1 = t0 + offset + rtt / 2;
        sync.Observe(t0, t1, t1 + 10, t0 + rtt + 10);
    }

    [Fact]
    public void One_sample_sets_offset_and_ping()
    {
        Sample(rtt: 100, offset: 50);
        Assert.Equal(50, sync.Offset);
        Assert.Equal(100, sync.Ping);
    }

    [Fact]
    public void Two_samples_are_both_averaged()
    {
        Sample(rtt: 100, offset: 0);
        Sample(rtt: 300, offset: 90);
        Assert.Equal(45, sync.Offset);
        Assert.Equal(200, sync.Ping);
    }

    [Fact]
    public void Only_the_three_fastest_samples_count()
    {
        Sample(rtt: 500, offset: 500);
        Sample(rtt: 100, offset: 10);
        Sample(rtt: 400, offset: 400);
        Sample(rtt: 200, offset: 20);
        Sample(rtt: 300, offset: 30);
        Assert.Equal(20, sync.Offset);
        Assert.Equal(200, sync.Ping);
    }

    [Fact]
    public void All_eight_samples_are_considered()
    {
        for (var i = 1; i <= 7; i++)
            Sample(rtt: 100 + i, offset: 0);
        Sample(rtt: 50, offset: 90);
        Assert.Equal(30, sync.Offset);
        Assert.Equal((50 + 101 + 102) / 3, sync.Ping);
    }

    [Fact]
    public void The_ninth_sample_evicts_the_oldest()
    {
        Sample(rtt: 10, offset: 300);
        for (var i = 0; i < 7; i++)
            Sample(rtt: 100, offset: 0);
        Assert.Equal(100, sync.Offset);

        Sample(rtt: 100, offset: 0);
        Assert.Equal(0, sync.Offset);
        Assert.Equal(100, sync.Ping);
    }

    [Fact]
    public void Only_the_last_eight_samples_survive_many_wraps()
    {
        for (var i = 0; i < 12; i++)
            Sample(rtt: 10, offset: 900);
        for (var i = 0; i < 8; i++)
            Sample(rtt: 200, offset: 40);
        Assert.Equal(40, sync.Offset);
        Assert.Equal(200, sync.Ping);
    }

    [Fact]
    public void Equal_rtts_keep_the_older_samples()
    {
        Sample(rtt: 100, offset: 0);
        Sample(rtt: 100, offset: 30);
        Sample(rtt: 100, offset: 60);
        Sample(rtt: 100, offset: 90);
        Assert.Equal(30, sync.Offset);
    }

    [Fact]
    public void Equal_rtts_keep_the_older_samples_after_the_ring_wraps()
    {
        // Five fillers push the tied samples across the end of the ring, so
        // the newest tied sample sits in an earlier slot than the oldest.
        for (var i = 0; i < 5; i++)
            Sample(rtt: 900, offset: 999);
        Sample(rtt: 100, offset: 0);
        Sample(rtt: 100, offset: 30);
        Sample(rtt: 100, offset: 60);
        Sample(rtt: 100, offset: 90);
        for (var i = 0; i < 4; i++)
            Sample(rtt: 500, offset: 0);
        Assert.Equal(30, sync.Offset);
        Assert.Equal(100, sync.Ping);
    }

    [Theory]
    [InlineData(-1, 100, 110, 200)] // t0 before zero
    [InlineData(200, 100, 110, 100)] // t0 after t3
    [InlineData(100, -1, 110, 200)] // t1 before zero
    [InlineData(100, 200, 150, 300)] // t2 before t1
    [InlineData(100, 100, 300, 200)] // host processing longer than the round trip
    [InlineData(0, 2000, 2010, 4011)] // round trip over 4000 ms
    public void Invalid_samples_are_ignored(long t0, long t1, long t2, long t3)
    {
        Sample(rtt: 100, offset: 50);
        sync.Observe(t0, t1, t2, t3);
        Assert.Equal(50, sync.Offset);
        Assert.Equal(100, sync.Ping);
    }

    [Fact]
    public void Boundary_round_trips_are_accepted()
    {
        Sample(rtt: 0, offset: 10);
        Assert.Equal(10, sync.Offset);
        Assert.Equal(0, sync.Ping);

        var fresh = new TimelineSync();
        fresh.Observe(0, 2000, 2010, 4010);
        Assert.Equal(4000, fresh.Ping);
    }

    [Theory]
    [InlineData(199, false, 1.0)]
    [InlineData(200, false, 1.03)]
    [InlineData(-200, false, 0.97)]
    [InlineData(79, true, 1.0)]
    [InlineData(80, true, 1.03)]
    [InlineData(-80, true, 0.97)]
    public void Correction_is_unchanged(long error, bool adjusting, double expected) =>
        Assert.Equal(expected, TimelineSync.Correction(error, adjusting));
}
