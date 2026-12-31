using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private sealed class FloatingReaction(Border visual, long startMs, double startX, double startY, double swaySeed)
    {
        public readonly Border Visual = visual;
        public readonly long StartMs = startMs;
        public readonly double StartX = startX;
        public readonly double StartY = startY;
        public readonly double SwaySeed = swaySeed;
    }

    private readonly ReactionRateLimiter reactionRateLimiter = new();
    private readonly TimelineMarkerStore timelineMarkers = new();
    private readonly List<FloatingReaction> activeReactions = [];
    private readonly DispatcherTimer reactionTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private int reactionSeed;

    private void SetupReactions()
    {
        PopulateReactionButtons();
        reactionTimer.Tick += (_, _) => TickReactions();
        Closed += (_, _) => StopReactions();
    }

    private void PopulateReactionButtons()
    {
        PopulateReactionButtons(OverlayReactionBar, closeOverlay: false);
        PopulateReactionButtons(InspectorReactionBar, closeOverlay: false);
        PopulateReactionButtons(QuickReactionStrip, closeOverlay: false);
    }

    private void PopulateReactionButtons(StackPanel target, bool closeOverlay)
    {
        target.Children.Clear();
        foreach (var emoji in RoomReactions.AllowedEmojis)
        {
            var captured = emoji;
            var btn = new Button
            {
                Content = ReactionIcon.Create(captured, 20),
                Focusable = false,
                Padding = new Thickness(5, 4),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            ToolTip.SetTip(btn, T(ReactionIcon.All[captured].LabelKey));
            AutomationProperties.SetName(btn, T(ReactionIcon.All[captured].LabelKey));
            btn.Click += (_, _) =>
            {
                SendReaction(captured);
                if (closeOverlay) CloseChatInput(restoreFocus: true);
                else RestoreFocus();
            };
            target.Children.Add(btn);
        }
    }

    private void SendReaction(string emoji)
    {
        if (!RoomReactions.IsAllowedEmoji(emoji)) return;
        var now = Now;
        var selfKey = string.IsNullOrEmpty(selfId) ? "self" : selfId;
        if (epoch != "" && !reactionRateLimiter.TryConsume(selfKey, now))
            return;

        var senderName = RoomChat.SanitizeSender(prefs.DisplayName, T(host ? "room.host" : "room.guest"));
        if (epoch != "" && peer != null)
            Send(new Frame("reaction", Hash: identity, At: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Emoji: emoji, Sender: senderName));

        if (loaded && player.Time >= 0)
        {
            timelineMarkers.RecordReaction(player.Time);
            SyncTimelineMarkers();
        }
        SpawnFloatingReaction(emoji, senderName, isRemote: false);
    }

    private void HandleReactionFrame(Frame f)
    {
        if (epoch == "" || !RoomReactions.IsAllowedEmoji(f.Emoji)) return;
        var senderKey = string.IsNullOrEmpty(f.FromId) ? "peer" : f.FromId;
        if (!reactionRateLimiter.TryConsume(senderKey, Now)) return;

        var rosterName = members.FirstOrDefault(m => m.PeerId == f.FromId)?.Name;
        var senderName = RoomChat.SanitizeSender(!string.IsNullOrWhiteSpace(f.Sender) ? f.Sender : rosterName, T(host ? "room.guest" : "room.host"));

        if (host && guests.Count > 1)
        {
            var relay = f with { Sender = senderName, Actor = senderKey };
            foreach (var guestId in guests.Keys)
                if (guestId != senderKey) Send(relay, guestId);
        }

        if (loaded && player.Time >= 0)
        {
            timelineMarkers.RecordReaction(player.Time);
            SyncTimelineMarkers();
        }
        SpawnFloatingReaction(f.Emoji, senderName, isRemote: true);
    }

    private void SyncTimelineMarkers()
    {
        var markers = timelineMarkers.BuildMarkers();
        Bar.Timeline.Markers = Hud.Timeline.Markers = MiniTimeline.Markers = markers;
    }

    private void PinCurrentMoment()
    {
        if (!loaded || player.Time < 0) return;
        var time = Clock(player.Time, Duration >= 3600_000);
        if (!timelineMarkers.PinMoment(player.Time, time)) return;
        SyncTimelineMarkers();
        Notice(Localization.Loc.Instance.Format("player.momentPinned", ("time", time)));
    }

    private void ClearTimelineMarkers()
    {
        timelineMarkers.Clear();
        SyncTimelineMarkers();
        Notice(T("player.markersCleared"));
    }

    private void SpawnFloatingReaction(string emoji, string senderName, bool isRemote)
    {
        if (closed || !loaded || !Video.IsVisible || miniPlayer || !prefs.ShowFloatingReactions) return;
        while (activeReactions.Count >= RoomReactions.MaxConcurrentActive)
        {
            var oldest = activeReactions[0];
            activeReactions.RemoveAt(0);
            ReactionCanvas.Children.Remove(oldest.Visual);
        }

        var showLabel = isRemote && members.Length > 2 && !string.IsNullOrWhiteSpace(senderName);
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(ReactionIcon.Create(emoji, 34));
        if (showLabel)
        {
            stack.Children.Add(new TextBlock
            {
                Text = senderName,
                FontSize = 11,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var bubble = new Border
        {
            Background = Brush.Parse("#80141418"),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(8, 3),
            IsHitTestVisible = false,
            Child = stack
        };

        var width = Math.Max(320, Overlay.Bounds.Width);
        var height = Math.Max(200, Overlay.Bounds.Height);
        var jitter = (reactionSeed++ % 5) * 18.0;
        var isRtl = FlowDirection == FlowDirection.RightToLeft;
        var startX = isRtl ? 20 + jitter : Math.Max(20, width - 92 - jitter);
        var startY = Math.Max(80, height - 110);

        Canvas.SetLeft(bubble, startX);
        Canvas.SetTop(bubble, startY);
        ReactionCanvas.Children.Add(bubble);
        activeReactions.Add(new FloatingReaction(bubble, Now, startX, startY, reactionSeed * 1.1));
        if (!reactionTimer.IsEnabled) reactionTimer.Start();
    }

    private void TickReactions()
    {
        if (closed || activeReactions.Count == 0)
        {
            StopReactions();
            return;
        }
        var now = Now;
        var riseHeight = Math.Clamp(Overlay.Bounds.Height * 0.48, 120, 320);
        for (var i = activeReactions.Count - 1; i >= 0; i--)
        {
            var r = activeReactions[i];
            var t = (now - r.StartMs) / (double)RoomReactions.FloatDurationMs;
            if (t >= 1.0)
            {
                ReactionCanvas.Children.Remove(r.Visual);
                activeReactions.RemoveAt(i);
                continue;
            }
            var eased = 1 - Math.Pow(1 - t, 2);
            var y = r.StartY - eased * riseHeight;
            var x = r.StartX + Math.Sin(t * Math.PI * 2 + r.SwaySeed) * 10;
            Canvas.SetLeft(r.Visual, x);
            Canvas.SetTop(r.Visual, y);
            r.Visual.Opacity = t < 0.15 ? t / 0.15 : t > 0.65 ? Math.Clamp(1.0 - (t - 0.65) / 0.35, 0, 1) : 1.0;
        }
        if (activeReactions.Count == 0) reactionTimer.Stop();
    }

    private void StopReactions()
    {
        reactionTimer.Stop();
        activeReactions.Clear();
        ReactionCanvas.Children.Clear();
    }

    private void RefreshReactionStripVisibility()
    {
        var show = loaded && InRoom && Video.IsVisible && !miniPlayer && !browser.IsVisible &&
                   (FloatingBar.IsVisible || WindowState != WindowState.FullScreen && !minimal);
        QuickReactionStripHost.IsVisible = show;
    }
}
