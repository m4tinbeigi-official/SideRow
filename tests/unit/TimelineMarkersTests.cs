using SideRow.Desktop;

namespace SideRow.Desktop.Tests;

public class TimelineMarkersTests
{
    [Fact]
    public void Buckets_reactions_and_promotes_only_peaks_above_threshold()
    {
        var store = new TimelineMarkerStore();
        store.RecordReaction(12_000);
        store.RecordReaction(15_000);
        Assert.Empty(store.BuildMarkers());

        store.RecordReaction(19_000);
        var markers = store.BuildMarkers();
        Assert.Single(markers);
        Assert.Equal(TimelineMarkerKind.ReactionBurst, markers[0].Kind);
        Assert.Equal(10_000, markers[0].PositionMs);
        Assert.Equal(3, markers[0].Count);
    }

    [Fact]
    public void Pin_remove_and_json_roundtrip_preserve_markers()
    {
        var store = new TimelineMarkerStore();
        Assert.True(store.PinMoment(42_150, "Plot\ntwist"));
        store.RecordReaction(120_000);
        store.RecordReaction(121_000);
        store.RecordReaction(125_000);

        var json = store.ExportJson();
        var restored = new TimelineMarkerStore();
        Assert.Equal(2, restored.ImportJson(json));
        var markers = restored.BuildMarkers();
        Assert.Equal(2, markers.Length);
        Assert.Equal("Plottwist", markers[0].Label);

        Assert.True(restored.RemovePinNear(42_500));
        Assert.Single(restored.BuildMarkers());
        Assert.Equal(0, restored.ImportJson("not-json"));
    }
}
