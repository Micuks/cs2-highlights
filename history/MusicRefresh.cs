using CsHighlights.Player;
using static CsHighlights.History.EditQueue;

namespace CsHighlights.History;

// Opt-in migration of a fixed snapshot. Regular idle scans never replace existing media.
internal static class MusicRefresh
{
    internal sealed record Request(string Name, long Bytes, long Ticks, bool Moment);
    internal static void Run(string folder, Idle idle)
    {
        string path = Path.Combine(folder, "music-refresh-v1.json");
        var request = new FileInfo(path);
        if (!request.Exists || request.Attributes.HasFlag(FileAttributes.ReparsePoint) || request.Length > 1048576)
            throw new InvalidDataException();
        var items = Store.Read<Request[]>(path);
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (!Path.IsPathFullyQualified(videos)) throw new InvalidDataException();
        var drive = new DriveInfo(Path.GetPathRoot(videos)!);
        void Check()
        {
            idle.Check();
            if (drive.AvailableFreeSpace < 12L << 30) throw new OperationCanceledException();
        }
        string exe = Path.Combine(Directory.GetParent(folder)!.FullName, "ffmpeg.exe");
        Refresh(Path.Combine(videos,"CS2 Highlights"), Path.Combine(folder,"Audio","Pulse.wav"),
            items, Check, (args, work) => idle.Run(exe,args,work,TimeSpan.FromMinutes(3)));
    }

    internal static void Refresh(string root, string music, Request[] items, Action check, Action<string[],string> run)
    {
        check();
        var tracks = SoundtrackPlan.Available(music);
        if (tracks.Count < 2) throw new InvalidDataException();
        var requested = items.ToDictionary(i => i.Name);
        string cuts = Path.Combine(root,"集锦"), output = Path.Combine(cuts,"节奏版");
        CheckDirectory(output);
        string scratch = ChildDirectory(ChildDirectory(root,".work"),"rhythm");
        string backups = ChildDirectory(scratch,"before-music-v1");
        var originals = new Library(root,"");
        var edits = new Library(cuts,"");
        var mixes = new Library(output,"");
        var movies = edits.List().Where(m => m.Rounds.Length > 0).ToArray();
        var plan = SoundtrackPlan.Plan(movies,tracks.Keys.ToArray(),scratch);
        int kept = 0, replaced = 0, skipped = 0, failed = 0;
        string? error = null;
        void Status(bool active) => AtomicJson(Path.Combine(scratch,"refresh-status.json"),
            new { active, total = items.Length, kept, replaced, skipped, failed, error });
        try
        {
            foreach (var movie in movies.OrderByDescending(m => m.WrittenUtc))
            {
                if (!requested.TryGetValue(movie.Name, out var item)) continue;
                check();
                Status(true);
                try
                {
                    string id = plan[movie.Name];
                    if (id == Soundtrack.Pulse.Name) { kept++; continue; }
                    string backup = Path.Combine(backups, movie.Name);
                    if (Path.Exists(backup)) { skipped++; continue; }
                    string target = mixes.FileFor(movie.Name), source = edits.FileFor(movie.Name);
                    var old = new FileInfo(target);
                    if (old.Length != item.Bytes || old.LastWriteTimeUtc.Ticks != item.Ticks ||
                        !RhythmQueue.SameIndex(movie, mixes.Find(movie.Name))) throw new InvalidDataException();
                    string before = Fingerprint(target), input = Fingerprint(source);
                    using var media = File.OpenRead(source);
                    using var index = File.OpenRead(Path.ChangeExtension(source,".json"));
                    using var side = File.OpenRead(Path.ChangeExtension(target,".json"));
                    if (!System.Security.Cryptography.SHA256.HashData(index).SequenceEqual(
                        System.Security.Cryptography.SHA256.HashData(side))) throw new InvalidDataException();
                    RhythmQueue.Verify(source,movie);
                    var keys = RhythmQueue.Verify(target,movie);
                    var chapters = movie.Rounds.Select(RhythmQueue.ToChapter).ToArray();
                    var boundaries = RhythmQueue.Boundaries(originals,movie);
                    string work = ChildDirectory(scratch,Guid.NewGuid().ToString("N"));
                    try
                    {
                        string temp = Path.Combine(work,movie.Name);
                        Rhythm.Encode(source,tracks[id],chapters,boundaries,temp,args => run(args,work),
                            check,item.Moment,visuals:target);
                        check();
                        if (!Mp4.HasAudio(temp) || Mp4.Resolution(temp) != Mp4.Resolution(target) ||
                            !keys.SequenceEqual(RhythmQueue.Verify(temp,movie))) throw new InvalidDataException();
                        CheckDirectory(output);
                        CheckDirectory(backups);
                        if (Fingerprint(target) != before || Fingerprint(source) != input || Path.Exists(backup))
                            throw new IOException("Changed input");
                        File.Replace(temp,target,backup);
                        replaced++;
                    }
                    finally { Directory.Delete(work,recursive:true); }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { failed++; error = $"{e.GetType().Name} 0x{e.HResult:X8}"; }
            }
        }
        finally { Status(false); }
        if (failed != 0 || kept+replaced+skipped != items.Length) throw new InvalidDataException("Incomplete refresh");
    }
}
