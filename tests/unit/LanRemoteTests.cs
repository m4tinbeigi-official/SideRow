namespace SideRow.Desktop.Tests;

public class LanRemoteTests
{
    [Fact]
    public void Token_verification_is_exact_and_rejects_bad_values()
    {
        using var server = new LanRemoteServer(_ => Task.CompletedTask);
        Assert.Equal(32, server.Token.Length);
        Assert.True(server.VerifyToken(server.Token));
        Assert.False(server.VerifyToken(""));
        Assert.False(server.VerifyToken(server.Token[..^1] + (server.Token[^1] == '0' ? "1" : "0")));
    }

    [Fact]
    public void Command_allowlist_maps_only_known_actions()
    {
        Assert.True(LanRemoteServer.TryParseCommand("play-pause", out var cmd));
        Assert.Equal(RemoteCommand.PlayPause, cmd);
        Assert.True(LanRemoteServer.TryParseCommand("subtitle", out _));
        Assert.False(LanRemoteServer.TryParseCommand("exec-shell", out _));
    }

    [Fact]
    public void Remote_html_embeds_token_and_expected_controls()
    {
        var html = LanRemoteServer.BuildRemoteHtml("deadbeef");
        Assert.Contains("SideRow Remote", html);
        Assert.Contains("X-SideRow-Token", html);
        Assert.Contains("deadbeef", html);
    }
}
