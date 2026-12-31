using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;

namespace SideRow.Desktop;

public sealed class SeekTrack : RangeBase
{
    private static readonly IBrush Track = Brush.Parse("#383838");
    private static readonly IBrush Accent = Brush.Parse("#E59A38");
    private static readonly IBrush Downloaded = Brush.Parse("#79736D");
    private static readonly IBrush BurstMarker = Brush.Parse("#F0C88A");
    private static readonly IBrush PinMarker = Brush.Parse("#4EBA7F");
    private static readonly Pen Notch = new(Brush.Parse("#ADA59B"), 1);
    private const double Inset = 4;
    private IPointer? _drag;
    private long _durationMs;
    private double _downloadFraction;
    private (long Time, string Name)[] _chapters = [];
    private TimelineMarker[] _markers = [];

    static SeekTrack() => AffectsRender<SeekTrack>(ValueProperty, MinimumProperty, MaximumProperty, IsPointerOverProperty);

    public SeekTrack()
    {
        Maximum = 1000;
        Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetShowDelay(this,80);
    }

    public long DurationMs
    {
        get => _durationMs;
        set
        {
            if (_durationMs == value) return;
            _durationMs = value;
            InvalidateVisual();
        }
    }

    public double DownloadFraction
    {
        get => _downloadFraction;
        set
        {
            var fraction = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
            if (_downloadFraction == fraction) return;
            _downloadFraction = fraction;
            InvalidateVisual();
        }
    }

    public (long Time, string Name)[] Chapters
    {
        get => _chapters;
        set
        {
            _chapters = value;
            InvalidateVisual();
        }
    }

    internal TimelineMarker[] Markers
    {
        get => _markers;
        set
        {
            _markers = value ?? [];
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width - 2 * Inset;
        if (width <= 0 || Bounds.Height <= 0) return;
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));

        var height = IsPointerOver || _drag is not null ? 5 : 3;
        var y = (Bounds.Height - height) / 2;
        context.DrawRectangle(Track, null, new Rect(Inset, y, width, height), 1, 1);
        if (DownloadFraction > 0)
            context.DrawRectangle(Downloaded, null, new Rect(Inset, y + height + 2, width * DownloadFraction, 1));

        var position = Maximum > Minimum ? (Value - Minimum) / (Maximum - Minimum) : 0;
        if (position > 0)
            context.DrawRectangle(Accent, null, new Rect(Inset, y, width * position, height), 1, 1);

        if (DurationMs > 0)
        {
            foreach (var chapter in Chapters)
            {
                if (chapter.Time < 0 || chapter.Time > DurationMs) continue;
                var x = Inset + width * chapter.Time / DurationMs;
                context.DrawLine(Notch, new Point(x, y - 3), new Point(x, y));
            }
            foreach (var marker in _markers)
            {
                if (marker.PositionMs < 0 || marker.PositionMs > DurationMs) continue;
                var x = Inset + width * marker.PositionMs / DurationMs;
                var brush = marker.Kind == TimelineMarkerKind.PinnedMoment ? PinMarker : BurstMarker;
                context.DrawRectangle(brush, null, new Rect(x - 2, y - 3, 4, height + 6), 1, 1);
            }
        }

        if (IsPointerOver || _drag is not null)
            context.DrawEllipse(Accent, null, new Point(Inset + width * position, y + height / 2.0), 3.5, 3.5);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _drag = e.Pointer;
        e.Pointer.Capture(this);
        UpdatePointer(e.GetPosition(this).X);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        UpdatePointer(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_drag != e.Pointer) return;
        UpdatePointer(e.GetPosition(this).X);
        _drag = null;
        e.Pointer.Capture(null);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _drag = null;
        InvalidateVisual();
        base.OnPointerCaptureLost(e);
    }

    private void UpdatePointer(double x)
    {
        var width = Bounds.Width - 2 * Inset;
        if (width <= 0) return;
        var fraction = Math.Clamp((x - Inset) / width, 0, 1);
        if (_drag is not null) Value = Minimum + fraction * (Maximum - Minimum);
        if (DurationMs <= 0)
        {
            ToolTip.SetTip(this, null);
            return;
        }

        var time = (long)(DurationMs * fraction);
        var seconds = time / 1000;
        var tooltip = $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
        long chapterTime = -1;
        string? chapterName = null;
        foreach (var chapter in Chapters)
        {
            if (chapter.Time <= chapterTime || chapter.Time > time) continue;
            chapterTime = chapter.Time;
            chapterName = chapter.Name;
        }

        if (!string.IsNullOrWhiteSpace(chapterName)) tooltip += $"  ·  {chapterName}";
        if (ToolTip.GetTip(this) is TextBlock label) label.Text=tooltip;
        else ToolTip.SetTip(this,new TextBlock {Text=tooltip,FontFamily=new FontFamily("Consolas, Menlo, monospace")});
    }
}
