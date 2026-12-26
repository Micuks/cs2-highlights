using System.Diagnostics;
using System.Text;

namespace CsHighlights;

// One helper per game. Inherited pipes also tell the helper when the recorder
// dies. The child can only request on/off, never set the displayed state.
internal sealed class NotchLink(string home, Action<string> log) : IDisposable
{
    private Process? child;
    private int pid, request;
    private double retryAt, heartbeat;
    private NotchState? sent;
    private bool sentMenu;
    private Task write = Task.CompletedTask;

    public bool? ReadRequest() => Interlocked.Exchange(ref request, 0) switch
    {
        1 => true, 2 => false, _ => null
    };

    public void Update(int game, NotchState state, bool inMenu = false)
    {
        double now = Clock.Now;
        try
        {
            if (pid != game)
            {
                Dispose();
                pid = game;
                retryAt = 0;
            }
            if (game == 0) return;
            if (child?.HasExited == true)
            {
                log($"Notch exited ({child.ExitCode})");
                Dispose();
            }
            if (child == null)
            {
                if (now < retryAt) return;
                retryAt = now + 15;
                var exe = Path.Combine(home, "notch", "HighlightsNotch.exe");
                if (!File.Exists(exe)) { log("Notch missing"); retryAt = now + 120; return; }
                var info = new ProcessStartInfo(exe, game.ToString())
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)!,
                    RedirectStandardInput = true, RedirectStandardOutput = true,
                    StandardInputEncoding = Encoding.ASCII, StandardOutputEncoding = Encoding.ASCII
                };
                child = Process.Start(info)!;
                child.OutputDataReceived += Read;
                child.BeginOutputReadLine();
                log($"Notch started (PID {child.Id})");
            }
            if (!write.IsCompleted || (state == sent && sentMenu == inMenu && now < heartbeat)) return;
            write.GetAwaiter().GetResult();
            write = child.StandardInput.WriteLineAsync(inMenu ? "menu/" + state : state.ToString());
            if (sent != state) log($"Notch status: {state}");
            sent = state;
            sentMenu = inMenu;
            heartbeat = now + 1.5;
        }
        catch (Exception ex)
        {
            log($"Notch disconnected: {ex.Message}");
            Dispose();
            retryAt = now + 15;
        }
    }

    private void Read(object sender, DataReceivedEventArgs e)
    {
        if (sender != child) return;
        switch (e.Data)
        {
            case "on": Interlocked.Exchange(ref request, 1); break;
            case "off": Interlocked.Exchange(ref request, 2); break;
            case "shown": log("Notch shown on game window"); break;
            case "no-shortcut": log("Notch shortcut unavailable"); break;
        }
    }

    public void Dispose()
    {
        var old = child;
        child = null;
        if (old == null) return;
        old.OutputDataReceived -= Read;
        try { old.StandardInput.Close(); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        old.Dispose();
        sent = null;
        write = Task.CompletedTask;
        Interlocked.Exchange(ref request, 0);
    }
}
