using System.Collections.Concurrent;
using System.Text.Json;

namespace CsHighlights;

internal static class SwitchTests
{
    public static void Run()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("HL_VIDEO") == null) return;
        string home = Directory.CreateTempSubdirectory("notch-").FullName;
        try
        {
            var gate = new PlayerGate();
            var control = new RecordingSwitch(home, Console.WriteLine);
            if (!control.Enabled || control.Status(gate.Fresh(0), null) != NotchState.Waiting)
                throw new Exception("No data must not show Ready");
            gate.Observe(JsonSerializer.SerializeToElement(new { provider = new { appid = 730, steamid = "test" } }), 1);
            if (control.Status(gate.Fresh(7.99), null) != NotchState.Ready ||
                control.Status(gate.Fresh(8), null) != NotchState.Waiting)
                throw new Exception("Stale game state");
            if (!control.Change(false) || control.Change(false) ||
                new RecordingSwitch(home, Console.WriteLine).Status(true, null) != NotchState.Off)
                throw new Exception("Disabled switch did not persist");
            if (!control.Change(true) || !new RecordingSwitch(home, Console.WriteLine).Enabled)
                throw new Exception("Enabled switch did not persist");

            // A failed preference write cannot prevent an immediate stop.
            var temporary = new RecordingSwitch(Path.Combine(home, "absent"), Console.WriteLine);
            if (!temporary.Change(false) || temporary.Status(false, null) != NotchState.OffOnce)
                throw new Exception("Could not switch off without a writable directory");
            TestLink(home);
            TestCapture(home, control);
        }
        finally { Directory.Delete(home, true); }
    }

    private static void TestLink(string home)
    {
        string dir = Directory.CreateDirectory(Path.Combine(home, "notch")).FullName;
        string exe = Path.Combine(dir, "HighlightsNotch.exe");
        File.WriteAllText(exe, """
            #!/bin/sh
            while read -r state; do
                case "$state" in
                    Recording) echo off ;;
                    menu/Off) echo on ;;
                esac
            done
            echo eof > done
            """);
        if (!OperatingSystem.IsLinux()) return;
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var link = new NotchLink(home, Console.WriteLine);
        foreach (var state in new[] { NotchState.Recording, NotchState.Off })
        {
            bool? request = null;
            if (!SpinWait.SpinUntil(() => {
                link.Update(500, state, state == NotchState.Off);
                request = link.ReadRequest();
                return request.HasValue;
            }, 3000) || request != (state == NotchState.Off)) throw new Exception("Switch IPC failed");
        }
        link.Update(0, NotchState.Ready);
        if (!SpinWait.SpinUntil(() => File.Exists(Path.Combine(dir, "done")), 3000))
            throw new Exception("Overlay leaked after game exit");
    }

    private static void TestCapture(string home, RecordingSwitch control)
    {
        var output = new TaskCompletionSource<string>();
        var events = new ConcurrentQueue<string>();
        var match = new MatchRecording("test", home, e => { events.Enqueue(e); Console.WriteLine(e); },
            movie => output.SetResult(movie));
        try
        {
            void Enable(bool enable)
            {
                control.Change(enable);
                match.SetEnabled(enable);
                match.Tick(Clock.Now, 123, 456);
                if (!enable)
                {
                    if (control.Status(true, match) != NotchState.Off ||
                        match.Status == NotchState.Recording) throw new Exception("False recording status");
                    return;
                }
                if (!SpinWait.SpinUntil(() => control.Status(true, match) == NotchState.Recording, 6000))
                    throw new Exception("Recording status never ready");
            }
            void Round(int round)
            {
                double t = Clock.Now;
                match.Add(round, [t - .2, t - .1, t]);
            }
            Enable(false);
            Round(1);
            Enable(true);
            Round(2);
            Enable(false);
            if (!events.Any(s => s.StartsWith("Saved round 2 "))) throw new Exception("Lost paused 3K");
            Round(3);
            Enable(true);
            Round(4);
            match.End();
            if (!match.Tick(Clock.Now, 0, 0) || !output.Task.Wait(8000)) throw new Exception("No export");
            using var data = JsonDocument.Parse(File.ReadAllBytes(Path.ChangeExtension(output.Task.Result, ".json")));
            var rounds = data.RootElement.GetProperty("rounds").EnumerateArray().ToArray();
            if (rounds.Length != 2 || rounds[0].GetProperty("round").GetInt32() != 2 ||
                rounds[1].GetProperty("round").GetInt32() != 4 ||
                rounds.Any(r => r.GetProperty("killFrames").GetArrayLength() != 3) ||
                events.Count(s => s.StartsWith("Video stopped (")) != 2)
                throw new Exception("Stopped stream leaked into export or failed to restart");
            Console.WriteLine("Notch status, link, preference, live encoder stop + resume and combined 3K export passed");
        }
        finally { match.SetEnabled(false); }
    }
}
