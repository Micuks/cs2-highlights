using System.Text.Json;

namespace CsHighlights;

public static class GateTests
{
    public static void Run()
    {
        var gate = new PlayerGate();

        void Expect(bool mayShow, bool inMatch, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            if (gate.MayShow != mayShow || gate.InMatch != inMatch)
                throw new Exception($"GateTests line {line}: MayShow={gate.MayShow}, InMatch={gate.InMatch}");
        }

        void Send(double now, string? phase = null, string activity = "menu", string? round = null,
            string account = "me", int appid = 730)
        {
            gate.Observe(JsonSerializer.SerializeToElement(new
            {
                provider = new { appid, steamid = account },
                map = phase == null ? null : new { phase, name = "de_mirage" },
                round = round == null ? null : new { phase = round },
                player = new { activity }
            }), now);
        }

        gate.Tick(0, true);
        Expect(false, false);
        Send(1, "live", "playing");
        Expect(false, true);
        if (gate.InMenu(1)) throw new Exception("Playing mistaken for menu");
        for (int t = 2; t <= 17; t += 3) Send(t, "live"); // ESC
        Expect(false, true);
        if (!gate.InMenu(17) || gate.InMenu(24)) throw new Exception("Menu cursor freshness");
        Send(18, "intermission", round: "over");
        Expect(false, true);
        Send(19, "paused");
        Expect(false, true);
        gate.Tick(80, true); // recording timeout does not imply a safe opening
        Expect(false, true);
        Send(81, "gameover", round: "freezetime");
        Expect(true, false);
        gate.Tick(87, true);
        Expect(true, false);
        gate.Tick(88, true);
        Expect(false, false);
        Send(89, "gameover");
        Send(90, "warmup");
        Expect(false, true);
        Send(89.5, "gameover"); // earlier packet completing out of order
        Expect(false, true);
        Send(91, "live", round: "over");
        Expect(false, true);
        Send(92, round: "live");
        Expect(false, true);

        Send(93);
        gate.Tick(102, true);
        Expect(false, true);
        Send(103);
        Send(106);
        Send(109);
        Expect(false, true);
        Send(112);
        Expect(true, false);
        gate.Tick(122, true);
        Expect(false, false);
        Send(123, "live");
        Send(124);
        Send(127);
        Send(130, activity: "textinput");
        Send(133);
        Send(136, account: "other");
        Send(139, account: "other");
        Send(142, account: "other");
        Expect(false, true);
        Send(143, "gameover", appid: 123);
        Expect(false, true);

        gate.Tick(144, false);
        Expect(true, false);
        gate.Tick(145, true); // newly launched, no incoming GSI yet
        Expect(false, false);
        Send(146, "gameover");
        gate.Observe(default, 147);
        Expect(false, false);
        Send(148, "gameover");
        Send(149, "live");
        Expect(false, true);
    }
}
