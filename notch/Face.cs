using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace CsHighlights.Notch;

internal static class Face
{
    public const int Width = 282, Height = 40;
    public static readonly Rectangle Switch = new(211, 0, 59, 38);
    public static bool IsOff(NotchState state) => state is NotchState.Off or NotchState.OffOnce;

    private static string Label(NotchState state) => state switch
    {
        NotchState.Ready => "集锦待命",
        NotchState.Recording => "集锦录制中",
        NotchState.Starting => "录制启动中",
        NotchState.Unavailable => "录制不可用",
        NotchState.Off => "集锦已关闭",
        NotchState.OffOnce => "已临时关闭",
        NotchState.Waiting => "等待游戏数据",
        _ => "录制无响应"
    };

    private static Color Accent(NotchState state) => state switch
    {
        NotchState.Ready => Color.FromArgb(68, 230, 184),
        NotchState.Recording => Color.FromArgb(255, 78, 88),
        NotchState.Off or NotchState.OffOnce => Color.FromArgb(153, 163, 174),
        _ => Color.FromArgb(255, 187, 72)
    };

    private static GraphicsPath Shape(int width, int height, float lip, float radius)
    {
        var path = new GraphicsPath();
        float bottom = height - 1f, side = width - lip;
        path.AddBezier(0, -0.5f, lip * .7f, 0, lip, lip * .3f, lip, lip);
        path.AddLine(lip, lip, lip, bottom - radius);
        path.AddArc(lip, bottom - radius * 2, radius * 2, radius * 2, 180, -90);
        path.AddArc(side - radius * 2, bottom - radius * 2, radius * 2, radius * 2, 90, -90);
        path.AddLine(side, bottom - radius, side, lip);
        path.AddBezier(side, lip, side, lip * .3f, width - lip * .7f, 0, width, -.5f);
        path.CloseFigure();
        return path;
    }

    private static void Pill(Graphics g, Color color, float x, float y, float width, float height)
    {
        using var path = new GraphicsPath();
        path.AddArc(x, y, height, height, 90, 180);
        path.AddArc(x + width - height, y, height, height, 270, 180);
        path.CloseFigure();
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    public static Bitmap Paint(NotchState state, float scale, bool open, bool shortcut, bool hover)
    {
        int w = open ? Width : 72, h = open ? Height : 9;
        var bmp = new Bitmap((int)Math.Ceiling(w * scale), (int)Math.Ceiling(h * scale), PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.ScaleTransform(scale, scale);
        using var outline = Shape(w, h, open ? 10 : 3, open ? 17 : 5);
        using var bg = new LinearGradientBrush(new Point(0, 0), new Point(0, h),
            Color.FromArgb(249, 12, 15, 20), Color.FromArgb(249, 23, 27, 34));
        using var edge = new Pen(Color.FromArgb(90, 121, 135, 148), .85f);
        g.FillPath(bg, outline);
        g.DrawPath(edge, outline);
        Color accent = Accent(state);
        if (!open)
        {
            Pill(g, accent, 16, 2, 40, 3.5f);
            return bmp;
        }

        using var glow = new SolidBrush(Color.FromArgb(39, accent));
        using var dot = new SolidBrush(accent);
        g.FillEllipse(glow, 21, 10, 17, 17);
        g.FillEllipse(dot, 25, 14, 9, 9);
        using var label = new Font("Microsoft YaHei UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        using var sub = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var muted = new SolidBrush(Color.FromArgb(178, 188, 202));
        using var format = new StringFormat(StringFormat.GenericTypographic)
            { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
        g.DrawString(Label(state), label, Brushes.White, new PointF(44, 18.5f), format);
        format.Alignment = StringAlignment.Center;
        if (shortcut)
            g.DrawString("Ctrl + Alt + F9", sub, muted, new PointF(173, 18.5f), format);
        else
            g.DrawString("3K+", sub, muted, new PointF(173, 18.5f), format);

        bool on = !IsOff(state);
        bool disabled = state == NotchState.Disconnected;
        var track = on && !disabled ? (hover ? Color.FromArgb(99, 250, 207) : Accent(NotchState.Ready))
            : Color.FromArgb(hover ? 99 : 76, 87, 103);
        Pill(g, track, 221, 8, 39, 21);
        using var knob = new SolidBrush(disabled ? Color.Gray : on ? Color.FromArgb(12, 27, 26) : Color.White);
        g.FillEllipse(knob, disabled ? 233 : on ? 242 : 224, 11, 15, 15);
        return bmp;
    }
}
