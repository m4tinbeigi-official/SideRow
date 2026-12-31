using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private readonly IntermissionTracker intermission = new();
    private string lastIntermissionClock = "";

    private void SetupIntermission()
    {
        IntermissionResumeButton.Click += (_, _) =>
        {
            CancelIntermission(broadcast: true, resumeNow: true);
            RestoreFocus();
        };
        IntermissionExtendButton.Click += (_, _) =>
        {
            ExtendIntermission(60_000);
            RestoreFocus();
        };
    }

    private void StartIntermission(long durationMs = IntermissionTracker.DefaultDurationMs)
    {
        if (!host || epoch == "") return;
        var wasPlaying = loaded && player.IsPlaying;
        var nowUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!intermission.Start(selfId, durationMs, wasPlaying, Now, nowUtc)) return;

        if (wasPlaying)
            Intent("pause");

        Send(new Frame("intermission", Hash: identity, Text: intermission.SerializePayload("start")));
        lastIntermissionClock = "";
        RefreshIntermissionBanner();
        Notice(T("room.intermissionStarted"));
    }

    private void ExtendIntermission(long extraMs)
    {
        if (!host || epoch == "" || !intermission.Active) return;
        var nowUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!intermission.Extend(extraMs, Now, nowUtc)) return;
        Send(new Frame("intermission", Hash: identity, Text: intermission.SerializePayload("extend")));
        lastIntermissionClock = "";
        RefreshIntermissionBanner();
    }

    private void CancelIntermission(bool broadcast, bool resumeNow)
    {
        var wasActive = intermission.Active;
        intermission.Cancel();
        lastIntermissionClock = "";
        RefreshIntermissionBanner();
        if (broadcast && wasActive && host && epoch != "")
        {
            Send(new Frame("intermission", Hash: identity, Text: "cancel|0|0|0"));
            if (resumeNow && loaded && !player.IsPlaying)
                Intent("play");
        }
    }

    private void ResetIntermissionState()
    {
        intermission.Cancel();
        lastIntermissionClock = "";
        RefreshIntermissionBanner();
    }

    private void HandleIntermissionFrame(Frame f)
    {
        if (host || f.Origin != "host" || epoch == "") return;
        if (!IntermissionTracker.TryParsePayload(f.Text, out var payload)) return;

        switch (payload.Action)
        {
            case "start":
            case "extend":
                var nowUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var remaining = payload.ExpiresAtUtcMs > nowUtc
                    ? Math.Clamp(payload.ExpiresAtUtcMs - nowUtc, IntermissionTracker.MinDurationMs, IntermissionTracker.MaxDurationMs)
                    : payload.DurationMs;
                intermission.Start("host", remaining, payload.ResumeOnEnd, Now, nowUtc);
                lastIntermissionClock = "";
                RefreshIntermissionBanner();
                break;

            case "cancel":
            case "resume":
                ResetIntermissionState();
                break;
        }
    }

    private void TickIntermission()
    {
        if (!intermission.Active) return;
        var now = Now;
        var expiry = intermission.CheckExpired(now);
        if (expiry.Expired)
        {
            lastIntermissionClock = "";
            RefreshIntermissionBanner();
            if (host && expiry.ShouldAutoResume && epoch != "" && loaded && !player.IsPlaying)
                Intent("play");
            return;
        }
        RefreshIntermissionBanner();
    }

    private void RefreshIntermissionBanner()
    {
        var show = intermission.Active && epoch != "" && !miniPlayer;
        IntermissionBanner.IsVisible = show;
        if (!show) return;

        var clock = IntermissionTracker.FormatCountdown(intermission.RemainingMs(Now));
        if (clock != lastIntermissionClock)
        {
            lastIntermissionClock = clock;
            IntermissionCountdownText.Text = clock;
        }
        IntermissionResumeButton.IsVisible = host;
        IntermissionExtendButton.IsVisible = host;
    }
}
