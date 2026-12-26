using System.Text.Json;

namespace CsHighlights;

internal static class LaunchTests
{
    public static void Run()
    {
        if (!OperatingSystem.IsLinux()) return;
        string home = Directory.CreateTempSubdirectory("player-flow-").FullName;
        try
        {
            string dir = Directory.CreateDirectory(Path.Combine(home, "player")).FullName;
            string fake = Path.Combine(dir, "HighlightsPlayer.exe");
            string received = Path.Combine(dir, "messages");
            File.WriteAllText(fake, "#!/bin/sh\necho \"$1\" >> messages\n");
            File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            using var player = new PostMatch(home, true, Console.WriteLine);
            double now = Clock.Now;
            void Phase(string phase)
            {
                player.Observe(JsonSerializer.SerializeToElement(new
                {
                    provider = new { appid = 730, steamid = "owner" },
                    map = new { phase, name = "de_dust2" }
                }), now++);
                player.Tick(now, true);
            }
            void Check(int count, string file)
            {
                if (!SpinWait.SpinUntil(() => File.Exists(received) && File.ReadAllLines(received).Length >= count, 3000))
                    throw new Exception("Player was not started");
                var args = File.ReadAllLines(received);
                if (args.Length != count || args.Any(x => x != "--after-match")) throw new Exception("Duplicate player launch");
                using var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(home, "latest.json")));
                if (state.RootElement.GetProperty("file").GetString() != file)
                    throw new Exception("Incorrect movie selected");
            }
            Phase("live");
            var ready = player.Begin("de_dust2");
            Phase("gameover");
            player.End();
            player.Tick(now, true);
            if (File.Exists(received)) throw new Exception("Player appeared before the export finished");
            ready(Path.Combine(home,"first.mp4"));
            player.Tick(now, true);
            player.Tick(now, true);
            Check(1, "first.mp4");
            Phase("live");
            ready = player.Begin("de_dust2");
            player.End();
            ready("timeout.mp4");
            player.Tick(now+40, true);
            Phase("warmup");
            Check(1, "first.mp4");
            Phase("live");
            var next = player.Begin("de_mirage");
            ready("old.mp4");
            Phase("gameover");
            player.End();
            player.Tick(now,true);
            Check(1, "first.mp4");
            next("");
            player.Tick(now,true);
            Check(2, "");
            Phase("live");
            var paused = player.Begin("de_nuke");
            Phase("gameover");
            player.End();
            paused("before-pause.mp4");
            player.Tick(now, true, recordingEnabled: false);
            if (player.Waiting) throw new Exception("Paused switch retained a pending player");
            player.Tick(now, true);
            Check(2, "");
            foreach (string mode in new[] { "clips","never" })
            {
                File.WriteAllText(Path.Combine(home, "player-mode.txt"), mode);
                Phase("live");
                ready = player.Begin("de_nuke");
                Phase("gameover");
                player.End();
                ready(mode=="never" ? "ignored.mp4" : "");
                player.Tick(now,true);
                Check(2,"");
            }
            Console.WriteLine("Player launch after mux, stale suppression, empty match and mode tests passed");
        }
        finally { Directory.Delete(home,true); }
    }
}
