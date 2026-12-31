using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace SideRow.Desktop;

internal enum RemoteCommand
{
    PlayPause,
    Back10,
    Forward10,
    VolumeUp,
    VolumeDown,
    ToggleMute,
    CycleSubtitle
}

/// <summary>
/// Ephemeral, token-authenticated LAN HTTP server providing a lightweight phone remote control.
/// </summary>
internal sealed class LanRemoteServer : IDisposable
{
    public const int DefaultPort = 47821;
    private const int TokenBytes = 16;

    private readonly Func<RemoteCommand, Task> onCommand;
    private readonly byte[] tokenBytes;
    private HttpListener? listener;
    private CancellationTokenSource? cts;

    public string Token { get; }
    public int Port { get; private set; }
    public bool IsRunning => listener?.IsListening == true;

    public LanRemoteServer(Func<RemoteCommand, Task> onCommand)
    {
        this.onCommand = onCommand;
        var raw = RandomNumberGenerator.GetBytes(TokenBytes);
        Token = Convert.ToHexString(raw).ToLowerInvariant();
        tokenBytes = Encoding.UTF8.GetBytes(Token);
    }

    public string BuildAccessUrl(string hostIp) => $"http://{hostIp}:{Port}/?t={Token}";

    public bool VerifyToken(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate) || candidate.Length != Token.Length)
            return false;
        var candidateBytes = Encoding.UTF8.GetBytes(candidate);
        return CryptographicOperations.FixedTimeEquals(candidateBytes, tokenBytes);
    }

    public static bool TryParseCommand(string? action, out RemoteCommand command)
    {
        command = default;
        switch (action)
        {
            case "play-pause": command = RemoteCommand.PlayPause; return true;
            case "back-10": command = RemoteCommand.Back10; return true;
            case "forward-10": command = RemoteCommand.Forward10; return true;
            case "vol-up": command = RemoteCommand.VolumeUp; return true;
            case "vol-down": command = RemoteCommand.VolumeDown; return true;
            case "mute": command = RemoteCommand.ToggleMute; return true;
            case "subtitle": command = RemoteCommand.CycleSubtitle; return true;
            default: return false;
        }
    }

    public static bool IsAllowedPostOrigin(string? origin, string? host, string? secFetchSite)
    {
        if (string.Equals(secFetchSite?.Trim(), "cross-site", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(origin))
            return true;
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var originUri) || string.IsNullOrWhiteSpace(host))
            return false;
        return string.Equals(originUri.Authority, host.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public void Start(int port = DefaultPort, bool loopbackOnly = false)
    {
        if (IsRunning) return;
        Port = port;
        var prefix = loopbackOnly ? $"http://127.0.0.1:{port}/" : $"http://+:{port}/";
        listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex) when (!loopbackOnly && ex.ErrorCode == 5)
        {
            listener.Close();
            listener = null;
            throw new InvalidOperationException(
                $"Cannot bind LAN remote listener on {prefix}. On Windows, reserve the URL ACL or bind loopback-only.",
                ex);
        }
        cts = new CancellationTokenSource();
        _ = AcceptLoopAsync(listener, cts.Token);
    }

    private async Task AcceptLoopAsync(HttpListener http, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && http.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await http.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            _ = HandleRequestAsync(ctx);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        try
        {
            var req = ctx.Request;
            var res = ctx.Response;
            res.Headers["Cache-Control"] = "no-store";
            res.Headers["X-Content-Type-Options"] = "nosniff";

            var headerToken = req.Headers["X-SideRow-Token"];
            var isRootGet = req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/";
            var isCmdPost = req.HttpMethod == "POST" && req.Url?.AbsolutePath == "/cmd";
            var authorized = isRootGet
                ? VerifyToken(headerToken) || VerifyToken(req.QueryString["t"])
                : VerifyToken(headerToken);
            if (!authorized)
            {
                res.StatusCode = (int)HttpStatusCode.Unauthorized;
                res.Close();
                return;
            }

            if (isRootGet)
            {
                var body = Encoding.UTF8.GetBytes(BuildRemoteHtml(Token));
                res.ContentType = "text/html; charset=utf-8";
                res.ContentLength64 = body.Length;
                await res.OutputStream.WriteAsync(body).ConfigureAwait(false);
                res.Close();
                return;
            }

            if (isCmdPost)
            {
                if (!IsAllowedPostOrigin(req.Headers["Origin"], req.Headers["Host"], req.Headers["Sec-Fetch-Site"]))
                {
                    res.StatusCode = (int)HttpStatusCode.Forbidden;
                    res.Close();
                    return;
                }
                var action = req.QueryString["action"];
                if (!TryParseCommand(action, out var command))
                {
                    res.StatusCode = (int)HttpStatusCode.BadRequest;
                    res.Close();
                    return;
                }
                await onCommand(command).ConfigureAwait(false);
                res.StatusCode = (int)HttpStatusCode.NoContent;
                res.Close();
                return;
            }

            res.StatusCode = (int)HttpStatusCode.NotFound;
            res.Close();
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { }
        }
    }

    public static string BuildRemoteHtml(string token) => $$$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8" />
        <meta name="viewport" content="width=device-width,initial-scale=1" />
        <title>SideRow Remote</title>
        <style>
          body{margin:0;padding:24px;background:#141416;color:#ECEEF1;font-family:-apple-system,system-ui,sans-serif}
          .card{max-width:360px;margin:0 auto;background:#1F1F22;border:1px solid #303036;border-radius:12px;padding:18px}
          h1{font-size:16px;margin:0 0 4px}p{font-size:12px;color:#8E94A0;margin:0 0 16px}
          .grid{display:grid;grid-template-columns:repeat(3,1fr);gap:10px}
          button{padding:14px 8px;border-radius:6px;border:1px solid #383838;background:#262626;color:#ECEEF1;font-size:14px}
          button.primary{background:#E59A38;border-color:#E59A38;color:#111;font-weight:600}
          button.wide{grid-column:span 3;margin-top:6px}
        </style>
        </head>
        <body>
        <main class="card">
          <h1>SideRow Remote</h1>
          <p>Local network session connected.</p>
          <div class="grid">
            <button onclick="send('back-10')">-10s</button>
            <button class="primary" onclick="send('play-pause')">Play / Pause</button>
            <button onclick="send('forward-10')">+10s</button>
            <button onclick="send('vol-down')">Vol -</button>
            <button onclick="send('subtitle')">Subtitle</button>
            <button onclick="send('vol-up')">Vol +</button>
            <button class="wide" onclick="send('mute')">Mute / Unmute</button>
          </div>
        </main>
        <script>
        const tok = "{{{token}}}";
        function send(a){fetch('/cmd?action='+encodeURIComponent(a),{method:'POST',headers:{'X-SideRow-Token':tok}});}
        </script>
        </body>
        </html>
        """;

    public void Dispose()
    {
        cts?.Cancel();
        cts?.Dispose();
        cts = null;
        try { listener?.Stop(); } catch { }
        try { listener?.Close(); } catch { }
        listener = null;
    }
}
