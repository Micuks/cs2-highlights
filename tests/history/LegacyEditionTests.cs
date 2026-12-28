using System.Diagnostics;
using Library = CsHighlights.Player.Library;

namespace CsHighlights.History;

internal static class LegacyEditionTests
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException("Legacy edition: " + reason);
    }

    public static void Run()
    {
        string root = Directory.CreateTempSubdirectory("legacy-edition-").FullName;
        void Ffmpeg(string[] args)
        {
            var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, WorkingDirectory = root };
            foreach (string arg in args) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            child.WaitForExit();
            Check(child.ExitCode == 0, "FFmpeg failed");
        }

        try
        {
            string output = Path.Combine(root, "集锦");
            static string Name(int day) => $"2025-05-{day:D2} 06-00-00-000_de_test_4K_2R.mp4";
            static string Side(string file) => Path.ChangeExtension(file, ".json");
            string original = Path.Combine(root, Name(8));
            string copy = Path.Combine(output, Name(8));
            Ffmpeg(["-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=192x108:rate=60",
                "-f", "lavfi", "-i", "sine=frequency=3000:sample_rate=48000", "-t", "4", "-c:v", "libx264",
                "-threads:v", "1", "-preset", "ultrafast", "-bf", "0", "-g", "60", "-sc_threshold", "0",
                "-c:a", "aac", "-ar", "48000", "-ac", "2", original]);
            Chapter[] Index(int day, int second = 120, int total = 240)
            {
                string path = Path.Combine(root, Name(day));
                if (path != original) File.Copy(original, path);
                Chapter[] rounds = [new(4, 3, 0, second, []), new(9, 4, second, total - second, [])];
                Store.Save(Side(path), new { version = 1, map = "de_test", fps = 60, totalFrames = total, rounds });
                return rounds;
            }

            var chapters = Index(8);
            Index(7); // Not verified.
            Index(6, second: 121); // Chapter cannot start here.
            Index(5, total: 241);
            File.Copy(original, Path.Combine(root, Name(4))); // Missing index, even though verified.
            Index(3);
            var verified = new HashSet<string> { Name(8), Name(6), Name(5), Name(4), Name(3) };
            var media = File.ReadAllBytes(original);
            var index = File.ReadAllBytes(Side(original));
            int launches = 0;
            void Unexpected(string[] args, string work) => launches++;
            EditQueue.Run(root, () => { }, Unexpected);
            Check(!Directory.EnumerateFiles(output, "*.mp4").Any(), "unverified copy");

            string conflict = Path.Combine(output, Name(3));
            File.WriteAllText(conflict, "existing");
            string scratch = Path.Combine(root, ".work", "quickcut");
            bool cancelled = false;
            void InterruptCopy()
            {
                if (Directory.EnumerateFiles(scratch, "*.mp4", SearchOption.AllDirectories).Any())
                    throw new OperationCanceledException();
            }
            try { EditQueue.Run(root, InterruptCopy, Unexpected, verified); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled && !File.Exists(copy) && !File.Exists(Side(copy)) &&
                !Directory.EnumerateDirectories(scratch).Any(), "partial copy after cancellation");

            EditQueue.Run(root, () => { }, Unexpected, verified);
            var movie = new Library(output, "").Find(Name(8));
            Check(movie is { TotalFrames: 240, Rounds.Length: 2 } && movie.Rounds.All(c => c.KillFrames.Length == 0)
                && movie.Rounds[1] is { Round: 9, Kills: 4, StartFrame: 120 }, "invented or changed markers");
            Check(media.SequenceEqual(File.ReadAllBytes(copy)) && index.SequenceEqual(File.ReadAllBytes(Side(copy))),
                "copy differs from original");
            Check(File.ReadAllText(conflict) == "existing" && !File.Exists(Side(conflict)) &&
                Directory.EnumerateFiles(output, "*.mp4").Count() == 2 &&
                Enumerable.Range(4, 4).All(day => !File.Exists(Side(Path.Combine(output, Name(day))))),
                "invalid, unverified or conflicting recording published");
            var stamp = File.GetLastWriteTimeUtc(copy);
            EditQueue.Run(root, () => { }, Unexpected, verified);
            Check(launches == 0 && File.GetLastWriteTimeUtc(copy) == stamp, "unnecessary encode or replacement");

            string music = Path.Combine(AppContext.BaseDirectory, "Audio", "Pulse.wav");
            string rendered = Path.Combine(root, "rendered.mp4");
            var effects = Rhythm.Encode(copy, music, chapters, [30, 75, 180], rendered, args =>
            {
                Check(!args.Contains("rawvideo") && !args.Any(s => s.Contains("eq=brightness=")),
                    "unmarked footage requested motion analysis or impact effects");
                Ffmpeg(args);
            });
            Check(effects is { Hits: 0, AlignedHits: 0, Cuts: 1, AlignedCuts: 1, Transitions: 1, Swipes: 0 } &&
                Mp4.Video(rendered).Frames == 240, "only the real round boundary should be aligned");
            string pcm = Path.Combine(root, "rendered.pcm");
            Ffmpeg(["-nostdin", "-v", "error", "-i", rendered, "-map", "0:a:0", "-f", "s16le", "-ac", "1", pcm]);
            byte[] samples = File.ReadAllBytes(pcm);
            double tone = 0;
            for (int i = 0; i < 48000; i++)
                tone += BitConverter.ToInt16(samples, 2 * i) * Math.Sin(2 * Math.PI * i * 3000 / 48000);
            Check(Math.Abs(tone) / 48000 > 100, "missing original game audio");
            Check(media.SequenceEqual(File.ReadAllBytes(original)) && index.SequenceEqual(File.ReadAllBytes(Side(original))),
                "original recording modified");
            Console.WriteLine("OK: verified legacy recordings, safe copies, real round boundaries and game audio");
        }
        finally { Directory.Delete(root, true); }
    }
}
