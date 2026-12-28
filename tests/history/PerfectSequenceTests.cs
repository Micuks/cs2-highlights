using System.Diagnostics;

namespace CsHighlights.History;

internal static class PerfectSequenceTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException("Perfect sequences: " + message);
    }

    private static string Sample(string root, int seconds, int fps = 30, bool audio = false)
    {
        string file = Path.Combine(root, $"{seconds}-{fps}-{audio}.mp4");
        var info = new ProcessStartInfo("ffmpeg") { UseShellExecute = false };
        foreach (string value in new[] { "-nostdin", "-v", "error", "-f", "lavfi", "-i", $"color=s=64x36:r={fps}" })
            info.ArgumentList.Add(value);
        if (audio)
            foreach (string value in new[] { "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo", "-c:a", "aac" })
                info.ArgumentList.Add(value);
        foreach (string value in new[] { "-t", seconds.ToString(), "-c:v", "libx264", "-threads", "1", "-bf", "0", file })
            info.ArgumentList.Add(value);
        using var process = Process.Start(info)!;
        process.WaitForExit();
        Check(process.ExitCode == 0, "fixture encode");
        return file;
    }

    public static void Run()
    {
        string root = Directory.CreateTempSubdirectory("pw-sequences-").FullName;
        try
        {
            string seven = Sample(root, 7), nine = Sample(root, 9);
            string videos = Directory.CreateDirectory(Path.Combine(root, "videos")).FullName;
            var now = DateTimeOffset.Now;
            var game = new Game("pw", "", now.AddDays(-2), "de_test", "perfectworld", 64, 9000,
                [new(1, 600, true), new(4, 2000, true), new(4, 2064, true), new(4, 2128, true),
                 new(9, 4000, true), new(9, 5000, true), new(9, 6000, true)]);
            var spread = game with {Kills=[new(4,2000,true),new(4,2512,true),new(4,2576,true)]};
            var take = Sequence.Build(spread).Single();
            var recording = new Source([new("piece",0,16+1/60d,take.Start,take.End)],true);
            Check(recording.Plan(spread,[take]).Single().Cuts.Length==2,"generic clip gap");
            var continuous = recording.Plan(spread,[take],keepNativeParts:true).Single().Cuts.Single();
            Check(continuous.Start==0 && continuous.Duration==16+1/60d && continuous.Marks.SequenceEqual([5d,13d,14d]),
                "complete local take with a gap and an extra tail frame");
            bool Eligible(Game g) => g.Source == "perfectworld" && g.Date >= now.AddMonths(-3);
            Plan[] Find(params Game[] games) => PerfectSequences.Find(videos, games, Eligible, () => { }).ToArray();
            string Folder() => Directory.CreateDirectory(Path.Combine(videos, Guid.NewGuid().ToString())).FullName;
            static string Part(string folder, int number, int start, string sample)
            {
                int end = start + (start == 1680 ? 576 : 448);
                string path = Path.Combine(folder, $"sequence-{number}-tick-{start}-to-{end}.mp4");
                File.Copy(sample, path);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
                return path;
            }

            string first = Folder();
            string clip = Part(first, 1, 1680, nine);
            var one = Find(game).Single();
            Check(one.Exact && !one.LocalNative && one.Reels is [{ Round: 4 }] &&
                one.Reels[0].Cuts.Single().Marks.SequenceEqual([5d, 6d, 7d]), "renumbered single");
            var other = game with { Id = "other", Source = "5eplay" };
            var old = game with { Id = "old", Date = now.AddMonths(-4) };
            Check(Find(other).Length == 0 && Find(old).Length == 0, "outside selection");
            Check(Find(game, other).Length == 0 && Find(old, game).Length == 0, "ambiguity before selection");
            var extra = game with { Kills = [.. game.Kills!, new(4, 3000, true)] };
            Check(Find(extra).Length == 0, "missing fourth kill");
            File.SetLastWriteTimeUtc(clip, DateTime.UtcNow);
            Check(Find(game).Length == 0, "in progress");
            File.Delete(clip);
            Part(first, 1, 1680, seven);
            Check(Find(game).Length == 0, "wrong duration");
            File.Delete(clip);
            Part(first, 1, 1680, nine);
            Part(first, 1, 3680, seven);
            Check(Find(game).Length == 0, "repeated sequence number");
            Directory.Delete(first, true);

            var target = PerfectPlayback.Match(game);
            string local = Path.Combine(videos, Guid.ParseExact(target.Key[..32], "N").ToString("D"));
            string stage = Directory.CreateDirectory(Path.Combine(videos, ".pending")).FullName;
            string[] names = target.Rounds.SelectMany(r => r.Sequences).Select(s => s.FileName).ToArray();
            string shortClip = Sample(root, 7, 60, true), longClip = Sample(root, 9, 60, true);
            File.Copy(longClip, Path.Combine(stage, names[0]));
            foreach (string name in names.Skip(1)) File.Copy(shortClip, Path.Combine(stage, name));
            Check(Find(game).Length == 0, "unpublished staging");
            Directory.Move(stage, local);
            var native = Find(game).Single();
            Check(native.LocalNative && native.Reels.Select(r => r.Round).SequenceEqual([4, 9]), "published immediately");
            Check(Find(game, other).Length == 0 && Find(old, game).Length == 0, "local identity still ambiguous");
            Check(Find(game with { Id = "different" }).Length == 0, "foreign publication key");
            string compact = Path.Combine(videos, target.Key[..32]);
            Directory.Move(local, compact);
            Check(Find(game).Length == 0, "wrong GUID format");
            Directory.Move(compact, local);
            string firstLocal = Path.Combine(local, names[0]);
            string padded = Path.Combine(local, names[0].Replace("sequence-", "sequence-0"));
            File.Move(firstLocal, padded);
            Check(Find(game).Length == 0, "noncanonical sequence number");
            File.Move(padded, firstLocal);
            string renumbered = Path.Combine(local, "sequence-1-tick-1680-to-2256.mp4");
            File.Move(firstLocal, renumbered);
            Check(Find(game).Length == 0, "unexpected local renumbering");
            File.Move(renumbered, firstLocal);
            string unrelated = Path.Combine(local, "pending.mp4");
            File.Copy(seven, unrelated);
            Check(Find(game).Length == 0, "unexpected extra file");
            File.Delete(unrelated);
            foreach (string name in names.Skip(1)) File.Delete(Path.Combine(local, name));
            Check(Find(game).Length == 0, "missing round");
            var mixed = game with { Kills = [.. game.Kills!, new(10, 6040, true)] };
            Check(PerfectPlayback.Match(mixed).Rounds.Length == 1 && Find(mixed).Length == 0,
                "target omits a mixed sequence round");
            foreach (string name in names.Skip(1)) File.Copy(shortClip, Path.Combine(local, name));
            File.Copy(Sample(root, 9, 60), firstLocal, true);
            Check(Find(game).Length == 0, "local media missing audio");
            File.Copy(Sample(root, 9, 30, true), firstLocal, true);
            Check(Find(game).Length == 0, "local media wrong frame rate");
            File.Copy(longClip, firstLocal, true);
            foreach (string file in Directory.GetFiles(local)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
            Check(Find(game).Single().LocalNative, "publication after restart");
            string manual = Folder();
            Part(manual, 1, 1680, nine);
            Check(!Find(game).Single().LocalNative, "mixed sources cannot stream copy");
            Directory.Delete(manual, true);
            Directory.Delete(local, true);

            string partial = Folder();
            Part(partial, 2, 3680, seven);
            Part(partial, 8, 5680, seven);
            Part(Folder(), 3, 4680, seven);
            Check(Find(game).Length == 0, "joined unrelated partial exports");
            Part(partial, 5, 4680, seven);
            var nineOnly = Find(game).Single().Reels.Single();
            Check(nineOnly.Round == 9 && nineOnly.Cuts.Length == 3 && nineOnly.Cuts.All(c => c.Marks.Single() == 5),
                "sparse sequence numbers");
            Part(Folder(), 3, 1680, nine);
            Part(Folder(), 7, 1680, nine);
            Check(Find(game).Single().Reels.Select(r => r.Round).SequenceEqual([4, 9]), "deduplication");
            if (!OperatingSystem.IsWindows())
            {
                string link = Path.Combine(root, "link");
                Directory.CreateSymbolicLink(link, videos);
                Check(!PerfectSequences.Find(link, [game], Eligible, () => { }).Any(), "folder link");
            }
            bool cancelled = false;
            try { _ = PerfectSequences.Find(videos, [game], Eligible, () => throw new OperationCanceledException()).ToArray(); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "ignored cancellation");
            Console.WriteLine("OK: immediate local replay, delayed CSDM, global identity, complete rounds, media and deduplication");
        }
        finally { Directory.Delete(root, true); }
    }
}
