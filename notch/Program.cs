using System.Text;
using System.Drawing.Imaging;

namespace CsHighlights.Notch;

internal static class Program
{
    private static volatile NotchState state = NotchState.Waiting;
    private static long heartbeat;
    private static volatile bool closed, menu;

    [STAThread]
    public static int Main(string[] args)
    {
        Win32.SetErrorMode(0x8003);
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            ApplicationConfiguration.Initialize();
            if (args is ["--verify"]) return Verify();
            if (args.Length != 1 || !int.TryParse(args[0], out int pid) || pid <= 0 ||
                !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
            using var output = new StreamWriter(Console.OpenStandardOutput(), Encoding.ASCII) { AutoFlush = true };
            using var window = new NotchWindow(pid, output.WriteLine);
            using var timer = new System.Windows.Forms.Timer { Interval = 50 };
            Volatile.Write(ref heartbeat, Environment.TickCount64);
            _ = Task.Run(Read);
            timer.Tick += (_, _) =>
            {
                if (closed) { Application.ExitThread(); return; }
                var age = Environment.TickCount64 - Volatile.Read(ref heartbeat);
                timer.Interval = window.Refresh(age > 4500 ? NotchState.Disconnected : state, age <= 4500 && menu);
            };
            timer.Start();
            Application.Run();
            return 0;
        }
        catch (Exception e)
        {
            try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "notch.log"), $"{DateTime.Now:s} {e}\n"); }
            catch { }
            return 1;
        }
    }

    private static void Read()
    {
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), Encoding.ASCII);
            while (input.ReadLine() is string value)
            {
                bool inMenu = value.StartsWith("menu/", StringComparison.Ordinal);
                if (!Enum.TryParse(inMenu ? value.AsSpan(5) : value.AsSpan(), out NotchState next)) continue;
                menu = inMenu;
                state = next;
                Volatile.Write(ref heartbeat, Environment.TickCount64);
            }
        }
        catch (IOException) { }
        finally { closed = true; }
    }

    // No foreground changes, system hotkeys, gameplay, clicks or screen capture.
    private static int Verify()
    {
        using var sample = new Bitmap(912, 206);
        using var graphics = Graphics.FromImage(sample);
        graphics.Clear(Color.FromArgb(55, 65, 80));
        NotchState[] states = [NotchState.Ready, NotchState.Recording, NotchState.Waiting, NotchState.Off];
        for (int i = 0; i < states.Length; i++)
        {
            int x = i % 2 * 456, y = i / 2 * 103;
            using var open = Face.Paint(states[i], 1.5f, true, true, false);
            using var closed = Face.Paint(states[i], 1.5f, false, true, false);
            graphics.DrawImageUnscaled(open, x + (456 - open.Width) / 2, y);
            graphics.DrawImageUnscaled(closed, x + (456 - closed.Width) / 2, y + 70);
        }
        sample.Save(Path.Combine(AppContext.BaseDirectory, "preview.png"), ImageFormat.Png);

        var messages = new List<string>();
        var initial = Win32.GetForegroundWindow();
        using var window = new NotchWindow(0, messages.Add);
        void Check(bool passThrough)
        {
            const int required = Win32.NoActivate | Win32.Layered | Win32.ToolWindow;
            int styles = Win32.Styles(window.Handle);
            if ((styles & required) != required || ((styles & Win32.Transparent) != 0) != passThrough ||
                Win32.GetForegroundWindow() != initial) throw new Exception("Window style/focus test failed");
        }
        var bounds = new Rectangle(-28000, -28000, 2560, 1440);
        var top = new Point(bounds.X + 1280, bounds.Y + 2);
        var button = new Point(top.X + 122, top.Y + 22);
        window.Update(bounds, NotchState.Ready, true, top, 1000);
        Check(true);
        window.Update(bounds, NotchState.Recording, false, button, 7000);
        Check(true);
        window.Update(bounds, NotchState.Recording, true, top, 8000);
        window.Update(bounds, NotchState.Recording, true, button, 8100);
        Check(false);
        window.Toggle(8200);
        window.Toggle(8300);
        window.Update(bounds, NotchState.Off, true, button, 8600);
        window.Toggle(9100);
        window.Update(bounds, NotchState.Disconnected, true, button, 10300);
        window.Toggle(10400);
        Check(true);
        window.Hide();
        window.Toggle(11500);
        if (!messages.SequenceEqual(new[] { "shown", "off", "on" })) throw new Exception("Switch test failed");
        return 0;
    }
}
