namespace CsHighlights.Notch;

internal sealed class NotchWindow : NativeWindow, IDisposable
{
    private const int Hotkey = 21;
    private readonly int game;
    private readonly Action<string> send;
    private bool visible, first = true, shortcut, pressed, clickable, menu;
    private long expandUntil, lastClick = -1000;
    private NotchState state;
    private (Rectangle Rect, NotchState State, bool Expanded, bool Hover) last;

    public NotchWindow(int game, Action<string> send)
    {
        this.game = game;
        this.send = send;
        CreateHandle(new CreateParams
        {
            Caption = "CS2 精彩时刻",
            Style = unchecked((int)0x80000000), // WS_POPUP
            ExStyle = Win32.ToolWindow | Win32.NoActivate | Win32.Layered | Win32.Transparent
        });
    }

    public int Refresh(NotchState next, bool inMenu)
    {
        if (!Win32.Foreground(game, out var rect))
        {
            Hide();
            return 280;
        }
        menu = inMenu;
        bool cursor = Win32.Pointer(menu, out var pos);
        if (!visible)
        {
            // Register only while CS2 is foreground. Do not hook keyboard input.
            shortcut = Win32.RegisterHotKey(Handle, Hotkey, 0x4003, (int)Keys.F9);
            if (!shortcut) send("no-shortcut");
        }
        return Update(rect, next, cursor, pos, Environment.TickCount64);
    }

    internal int Update(Rectangle rect, NotchState next, bool cursor, Point pos, long now)
    {
        float scale = Math.Clamp(rect.Height / 1080f, 1, 1.75f);
        float x = (pos.X - rect.X - rect.Width / 2) / scale + Face.Width / 2f;
        float y = (pos.Y - rect.Y) / scale;
        bool near = cursor && Math.Abs(x - Face.Width / 2) <= 49 && y is >= 0 and <= 16;
        bool inside = cursor && visible && last.Expanded && x is >= 0 and <= Face.Width && y is >= 0 and <= Face.Height + 5;
        if (first && next is NotchState.Ready or NotchState.Waiting or NotchState.Off or NotchState.OffOnce)
            expandUntil = now + 4300;
        if (near || inside) expandUntil = Math.Max(expandUntil, now + 280);
        bool live = next is NotchState.Recording or NotchState.Starting;
        if (!cursor && live) expandUntil = 0;
        bool expanded = now < expandUntil;
        bool hit = expanded && cursor && Face.Switch.Contains((int)x, (int)y) && next != NotchState.Disconnected;
        if (visible && last == (rect, next, expanded, hit)) return expanded ? 48 : 100;

        state = next;
        if (!hit) pressed = false;
        clickable = hit;
        Win32.ClickThrough(Handle, !hit);
        using var bmp = Face.Paint(next, scale, expanded, shortcut, hit);
        Win32.Present(Handle, bmp, new Point(rect.X + (rect.Width - bmp.Width) / 2, rect.Y));
        last = (rect, next, expanded, hit);
        visible = true;
        if (first) { first = false; send("shown"); }
        return expanded ? 48 : 100;
    }

    internal void Hide()
    {
        if (shortcut) Win32.UnregisterHotKey(Handle, Hotkey);
        if (visible) Win32.ShowWindow(Handle, 0);
        shortcut = visible = pressed = clickable = false;
        expandUntil = 0;
    }

    internal void Toggle(long now)
    {
        if (!visible || state == NotchState.Disconnected || now - lastClick < 550) return;
        lastClick = now;
        send(Face.IsOff(state) ? "on" : "off");
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case 0x0021: m.Result = 3; return; // WM_MOUSEACTIVATE -> MA_NOACTIVATE
            case 0x0020 when clickable: Cursor.Current = Cursors.Hand; m.Result = 1; return;
            case 0x0084 when !clickable: m.Result = -1; return; // HTTRANSPARENT
            case 0x0201: pressed = OnSwitch(m.LParam); return;
            case 0x0202:
                if (pressed && OnSwitch(m.LParam) && Win32.Foreground(game, out _) && Win32.Pointer(menu, out _))
                    Toggle(Environment.TickCount64);
                pressed = false;
                return;
            case 0x0312 when m.WParam == Hotkey:
                if (shortcut && Win32.Foreground(game, out _)) Toggle(Environment.TickCount64);
                return;
        }
        base.WndProc(ref m);
    }

    private bool OnSwitch(nint coord)
    {
        float scale = Math.Clamp(last.Rect.Height / 1080f, 1, 1.75f);
        return clickable && Face.Switch.Contains((int)((short)coord / scale), (int)((short)(coord >> 16) / scale));
    }

    public void Dispose()
    {
        Hide();
        DestroyHandle();
    }
}
