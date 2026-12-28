using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace CsHighlights.Player;

internal static class Program
{
    internal static readonly string Home = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!.FullName;
    internal static string Root { get; private set; } = HighlightsDirectory();
    internal const string Auto = @"Local\CsHighlights.Player.Auto", Manual = @"Local\CsHighlights.Player.Manual";
    private static string HighlightsDirectory()
    {
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(videos))
            videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
        return Path.Combine(videos, "CS2 Highlights");
    }

    internal static void Log(string message)
    {
        try
        {
            string path = Path.Combine(Home, "player.log");
            if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024) File.Move(path, path + ".old", true);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}\r\n");
        }
        catch (IOException) { }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [STAThread]
    private static int Main(string[] args)
    {
        SetErrorMode(0x8003);
        try
        {
            bool sample = args is ["--sample"];
            if (sample)
            {
                Root = Path.Combine(AppContext.BaseDirectory, "fixture");
            }
            bool check = sample || args is ["--verify"];
            bool background = args is ["--background"];
            bool automatic = args.SequenceEqual(new[] { "--after-match" });
            if ((check || background) && Process.GetProcessesByName("cs2").Length != 0) return 4;
            using var playing = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\CsHighlights.InMatch");
            if ((automatic || background) && playing.WaitOne(0)) return 0;
            using var wakeAuto = new EventWaitHandle(false, EventResetMode.AutoReset, Auto);
            using var wakeManual = new EventWaitHandle(false, EventResetMode.AutoReset, Manual);
            using var single = new Mutex(false, check ? @"Local\CsHighlights.Verify" : @"Local\CsHighlights.Player", out bool unique);
            if (!unique)
            {
                if (check) return 5;
                if (background) return 0; // Never signal a manual activation to an existing instance.
                (automatic ? wakeAuto : wakeManual).Set();
                return 0;
            }
            var app = new Application();
            app.DispatcherUnhandledException += (_, e) =>
            {
                Log("UI error " + e.Exception);
                e.Handled = true;
                app.Shutdown(1);
            };
            var window = new PlayerWindow(automatic, check, sample, playing, wakeAuto, wakeManual);
            if (background)
            {
                window.ShowActivated = false;
                window.WindowState = WindowState.Minimized;
            }
            if ((automatic || background) && playing.WaitOne(0)) return 0;
            if (app.Run(window) != 0) return 1;
            return check && !window.Verified ? 6 : 0;
        }
        catch (Exception ex) { Log("Startup error " + ex); return 1; }
    }
}
