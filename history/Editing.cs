using System.Globalization;
using CsHighlights.Player;

namespace CsHighlights.History;

// Independent of the Demo database. The original recorder and playback run in separate processes.
internal static class Editing
{
    public static void Run(string home, Idle idle, PerfectBackfill? perfect = null)
    {
        idle.Check();
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (!Path.IsPathFullyQualified(videos)) return;
        string root = Path.Combine(videos, "CS2 Highlights");
        if (!Directory.Exists(root)) return;
        var drive = new DriveInfo(Path.GetPathRoot(videos)!);
        void Check()
        {
            idle.Check();
            if (drive.AvailableFreeSpace < 12L * 1024 * 1024 * 1024) throw new OperationCanceledException();
        }
        void RunFfmpeg(string[] args, string work) =>
            idle.Run(Path.Combine(home, "ffmpeg.exe"), args, work, TimeSpan.FromMinutes(3));
        try
        {
            var verifiedMatches = perfect?.NativeNames;
            EditQueue.Run(root, Check, RunFfmpeg, verifiedMatches);
            var dir = Path.Combine(root, "集锦");
            var covers = Store.DirectoryAt(Path.Combine(dir, "封面"));
            foreach (var movie in new Library(dir, "").List())
            {
                var frame = movie.Rounds.SelectMany(c => c.KillFrames).FirstOrDefault(-1);
                if (frame < 0 && verifiedMatches?.Contains(movie.Name) == true)
                    frame = Math.Min(120, movie.TotalFrames / 2);
                string cover = Path.Combine(covers, Path.ChangeExtension(movie.Name, ".jpg"));
                if (frame < 0 || Path.Exists(cover)) continue;
                Check();
                string temp = Path.Combine(covers, "." + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    string time = (Math.Max(0, frame - 6) / (double)movie.Fps).ToString("F6", CultureInfo.InvariantCulture);
                    RunFfmpeg(["-nostdin",
                        "-v",
                        "error",
                        "-n",
                        "-xerror",
                        "-threads",
                        "1",
                        "-filter_threads",
                        "1",
                        "-ss",
                        time,
                        "-protocol_whitelist",
                        "file",
                        "-f",
                        "mov",
                        "-i",
                        Path.Combine(dir, movie.Name),
                        "-map",
                        "0:v:0",
                        "-an",
                        "-sn",
                        "-dn",
                        "-map_metadata",
                        "-1",
                        "-frames:v",
                        "1",
                        "-vf",
                        "scale=480:270:flags=fast_bilinear",
                        "-c:v",
                        "mjpeg",
                        "-q:v",
                        "4",
                        "-threads:v",
                        "1",
                        "-f",
                        "image2",
                        "-update",
                        "1",
                        temp], covers);
                    Check();
                    if (new FileInfo(temp).Length is > 0 and < 1048576) File.Move(temp, cover);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { /* Missing artwork never hides a verified movie. */ }
                finally { File.Delete(temp); }
            }
            RhythmQueue.Run(root, Path.Combine(home, "history", "Audio", "Pulse.wav"), Check, RunFfmpeg, perfect?.MomentNames);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            // Preserve the separate backfill operation if a destination is unavailable.
            Store.Save(Path.Combine(home, "history", "edit-error.json"), new { error = e.GetType().Name, e.HResult });
        }
    }
}
