using System.Text.Json;

namespace CsHighlights;

public static class TrackerTests
{
    private sealed class Session
    {
        public MatchTracker Tracker { get; } = new();
        public List<string> Events { get; } = [];
        public List<double[]> Kills { get; } = [];

        public Session()
        {
            Tracker.Started += name => Events.Add(name);
            Tracker.Qualified += (round, times) => { Events.Add($"R{round}"); Kills.Add(times); };
            Tracker.Ended += () => Events.Add("end");
        }

        public void Send(double now, int? kills = 0, int completed = 0, string phase = "live",
            string round = "live", string id = "me", string team = "CT", int hp = 100,
            string? name = "mirage", string mode = "competitive", int? total = null,
            string activity = "playing", int appid = 730)
        {
            Tracker.Accept(JsonSerializer.SerializeToElement(new
            {
                provider = new { appid, steamid = "me" },
                map = new { name, round = completed, phase, mode },
                round = new { phase = round },
                player = new
                {
                    steamid = id, team, activity,
                    state = new { round_kills = kills, health = hp },
                    match_stats = new { kills = total }
                }
            }), now);
        }

        public void Expect(params string[] events)
        {
            if (!Events.SequenceEqual(events))
                throw new Exception($"Expected [{string.Join(",", events)}], got [{string.Join(",", Events)}]");
        }

        public void Times(int index, params double[] times)
        {
            if (!Kills[index].SequenceEqual(times))
                throw new Exception($"Clip {index} had unexpected kill times [{string.Join(",", Kills[index])}]");
        }
    }

    public static void Run()
    {
        var s = new Session();
        s.Tracker.Accept(default, 0);
        s.Send(1, 3, phase: "warmup");
        s.Send(2, 3, team: "SPECTATOR");
        s.Send(3, 3, id: "teammate");
        s.Send(4, mode: "deathmatch");
        s.Send(5, appid: 123);
        s.Send(6, activity: "menu");
        s.Send(7, phase: "gameover");
        s.Expect();

        // Simultaneous frags, duplicate snapshots, and a fifth kill at round end.
        s.Send(8, round: "freezetime", mode: "custom");
        s.Send(9, 1);
        s.Send(10, 3);
        s.Send(11, 3);
        s.Tracker.Tick(14, true);
        s.Expect("mirage");
        s.Send(15, 4);
        s.Send(16, 5, 1, round: "over");
        s.Send(17, 5, 1, round: "over");
        s.Tracker.Tick(18, true);
        s.Send(19, 0, 1, round: "freezetime");
        s.Expect("mirage", "R1");
        s.Times(0, 9, 10, 10, 15, 16);

        // Do not count the observed teammate. Keep a late kill after death.
        s.Send(20, 2, 1, hp: 0);
        s.Send(20.25, 3, 1, hp: 0);
        s.Send(20.5, 5, 1, id: "other");
        s.Tracker.Tick(22, true);
        s.Send(23, 5, 2, round: "over", id: "other");
        s.Send(24, 2, 2);
        s.Send(25, 5, 2, id: "other");
        s.Send(28, 0, 3);
        s.Expect("mirage", "R1", "R2");
        s.Times(1, 20, 20, 20.25);

        s.Send(29, 3, 3);
        s.Send(30, 4, 3, id: "other");
        s.Tracker.Tick(32, true);
        s.Expect("mirage", "R1", "R2", "R4");
        s.Times(2, 29, 29, 29);
        s.Send(33, 0, 4);
        s.Send(34, 3, 4);
        s.Send(35, 0, 5); // missed over and freeze time
        s.Expect("mirage", "R1", "R2", "R4", "R5");

        // A score update at halftime, a pause, then a gameover packet with
        // freezetime and the final kill. Ended must be delivered last.
        s = new Session();
        s.Send(1, 0, 11);
        s.Send(2, 2, 11);
        s.Send(3, 3, 12, "intermission", "over");
        s.Send(4, 0, 12, round: "freezetime", team: "T");
        s.Send(5, 0, 12, phase: "paused");
        s.Expect("mirage", "R12");
        s.Send(6, 2, 12);
        s.Send(7, 3, 13, "gameover", "freezetime");
        s.Send(8, 3, 13, "gameover", "freezetime");
        s.Expect("mirage", "R12", "R13", "end");
        s.Times(1, 6, 6, 7);

        // Late attach, partial payload, and a scoreboard-only round.
        s = new Session();
        s.Send(0, 3, 7);
        s.Send(1, 4, 7);
        s.Send(2, null, 8, round: "freezetime", total: 12);
        s.Send(3, null, 8, total: 13);
        s.Send(4, null, 8, total: 55, id: "other");
        s.Send(5, null, 8, total: 15);
        s.Tracker.Tick(5.25, false);
        s.Tracker.Tick(6, false);
        s.Expect("mirage", "R9", "end");
        s.Times(0, 3, 5, 5);

        // Same map reset, map change, warmup, transient and persistent menu.
        s = new Session();
        s.Send(0, 0, 8);
        s.Send(1, 3, 8);
        s.Send(2, 0, 0);
        s.Send(3, name: "nuke");
        s.Send(4, name: "nuke", phase: "warmup");
        s.Send(5, name: "nuke");
        s.Send(6, name: null, activity: "menu");
        s.Send(9, name: "nuke");
        s.Tracker.Tick(17, true);
        s.Expect("mirage", "R9", "end", "mirage", "end", "nuke", "end", "nuke");
        s.Send(18, name: null, activity: "menu");
        s.Send(24, name: null, activity: "menu");
        s.Tracker.Tick(28, true);
        s.Expect("mirage", "R9", "end", "mirage", "end", "nuke", "end", "nuke", "end");

        s = new Session();
        s.Send(1);
        s.Send(2, 3);
        s.Tracker.Tick(41, true);
        s.Expect("mirage");
        s.Tracker.Tick(42, true);
        s.Expect("mirage", "R1", "end");

        RecordingSwitch();
    }

    private static void RecordingSwitch()
    {
        // Stop while alive. Publish synchronously and never repeat the round.
        var s = new Session();
        s.Send(0);
        s.Send(1, 1);
        s.Tracker.SetEnabled(true);
        s.Send(2, 3);
        s.Tracker.SetEnabled(false);
        s.Expect("mirage", "R1");
        s.Times(0, 1, 2, 2);
        s.Tracker.SetEnabled(false);
        s.Send(3, 4);
        s.Tracker.SetEnabled(true);
        s.Send(4, 5);
        s.Send(5, 0, 1);

        // Two prior kills, one while paused and two after resuming do not combine.
        s.Send(6, 2, 1);
        s.Tracker.SetEnabled(false);
        s.Send(7, 3, 1);
        s.Tracker.SetEnabled(true);
        s.Send(8, 5, 1);
        s.Send(9, 0, 2);
        s.Expect("mirage", "R1");

        // Observe a whole round and a new round's baseline while paused.
        s.Tracker.SetEnabled(false);
        s.Send(10, 5, 2, hp: 0);
        s.Tracker.Tick(12, true);
        s.Send(13, 1, 3);
        s.Tracker.SetEnabled(true);
        s.Send(14, 2, 3);
        s.Send(15, 4, 4, "gameover", "over");
        s.Expect("mirage", "R1", "R4", "end");
        s.Times(1, 14, 15, 15);

        // The switch persists across matches. Scoreboard-only packets also
        // update the baseline while off, even before the first enable.
        s = new Session();
        s.Tracker.SetEnabled(false);
        s.Send(0);
        s.Send(1, 4);
        s.Send(2, 5, 1, "gameover", "over");
        s.Send(3, null, total: 0);
        s.Send(4, null, total: 2);
        s.Tracker.SetEnabled(true);
        s.Send(5, null, total: 3);
        s.Send(6, null, total: 5);
        s.Tracker.Tick(7, false);
        s.Expect("mirage", "end", "mirage", "R1", "end");
        s.Times(0, 5, 6, 6);

        // Switching counters after a partial packet must not replay paused kills.
        s = new Session();
        s.Send(0, 0, total: 10);
        s.Tracker.SetEnabled(false);
        s.Send(1, 3);
        s.Tracker.SetEnabled(true);
        s.Send(2, null, total: 13);
        s.Tracker.Tick(3, false);
        s.Expect("mirage", "end");

        // Conversely, a newly available round counter may include kills that
        // occurred before the first scoreboard snapshot during the pause.
        s = new Session();
        s.Send(0);
        s.Tracker.SetEnabled(false);
        s.Send(1, null, total: 12);
        s.Tracker.SetEnabled(true);
        s.Send(2, 3, total: 13);
        s.Send(3, 5, total: 15);
        s.Tracker.Tick(4, false);
        s.Expect("mirage", "R1", "end");
        s.Times(0, 2, 3, 3);
    }
}
