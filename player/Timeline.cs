using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace CsHighlights.Player;

public sealed class Timeline : FrameworkElement
{
    private const double Pad = 6;
    private static readonly Brush Track = Solid(0x45474e), Played = Solid(0x63dfcd),
        Kill = Solid(0xff596b), Split = Solid(0xe4e5ea), Outline = Solid(0x1b1c22);
    private static Brush Solid(uint rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private readonly ToolTip hint = new()
    {
        Placement = PlacementMode.Relative, VerticalOffset = -34, IsHitTestVisible = false,
        Background = Solid(0x0b0c10), Foreground = Brushes.White, BorderBrush = Track,
        Padding = new Thickness(10, 5, 10, 5), FontSize = 12
    };
    private Movie? movie;
    private DrawingGroup? markers;
    private double duration, position, lastSeek;
    private long nextSeek;
    private double Span => Math.Max(0, ActualWidth - 2 * Pad);
    public event Action<double>? Seek;

    public Timeline()
    {
        Height = 20;
        Focusable = true;
        Cursor = Cursors.Hand;
        AutomationProperties.SetName(this, "播放进度，左右方向键快退或快进 5 秒");
        hint.PlacementTarget = this;
        SizeChanged += (_, _) => { markers = null; InvalidateVisual(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) hint.IsOpen = false; };
    }

    internal void SetMovie(Movie? movie)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        hint.IsOpen = false;
        this.movie = movie;
        markers = null;
        position = 0;
        duration = movie is { Fps: > 0 } ? movie.TotalFrames / (double)movie.Fps : 0;
        InvalidateVisual();
    }

    public void Update(double positionSeconds, double durationSeconds)
    {
        if (IsMouseCaptured) return;
        double length = double.IsFinite(durationSeconds) ? Math.Max(0, durationSeconds) : 0;
        double at = double.IsFinite(positionSeconds) ? Math.Clamp(positionSeconds, 0, length) : 0;
        if (position == at && duration == length) return;
        position = at;
        duration = length;
        if (length == 0) hint.IsOpen = false;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        double y = ActualHeight / 2;
        double progress = duration > 0 ? Span * position / duration : 0;
        dc.DrawRoundedRectangle(Track, null, new Rect(Pad, y - 2.5, Span, 5), 2.5, 2.5);
        if (progress > 0)
            dc.DrawRoundedRectangle(Played, null, new Rect(Pad, y - 2.5, progress, 5), 2.5, 2.5);
        if (movie is { TotalFrames: > 0 })
            dc.DrawDrawing(markers ??= DrawMarkers(movie, y));
        if (duration > 0)
            dc.DrawEllipse(Played, null, new Point(Pad + progress, y), Pad, Pad);
    }

    // Markers only change when loading a different movie or resizing the track.
    private DrawingGroup DrawMarkers(Movie item, double y)
    {
        var drawing = new DrawingGroup();
        double scale = Span / item.TotalFrames;
        using (var dc = drawing.Open())
        {
            foreach (var chapter in item.Rounds)
            {
                if (chapter.StartFrame > 0)
                {
                    double x = Pad + chapter.StartFrame * scale;
                    dc.DrawRectangle(Outline, null, new Rect(x - 3.5, y - 8.5, 7, 17));
                    dc.DrawRectangle(Split, null, new Rect(x - 1.5, y - 6.5, 3, 13));
                }
                foreach (int frame in chapter.KillFrames)
                {
                    var point = new Point(Pad + frame * scale, y);
                    dc.DrawEllipse(Outline, null, point, 4.5, 4.5);
                    dc.DrawEllipse(Kill, null, point, 3.5, 3.5);
                }
            }
        }
        drawing.Freeze();
        return drawing;
    }

    private double At(double x) => duration * Math.Clamp((x - Pad) / Span, 0, 1);

    private void Preview(double x, double at)
    {
        string label = $"{(int)(at / 60):00}:{(int)(at % 60):00}";
        if (movie is { TotalFrames: > 0 })
        {
            double frame = at / duration * movie.TotalFrames;
            var chapter = Array.FindLast(movie.Rounds, c => c.StartFrame <= frame);
            if (chapter != null)
            {
                label += $" · 第 {chapter.Round} 回合";
                if (chapter.KillFrames.Any(k => Math.Abs(k - frame) * Span <= 6 * movie.TotalFrames))
                    label += " · 击杀";
            }
        }
        if (!label.Equals(hint.Content))
        {
            hint.Content = label;
            hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }
        double width = hint.DesiredSize.Width;
        hint.HorizontalOffset = Math.Clamp(x - width / 2, 0, Math.Max(0, ActualWidth - width));
        hint.IsOpen = true;
    }

    private void Request(double at, bool dragging = false)
    {
        position = at;
        InvalidateVisual();
        // The thumb follows every move, without asking the decoder to seek on every pixel.
        long now = Environment.TickCount64;
        if (dragging && (now < nextSeek || at == lastSeek)) return;
        nextSeek = now + 65;
        lastSeek = at;
        Seek?.Invoke(at);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (duration <= 0 || Span <= 0) return;
        Focus();
        CaptureMouse();
        Request(At(e.GetPosition(this).X));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (duration <= 0 || Span <= 0) return;
        double x = e.GetPosition(this).X, at = At(x);
        Preview(x, at);
        if (IsMouseCaptured) Request(at, dragging: true);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        double at = Span > 0 ? At(e.GetPosition(this).X) : position;
        ReleaseMouseCapture();
        if (at != lastSeek || at != position) Request(at);
        if (!IsMouseOver) hint.IsOpen = false;
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e) => hint.IsOpen = false;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (duration <= 0 || e.Key is not (Key.Left or Key.Right)) return;
        Request(Math.Clamp(position + (e.Key == Key.Left ? -5 : 5), 0, duration));
        e.Handled = true;
    }
}
