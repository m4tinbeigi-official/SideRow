using SideRow.Desktop;

namespace SideRow.Desktop.Tests;

public class IntermissionTests
{
    [Fact]
    public void Start_extend_and_expire_respect_auto_resume_flag()
    {
        var tracker = new IntermissionTracker();
        Assert.True(tracker.Start("host", 120_000, wasPlaying: true, nowMonoMs: 1_000, nowUtcMs: 50_000));
        Assert.Equal("02:00", IntermissionTracker.FormatCountdown(tracker.RemainingMs(1_000)));

        Assert.True(tracker.Extend(60_000, nowMonoMs: 31_000, nowUtcMs: 80_000));
        Assert.Equal(150_000, tracker.RemainingMs(31_000));
        Assert.False(tracker.CheckExpired(180_999).Expired);

        var done = tracker.CheckExpired(181_000);
        Assert.True(done.Expired);
        Assert.True(done.ShouldAutoResume);
        Assert.False(tracker.Active);
    }

    [Fact]
    public void Manual_pause_suppresses_auto_resume_and_clamps_duration()
    {
        var tracker = new IntermissionTracker();
        Assert.True(tracker.Start("host", 5_000, wasPlaying: true, nowMonoMs: 0, nowUtcMs: 0));
        Assert.Equal(IntermissionTracker.MinDurationMs, tracker.DurationMs);

        tracker.SuppressAutoResume();
        var done = tracker.CheckExpired(IntermissionTracker.MinDurationMs);
        Assert.True(done.Expired);
        Assert.False(done.ShouldAutoResume);
    }

    [Fact]
    public void Payload_roundtrips_and_rejects_malformed_values()
    {
        var tracker = new IntermissionTracker();
        tracker.Start("host", 300_000, wasPlaying: true, nowMonoMs: 0, nowUtcMs: 1_700_000_000_000);
        var encoded = tracker.SerializePayload("start");
        Assert.True(IntermissionTracker.TryParsePayload(encoded, out var parsed));
        Assert.Equal("start", parsed.Action);
        Assert.Equal(300_000, parsed.DurationMs);
        Assert.True(parsed.ResumeOnEnd);

        Assert.False(IntermissionTracker.TryParsePayload("bogus|100|200|1", out _));
        Assert.False(IntermissionTracker.TryParsePayload("start|-1|200|1", out _));
        Assert.False(IntermissionTracker.TryParsePayload("start|100|200|9", out _));
    }
}
