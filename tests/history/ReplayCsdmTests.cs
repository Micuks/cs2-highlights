using System.Text.Json;

namespace CsHighlights.History;

internal static class ReplayCsdmTests
{
    public static void Run()
    {
        static void Check(bool ok)
        {
            if (!ok) throw new InvalidDataException("CSDM adapter check failed.");
        }
        static void Reject(Action action)
        {
            try { action(); }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ArgumentNullException
                or PlatformNotSupportedException) { return; }
            throw new Exception("Unexpected CSDM admission.");
        }
        string root = Directory.CreateTempSubdirectory("csdm config ").FullName;
        try
        {
            const string player = "00000000000000042";
            var demo = Path.Combine(root, "test.demo.dem");
            var output = Path.Combine(root, "folder with spaces");
            var match = new ReplayMatch("private-key", "private-archive", "de_test", 64,
                [new(3, [2010, 2050, 2080], [new(2, 1690, 2208)]),
                 new(5, [4000, 4050, 5100], [new(5, 3680, 4178), new(7, 4780, 5228)])]);
            using var json = JsonDocument.Parse(ReplayCsdm.Configuration(demo, output, player, match));
            var c = json.RootElement;
            Check(c.GetProperty("demoPath").GetString() == demo && c.GetProperty("outputFolderPath").GetString() == output);
            Check(c.GetProperty("recordingSystem").GetString() == "CS" && c.GetProperty("recordingOutput").GetString() == "video");
            Check(c.GetProperty("width").GetInt32()==1920 && c.GetProperty("height").GetInt32()==1080 &&
                c.GetProperty("framerate").GetInt32()==60 && c.GetProperty("closeGameAfterRecording").GetBoolean() &&
                !c.GetProperty("concatenateSequences").GetBoolean() && !c.GetRawText().Contains("private-"));
            var ff = c.GetProperty("ffmpegSettings");
            Check(ff.GetProperty("videoCodec").GetString() == "libx264" && ff.GetProperty("audioCodec").GetString() == "aac"
                && ff.GetProperty("videoContainer").GetString() == "mp4" &&
                ff.GetProperty("outputParameters").GetString()!.Contains("-bf 0"));
            var seq = c.GetProperty("sequences");
            Check(seq.GetArrayLength() == 3);
            int i = 0;
            foreach (var s in match.Rounds.SelectMany(r => r.Sequences))
            {
                var clip = seq[i++];
                var camera = clip.GetProperty("playerCameras").EnumerateArray().Single();
                Check(clip.GetProperty("number").GetInt32() == s.Number && clip.GetProperty("startTick").GetInt32() == s.StartTick
                    && clip.GetProperty("endTick").GetInt32() == s.EndTick && camera.GetProperty("tick").GetInt32() == s.StartTick
                    && camera.GetProperty("playerSteamId").GetString() == player && clip.GetProperty("recordAudio").GetBoolean()
                    && !clip.GetProperty("showXRay").GetBoolean() && clip.GetProperty("cameras").GetArrayLength()==0);
            }
            Reject(() => ReplayCsdm.Configuration(demo, output, "bad", match));
            Reject(() => ReplayCsdm.Configuration(demo, output, player, match with { Rounds = [] }));
            Reject(() => ReplayCsdm.Configuration(demo, output, player, match with { Rounds = match.Rounds.Reverse().ToArray() }));
            Reject(() => ReplayCsdm.Render(demo, output, player, match, null!));
            if (!OperatingSystem.IsWindows()) Reject(() => ReplayCsdm.Render(demo, output, player, match, () => {}));
            ReplayCsdm.RefuseRecorder(root);
            var home = Directory.CreateDirectory(Path.Combine(root, "CS2Highlights")).FullName;
            var route = Path.Combine(home, "route.txt");
            File.WriteAllText(route, "test");
            Reject(() => ReplayCsdm.RefuseRecorder(root));
            File.Delete(route);
            Directory.CreateDirectory(Path.Combine(home, "history"));
            File.WriteAllText(Path.Combine(home, "history", "options.json"), "{}");
            Reject(() => ReplayCsdm.RefuseRecorder(root));
            Directory.CreateDirectory(Path.Combine(root, "resources"));
            File.WriteAllBytes(Path.Combine(root, "resources", "app.asar"), []);
            File.WriteAllBytes(Path.Combine(root, "cs-demo-manager.exe"), []);
            var command = ReplayCsdm.Command(root, ["video", "--config-file", demo]);
            Check(command.CreateNoWindow && !command.UseShellExecute && command.Environment["ELECTRON_RUN_AS_NODE"] == "1" &&
                command.ArgumentList.Count == 4 && command.ArgumentList[0].EndsWith("cli.js") && command.ArgumentList[3] == demo);
            File.WriteAllBytes(Path.Combine(root, "csdm.exe"), []);
            var native = ReplayCsdm.Command(root, ["video", "--help"]);
            Check(native.FileName.EndsWith("csdm.exe") && native.ArgumentList.SequenceEqual(["video", "--help"]));
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("OK: isolated CSDM config, sparse POV ticks, codecs, no shell, host and platform veto");
    }
}
