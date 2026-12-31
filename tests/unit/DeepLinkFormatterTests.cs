using SideRow.Desktop;

namespace SideRow.Desktop.Tests;

public class DeepLinkFormatterTests
{
    [Fact]
    public void BuildJoinUri_roundtrips_through_TryParse()
    {
        var uri = DeepLink.BuildJoinUri("ABCD-EFGH-JKLM");
        Assert.Equal("siderow://join?code=ABCD-EFGH-JKLM", uri);
        Assert.True(DeepLink.TryParse(uri, out var parsed));
        Assert.Equal(DeepLinkKind.Join, parsed!.Kind);
        Assert.Equal("ABCD-EFGH-JKLM", parsed.RoomCode);
    }

    [Fact]
    public void BuildPlayUri_includes_sanitized_title_and_room()
    {
        var uri = DeepLink.BuildPlayUri("https://example.com/watch?v=123", "Sample Video", "ABCD-EFGH-JKLM");
        Assert.NotNull(uri);
        Assert.True(DeepLink.TryParse(uri, out var parsed));
        Assert.Equal(DeepLinkKind.Play, parsed!.Kind);
        Assert.Equal("https://example.com/watch?v=123", parsed.Url);
        Assert.Equal("Sample Video", parsed.Title);
        Assert.Equal("ABCD-EFGH-JKLM", parsed.RoomCode);
    }

    [Fact]
    public void BuildJoinUri_rejects_whitespace_and_control_characters()
    {
        Assert.Null(DeepLink.BuildJoinUri("ABCD EFGH"));
        Assert.Null(DeepLink.BuildJoinUri("ABCD\nEFGH"));
        Assert.Null(DeepLink.BuildJoinUri("   "));
    }
}
