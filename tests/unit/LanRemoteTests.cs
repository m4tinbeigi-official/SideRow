using System.Net;
using System.Net.Sockets;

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

    [Fact]
    public void Post_origin_validation_blocks_cross_origin_and_cross_site_requests()
    {
        Assert.True(LanRemoteServer.IsAllowedPostOrigin(null, "127.0.0.1:47821", null));
        Assert.True(LanRemoteServer.IsAllowedPostOrigin("http://127.0.0.1:47821", "127.0.0.1:47821", "same-origin"));
        Assert.False(LanRemoteServer.IsAllowedPostOrigin("https://evil.example", "127.0.0.1:47821", "same-origin"));
        Assert.False(LanRemoteServer.IsAllowedPostOrigin("http://127.0.0.1:47821", "127.0.0.1:47821", "cross-site"));
        Assert.False(LanRemoteServer.IsAllowedPostOrigin("not-a-uri", "127.0.0.1:47821", null));
    }

    [Fact]
    public async Task Post_cmd_requires_header_token_and_matching_origin()
    {
        var received = new List<RemoteCommand>();
        using var server = new LanRemoteServer(cmd => { received.Add(cmd); return Task.CompletedTask; });
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        server.Start(port, loopbackOnly: true);

        using var http = new HttpClient();
        var rootRes = await http.GetAsync($"http://127.0.0.1:{port}/?t={server.Token}");
        Assert.Equal(HttpStatusCode.OK, rootRes.StatusCode);

        var queryPost = await http.PostAsync($"http://127.0.0.1:{port}/cmd?action=play-pause&t={server.Token}", null);
        Assert.Equal(HttpStatusCode.Unauthorized, queryPost.StatusCode);

        using (var badOriginReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/cmd?action=play-pause"))
        {
            badOriginReq.Headers.Add("X-SideRow-Token", server.Token);
            badOriginReq.Headers.Add("Origin", "https://evil.example");
            var badOriginRes = await http.SendAsync(badOriginReq);
            Assert.Equal(HttpStatusCode.Forbidden, badOriginRes.StatusCode);
        }

        using (var okReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/cmd?action=play-pause"))
        {
            okReq.Headers.Add("X-SideRow-Token", server.Token);
            okReq.Headers.Add("Origin", $"http://127.0.0.1:{port}");
            okReq.Headers.Add("Sec-Fetch-Site", "same-origin");
            var okRes = await http.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.NoContent, okRes.StatusCode);
        }

        Assert.Equal([RemoteCommand.PlayPause], received);
    }
}
