using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CsHighlights.Notch;

internal static class Win32
{
    public const int Transparent = 0x20, NoActivate = 0x08000000, Layered = 0x80000, ToolWindow = 0x80;
    private const int ExStyle = -20;
    private const uint NoActivatePos = 0x10, NoMove = 2, NoSize = 1, Show = 0x40;
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { public int Size, Flags; public nint Cursor; public Point Position; }

    [DllImport("kernel32")] public static extern uint SetErrorMode(uint mode);
    [DllImport("user32")] public static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] private static extern bool GetCursorInfo(ref CursorInfo cursor);
    [DllImport("user32")] public static extern bool RegisterHotKey(nint hwnd, int id, int modifiers, int key);
    [DllImport("user32")] public static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32")] public static extern bool ShowWindow(nint hwnd, int mode);
    [DllImport("user32", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint z,
        int x, int y, int width, int height, uint flags);
    [DllImport("user32", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(nint hwnd, nint dst, ref Point at, ref Size size,
        nint src, ref Point origin, int key, ref uint blend, uint flags);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);

    public static bool Foreground(int game, out Rectangle rect)
    {
        rect = default;
        nint hwnd = GetForegroundWindow();
        Point origin = default;
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid != game ||
            IsIconic(hwnd) || !GetClientRect(hwnd, out var r) || r.Right < 640 || r.Bottom < 360 ||
            !ClientToScreen(hwnd, ref origin)) return false;
        rect = new Rectangle(origin, new Size(r.Right, r.Bottom));
        return true;
    }

    public static bool Pointer(bool menu, out Point at)
    {
        var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        // A game-drawn menu cursor can leave the Windows cursor hidden.
        // Accept its location only while GSI reports an actual menu.
        bool visible = GetCursorInfo(ref cursor) && (cursor.Flags == 1 || (menu && cursor.Flags == 0));
        at = cursor.Position;
        return visible;
    }

    public static int Styles(nint hwnd) => GetWindowLong(hwnd, ExStyle);
    public static void ClickThrough(nint hwnd, bool pass)
    {
        int styles = Styles(hwnd);
        int next = pass ? styles | Transparent : styles & ~Transparent;
        if (styles != next && SetWindowLong(hwnd, ExStyle, next) == 0) throw new Win32Exception();
    }

    public static void Present(nint hwnd, Bitmap bmp, Point at)
    {
        var size = bmp.Size;
        Point origin = default;
        uint blend = 0x01FF0000; // AC_SRC_OVER, opacity 255, AC_SRC_ALPHA
        var bitmap = bmp.GetHbitmap(Color.FromArgb(0));
        var dc = CreateCompatibleDC(0);
        var old = SelectObject(dc, bitmap);
        try
        {
            if (!UpdateLayeredWindow(hwnd, 0, ref at, ref size, dc, ref origin, 0, ref blend, 2))
                throw new Win32Exception();
            if (!SetWindowPos(hwnd, -1, 0, 0, 0, 0, NoActivatePos | NoMove | NoSize | Show))
                throw new Win32Exception();
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }
}
