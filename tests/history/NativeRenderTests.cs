using System.Diagnostics;

namespace CsHighlights.History;

internal static class NativeRenderTests
{
    private static void Check(bool ok)
    {
        if (!ok) throw new Exception("Native render validation failed");
    }

    private static string Ffmpeg(params string[] args)
    {
        var info = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var result = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Check(process.ExitCode == 0);
        return result;
    }

    private static IEnumerable<string> Frames(string path) =>
        Ffmpeg("-v", "error", "-threads", "1", "-i", path, "-map", "0:v:0", "-f", "framemd5", "-")
            .Split('\n').Where(row => row.StartsWith('0')).Select(row => row.Split(',')[^1].Trim());

    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("native-render-").FullName;
        try
        {
            string Sample(string name, string duration, string bFrames = "0", string size = "1280x720")
            {
                var path = Path.Combine(root, name + ".mp4");
                Ffmpeg("-v", "error", "-nostdin", "-f", "lavfi", "-i", $"testsrc2=size={size}:rate=60", "-f", "lavfi",
                    "-i", "sine=sample_rate=48000", "-t", duration, "-c:v", "libx264", "-crf", "16", "-g", "60",
                    "-bf", bFrames, "-preset", "veryfast", "-pix_fmt", "yuv420p", "-threads:v", "2", "-c:a", "aac",
                    "-b:a", "192k", "-ar", "48000", "-ac", "2", "-movflags", "+faststart", path);
                return path;
            }
            var first = Sample("first", "1.216667");
            var second = Sample("second", "1.983333");
            var a = new Cut(first, 0, 73d / 60, [.1, .5, 1]);
            var b = new Cut(second, 0, 119d / 60, [.2, .6, .8]);
            Reel[] reels = [new(1, [a]), new(3, [b])];
            var result = Path.Combine(root, "result.mp4");
            int copies = 0;
            var chapters = Render.Encode(reels, result, args =>
            {
                Check(!args.Contains("libx264"));
                if (args.Contains("pcm_s16le") && args.Contains("copy")) copies++;
                Ffmpeg(args);
            }, native: true);
            Check(copies == 2 && chapters[1].StartFrame == 73 && chapters[1].KillFrames.SequenceEqual([85, 109, 121]));
            Check(Mp4.HasAudio(result) && Frames(result).SequenceEqual(Frames(first).Concat(Frames(second))));
            Check(Mp4.Resolution(result) == (1280,720));
            string high = Sample("hd", "1.216667", size: "1920x1080");
            var hd = Path.Combine(root, "native1080.mp4");
            Render.Encode([new(1,[a with {Path=high}])],hd,args =>
            {
                Check(!args.Contains("libx264"));
                Ffmpeg(args);
            },native:true);
            Check(Mp4.Resolution(hd) == (1920,1080) && Frames(hd).SequenceEqual(Frames(high)));
            var normalized = Path.Combine(root, "normalized1080.mp4");
            Render.Encode([new(1,[a with {Path=high}])],normalized,args=>Ffmpeg(args));
            Check(Mp4.Resolution(normalized) == (1920,1080) && Mp4.Video(normalized).Frames==73);

            // Cross-check that even the first cut would be normalized if just
            // the last cut had incompatible metadata or a partial timeline.
            void Fallback(Cut last, bool native = true)
            {
                try
                {
                    Render.Encode([new(1, [a]), new(3, [last])], result, args =>
                    {
                        Check(args.Contains("libx264"));
                        throw new OperationCanceledException("test");
                    }, native);
                    throw new Exception("Cancellation swallowed");
                }
                catch (OperationCanceledException e) when (e.Message == "test") { }
            }
            Fallback(b, native: false);
            Fallback(b with { Duration = 1.5 });
            Fallback(b with { Start = .25, Duration = 1.5 });
            Fallback(b with { Path = Sample("reordered", "1.983333", "2") });
            Fallback(b with { Path = Sample("small", "1.983333", size: "320x180") });
            int attempts = 0;
            var fallback = Path.Combine(root, "retried.mp4");
            var retry = Render.Encode(reels, fallback, args =>
            {
                if (attempts++ == 0)
                {
                    Check(args.Contains("copy"));
                    throw new InvalidDataException("Simulate rejected stream copy");
                }
                if (args.Contains("pcm_s16le")) Check(args.Contains("libx264"));
                Ffmpeg(args);
            }, native: true);
            Check(attempts == 4 && Mp4.HasAudio(fallback) && Mp4.Video(fallback).Frames == 192 &&
                retry[1].KillFrames.SequenceEqual(chapters[1].KillFrames));
        }
        finally { Directory.Delete(root, true); }
    }
}
