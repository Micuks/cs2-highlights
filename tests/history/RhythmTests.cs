using System.Diagnostics;
using Library = CsHighlights.Player.Library;

namespace CsHighlights.History;

internal static class RhythmTests
{
    private const int Pixels = 120 * 68, EditedFrames = 871;

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException("Rhythm: " + message);
    }

    private static void Ffmpeg(string[] args, string work)
    {
        var info = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, WorkingDirectory = work };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        process.WaitForExit();
        Check(process.ExitCode == 0, $"FFmpeg exited with {process.ExitCode}");
    }

    // Decode small luma frames for comparisons across encodes and stream-copy exports.
    private static byte[] Frames(string input, string root, string label, int count)
    {
        string data = Path.Combine(root, label + ".gray");
        Ffmpeg(["-nostdin", "-v", "error", "-xerror", "-threads", "1", "-filter_threads", "1",
            "-i", input, "-map", "0:v:0", "-vf", "scale=120:68", "-pix_fmt", "gray",
            "-threads:v", "1", "-f", "rawvideo", data], root);
        var frames = File.ReadAllBytes(data);
        Check(frames.Length == count * Pixels, label + " decoded frame count");
        return frames;
    }

    private static void CheckPictures(byte[] source, byte[] output)
    {
        double Difference(int frame, int offset = 0)
        {
            int sum = 0;
            for (int i = frame * Pixels; i < (frame + 1) * Pixels; i++)
                sum += Math.Abs(source[i + offset * Pixels] - output[i]);
            return sum / (double)Pixels;
        }
        // Sample each retained shot away from the cuts and impact effects.
        // A delayed filter can produce the right frame count with the wrong
        // pictures. Use the median over moving frames to ignore isolated blur.
        foreach (int first in new[] { 82, 212, 536, 687 })
        {
            double Score(int offset) => Enumerable.Range(0, 11)
                .Select(i => Difference(first + 3 * i, offset)).Order().ElementAt(5);
            int closest = Enumerable.Range(-6, 13).MinBy(Score);
            Check(closest == 0, $"frame {first} region matches source offset {closest}");
        }
        foreach (int cut in new[] { 151, 424, 604 })
        {
            // Compare corresponding moving frames. A plain lossy transcode also
            // changes pixels, so measure that baseline away from each cut.
            double baseline = (Difference(cut - 36) + Difference(cut + 36)) / 2;
            double peak = Enumerable.Range(cut - 5, 11).Max(frame => Difference(frame));
            Check(peak > baseline + 1, $"no distinct transition at {cut}: {peak:F2} vs {baseline:F2}");
        }
    }

    private static void CheckMix(string movie, string root)
    {
        string audio = Path.Combine(root, "mix.pcm");
        Ffmpeg(["-nostdin", "-v", "error", "-xerror", "-threads", "1", "-i", movie,
            "-map", "0:a:0", "-c:a", "pcm_s16le", "-f", "s16le", audio], root);
        byte[] pcm = File.ReadAllBytes(audio);
        const int samples = EditedFrames * 800;
        Check(pcm.Length >= samples * 4 && pcm.Length < (samples + 1024) * 4, "audio duration or channel count");
        // The first round was silent. In the second, the 3 kHz test tone must
        // survive mixing even when the background track is louder.
        double level = 0, real = 0, imaginary = 0;
        for (int i = 0; i < 48000; i++)
        {
            level += Math.Abs((int)BitConverter.ToInt16(pcm, (215 * 800 + i) * 4));
            short sample = BitConverter.ToInt16(pcm, (680 * 800 + i) * 4);
            double phase = 2 * Math.PI * i * 3000 / 48000;
            real += sample * Math.Cos(phase);
            imaginary += sample * Math.Sin(phase);
        }
        Check(level / 48000 > 40, "no music in the silent interval");
        Check(Math.Sqrt(real * real + imaginary * imaginary) / 48000 > 100, "missing source audio");
    }

    public static async Task Run()
    {
        string music = Path.Combine(AppContext.BaseDirectory, "Audio", "Pulse.wav");
        Check(File.Exists(music), "missing bundled track");
        string root = Directory.CreateTempSubdirectory("rhythm-").FullName;
        try
        {
            const string name = "2025-03-02 10-00-00-000_de_test_4K_2R.mp4";
            const string older = "2025-03-01 10-00-00-000_de_test_4K_2R.mp4";
            string source = Path.Combine(root, name);
            string quick = Path.Combine(root, "集锦", name);
            string folder = Path.Combine(root, "集锦", "节奏版");
            string movie = Path.Combine(folder, name);
            static string Index(string path) => Path.ChangeExtension(path, ".json");

            Ffmpeg(["-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=480x270:rate=60",
                "-f", "lavfi", "-i", "sine=frequency=3000:sample_rate=48000,adelay=8550", "-t", "17",
                "-c:v", "libx264", "-threads:v", "1", "-preset", "ultrafast", "-bf", "0", "-g", "60",
                "-sc_threshold", "0", "-forced-idr", "1", "-force_key_frames", "expr:eq(n,513)",
                "-c:a", "aac", "-ar", "48000", "-ac", "2", source], root);
            // Keep [0,151), [240,513), [513,693), [753,1020). Round 11
            // starts at frame 424, whose timestamp rounds up to 7.066667 s.
            // The 871-frame mix also ends partway through an AAC packet.
            Chapter[] rounds = [new(4, 3, 0, 513, [34, 60, 449]), new(11, 4, 513, 507, [565, 602, 602, 955])];
            Store.Save(Index(source), new { version = 1, map = "de_test", fps = 60, totalFrames = 1020, rounds });
            EditQueue.Run(root, () => { }, Ffmpeg);
            byte[] sidecar = File.ReadAllBytes(Index(quick));
            string old = Path.Combine(root, "集锦", older);
            File.Copy(quick, old);
            File.Copy(Index(quick), Index(old));
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddMinutes(1));

            // Interrupt between jobs. The first published result must be the
            // newest match, even though the older file was copied more recently.
            bool cancelled = false;
            void StopAfterOne()
            {
                if (File.Exists(movie) || File.Exists(Path.Combine(folder, older))) throw new OperationCanceledException();
            }
            try { RhythmQueue.Run(root, music, StopAfterOne, Ffmpeg); }
            catch (OperationCanceledException) { cancelled = true; }
            var library = new Library(folder, "ffmpeg");
            Check(cancelled && library.List() is [{ Name: name, TotalFrames: EditedFrames, Rounds.Length: 2 }],
                "newest first, " + File.ReadAllText(Path.Combine(folder, "status.json")));
            Check(sidecar.SequenceEqual(File.ReadAllBytes(Index(movie))), "changed chapter or kill markers");
            var video = Mp4.Video(movie);
            Check(video.Frames == EditedFrames && Math.Abs(video.Duration * 60 - EditedFrames) < .01 &&
                video.Keys.Contains(0) && video.Keys.Any(t => Math.Abs(t * 60 - 424) < .01), "duration or chapter IDR");
            byte[] edited = Frames(movie, root, "edited", EditedFrames);
            CheckPictures(Frames(quick, root, "source", EditedFrames), edited);
            CheckMix(movie, root);
            foreach (var chapter in library.List().Single().Rounds)
            {
                string export = await library.ExportAsync(name, chapter.Round);
                var frames = Frames(export, root, "round" + chapter.Round, chapter.Frames);
                Check(frames.AsSpan().SequenceEqual(edited.AsSpan(chapter.StartFrame * Pixels, frames.Length)),
                    $"wrong exported frames in round {chapter.Round}");
            }

            File.Delete(old);
            File.Delete(Index(old));
            int launches = 0;
            var stamp = File.GetLastWriteTimeUtc(movie);
            RhythmQueue.Run(root, music, () => { }, (_, _) => { launches++; throw new Exception("Duplicate job"); });
            Check(launches == 0 && File.GetLastWriteTimeUtc(movie) == stamp && library.List().Length == 1,
                "completed job reran");
            var archive = Path.Combine(root, ".work", "rhythm", "before-music-v1", name);
            var request = new MusicRefresh.Request(name, new FileInfo(movie).Length, stamp.Ticks, false);
            var hash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(movie));
            var choices = Path.Combine(root, ".work", "rhythm", "soundtracks-v1.json");
            string previousMusic = Store.Read<Dictionary<string,string>>(choices)[name];
            Store.Save(choices,new Dictionary<string,string> { [name] = previousMusic == "Orbit" ? "Rift" : "Orbit" });
            void Refresh(Action<string[],string> run) => MusicRefresh.Refresh(root,music,[request],()=>{},run);
            try { Refresh((_,_) => throw new OperationCanceledException()); }
            catch (OperationCanceledException) { }
            Check(!File.Exists(archive) && File.GetLastWriteTimeUtc(movie)==stamp,"interrupted remix");
            Refresh(Ffmpeg);
            Check(File.Exists(archive) && hash.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(archive))) &&
                !hash.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(movie))),"audio replacement and rollback copy");
            Check(edited.SequenceEqual(Frames(movie,root,"remix",EditedFrames)) &&
                sidecar.SequenceEqual(File.ReadAllBytes(Index(movie))),"remix changed video or index");
            File.Delete(Path.Combine(root, "mix.pcm"));
            CheckMix(movie,root);
            Refresh((_,_)=>throw new Exception("duplicate refresh"));
            Console.WriteLine("OK: soundtrack replacement, interruption, rollback copy and frame identity");
            Console.WriteLine("OK: rhythm transitions, music and game audio, exact chapters, newest first and reruns");
        }
        finally { Directory.Delete(root, true); }
    }
}
