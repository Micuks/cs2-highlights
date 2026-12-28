using CsHighlights.Heat;
using CsHighlights.Player;
using System.Text.Json;
using static CsHighlights.History.EditQueue;

namespace CsHighlights.History;

// An explicit, finite list of earlier local exports can be re-recorded at
// native resolution. A pending replacement never hides the original movie.
internal static class FullHd
{
    // Version 2 only revisits HD films already delivered by version 1. It
    // requires a snapshot of each edition and cannot dispatch a game replay.
    internal sealed record Request(int Version, string Owner, string[] Files,
        Dictionary<string,string[]>? Prior = null);
    private sealed record Completed(string File, int Width, int Height, int Fps);

    internal static void Refresh(string root, string output, string player, IReadOnlyCollection<Game> all,
        Dictionary<string, Receipt> saved, Action check, Action<string[], string> run)
    {
        string request = Path.Combine(root, "hd-request.json");
        if (!File.Exists(request)) return;
        var wanted = JsonSerializer.Deserialize<Request>(HeatData.ReadSmall(request, 256<<10), Store.Json);
        if (wanted is not {Version:1 or 2, Files.Length: > 0 and <= 1200} || wanted.Owner != Store.Hash(player) ||
            wanted.Files.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException();
        bool remux=wanted.Version==2;
        if (remux && (wanted.Prior==null || wanted.Prior.Count!=wanted.Files.Length ||
            wanted.Files.Any(f=>!wanted.Prior.TryGetValue(f,out var expected) || expected is not { Length:3 } ||
                !expected.All(HeatData.Digest)))) throw new InvalidDataException();
        CheckDirectory(output);
        string folder = ChildDirectory(ChildDirectory(output,".work"),"fullhd");
        string incoming = ChildDirectory(folder,"incoming");
        string backups = ChildDirectory(folder,remux?"before-remux":"previous");
        var targets = all.Where(g => PerfectBackfill.IsPerfect(g) &&
            saved.TryGetValue(g.Id,out var receipt) && receipt.Exact &&
            g.Rounds().Select(r => r.Key).SequenceEqual(receipt.Rounds) &&
            g.File.Length == 68 && HeatData.Digest(g.File[..64]) && g.File[64..] is ".zip" or ".dem")
            .GroupBy(g => saved[g.Id].File).Where(g => g.Count()==1).ToDictionary(g => g.Key, g => g.Single());
        Dictionary<string,Plan>? incomingPlans = null;
        var pending = new List<ReplayMatch>();
        int ready=0, failed=0, waiting=0;
        var files = wanted.Files.Distinct().ToArray();
        var requested = files.Where(targets.ContainsKey).Select(f => targets[f].Id).ToHashSet(StringComparer.Ordinal);
        bool NeedsValidation(Game g) => requested.Contains(g.Id) &&
            !File.Exists(Path.Combine(backups,PerfectPlayback.Match(g).Key,"done.json"));
        foreach (var name in files)
        {
            check();
            if (!targets.TryGetValue(name, out var game) || name != Path.GetFileName(name))
            { failed++; continue; }
            var match = PerfectPlayback.Match(game);
            string keep = Path.Combine(backups,match.Key);
            if (File.Exists(Path.Combine(keep,"done.json"))) { ready++; continue; }
            try
            {
                if (Directory.Exists(keep)) RestorePartial(output,name,keep);
                if (remux)
                {
                    var marker=Path.Combine(folder,"previous",match.Key,"done.json");
                    var delivered=JsonSerializer.Deserialize<Completed>(HeatData.ReadSmall(marker,4096),Store.Json);
                    if (delivered!=new Completed(name,1920,1080,60)) throw new InvalidDataException("Original");
                }
                var movie = new Library(output,"").Find(name);
                if (movie == null || movie.Map != game.Map || movie.Rounds.Length != game.Rounds().Length ||
                    match.Rounds.Length != movie.Rounds.Length ||
                    Mp4.Resolution(Path.Combine(output,name)) != (remux?(1920,1080):(1280,720)))
                    throw new InvalidDataException();
                string input = Path.Combine(incoming,Guid.ParseExact(match.Key[..32],"N").ToString("D"));
                if (!Directory.Exists(input))
                {
                    if (remux) throw new InvalidDataException("Source");
                    pending.Add(match);
                    continue;
                }
                // Avoid re-opening completed HD movies on each history scan.
                // Match ticks against the entire catalog before restricting by request.
                incomingPlans ??= PerfectSequences.Find(incoming,all,NeedsValidation,check)
                    .Where(p => p.LocalNative).ToDictionary(p => p.Game.Id);
                if (incomingPlans.TryGetValue(game.Id,out var plan))
                {
                    // New parts are retained as the verified high resolution sources.
                    // A non-empty destination prevents the recorder from doing it twice.
                    ConvertMovie(plan,root,output,name,folder,ChildDirectory(backups,match.Key),check,run,
                        remux?wanted.Prior![name]:null);
                    ready++;
                }
                else waiting++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                failed++;
                AtomicJson(Path.Combine(root,"hd-error.json"),new {type=e.GetType().Name, code=e.HResult,
                    stage=e.Message is "Media" or "Source" or "Mix" or "Original" or "Conflict" ? e.Message : "other"});
            }
        }
        check();
        AtomicJson(Path.Combine(root,"hd-playback.json"),new {version=1, pending=pending.Count, matches=pending});
        AtomicJson(Path.Combine(root,"hd-status.json"),new {total=files.Length, ready, failed, waiting, pending=pending.Count,
            updated=DateTimeOffset.Now});
        if (failed==0) File.Delete(Path.Combine(root,"hd-error.json"));
    }

    private static string[] Versions(string root, string name) =>
        [Path.Combine(root,name), Path.Combine(root,"集锦",name), Path.Combine(root,"集锦","节奏版",name)];

    private static IEnumerable<(string Path, string Leaf)> Pairs(string root,string name)
    {
        int i = 0;
        foreach (var video in Versions(root,name))
        {
            yield return (video,i + ".mp4");
            yield return (Path.ChangeExtension(video,".json"),i + ".json");
            i++;
        }
    }

    // File.Replace is atomic per file. Recover from sharing violations (e.g.
    // playing the old film), an interrupted publish or a power cut.
    internal static void RestorePartial(string output, string name, string keep)
    {
        if (Path.GetFileName(name) != name || !name.EndsWith(".mp4",StringComparison.Ordinal))
            throw new InvalidDataException();
        CheckDirectory(keep);
        if (File.Exists(Path.Combine(keep,"done.json"))) return;
        foreach (var (path,leaf) in Pairs(output,name).Reverse())
        {
            string old = Path.Combine(keep,leaf);
            if (!File.Exists(old)) continue;
            CheckDirectory(Path.GetDirectoryName(path)!);
            if (File.GetAttributes(old).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            if (!Path.Exists(path))
            {
                File.Move(old,path,overwrite:false);
                continue;
            }
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            File.Replace(old,path,null);
        }
    }

    private static void ConvertMovie(Plan plan, string root, string output, string name, string folder,
        string keep, Action check, Action<string[],string> run, string[]? prior)
    {
        if (plan.Reels.SelectMany(r=>r.Cuts).Any(c=>Mp4.Resolution(c.Path)!=(1920,1080)))
            throw new InvalidDataException("Source");
        var current = Versions(output,name);
        var stamps = current.Select(Fingerprint).ToArray();
        if (prior!=null && !stamps.SequenceEqual(prior)) throw new IOException("Conflict");
        var expected = plan.Game.Rounds().Select(r => (r.Key, r.Count())).ToArray();
        void Require(string file, bool hd)
        {
            CheckDirectory(Path.GetDirectoryName(file)!);
            var film = new Library(Path.GetDirectoryName(file)!,"").Find(name);
            if (film == null || film.Map != plan.Game.Map || film.Fps != 60 ||
                !film.Rounds.Select(r => (r.Round,r.Kills)).SequenceEqual(expected) ||
                film.Rounds.Any(r => r.KillFrames.Length != r.Kills) ||
                Mp4.Resolution(file) != (hd ? (1920,1080) : (1280,720)) ||
                !Mp4.HasAudio(file) || Mp4.Video(file).Frames != film.TotalFrames)
                throw new InvalidDataException(hd ? "Media" : "Original");
        }
        foreach (var path in current) Require(path,prior!=null);
        string work = ChildDirectory(folder,Guid.NewGuid().ToString("N"));
        try
        {
            string movie = Path.Combine(work,name);
            var chapters = Render.Encode(plan.Reels,movie,args=>
            {
                // A second HD pass is useful only when it eliminates the
                // generation loss. Keep the old film if a cut requires encoding.
                if (prior!=null && args.Contains("libx264")) throw new InvalidDataException("Source");
                run(args,work);
            },native:true);
            AtomicJson(Path.ChangeExtension(movie,".json"),new { version=1,plan.Game.Map,fps=60,
                totalFrames=chapters.Sum(c=>c.Frames),rounds=chapters });
            EditQueue.Run(work,check,run);
            RhythmQueue.Run(work,Path.Combine(root,"Audio","Pulse.wav"),check,run,
                selectionFolder: ChildDirectory(ChildDirectory(output, ".work"), "rhythm"));
            foreach (var path in Versions(work,name)) { check(); Require(path,true); }
            if (!current.Select(Fingerprint).SequenceEqual(stamps)) throw new IOException("Conflict");
            check();
            try
            {
                foreach (var (source,dest) in Pairs(work,name).Zip(Pairs(output,name)))
                {
                    if (dest.Leaf.EndsWith(".json",StringComparison.Ordinal) &&
                        File.ReadAllBytes(source.Path).AsSpan().SequenceEqual(File.ReadAllBytes(dest.Path))) continue;
                    File.Replace(source.Path,dest.Path,Path.Combine(keep,dest.Leaf));
                }
                AtomicJson(Path.Combine(keep,"done.json"),new { file=name, width=1920, height=1080, fps=60 });
            }
            catch { RestorePartial(output,name,keep); throw; }
        }
        finally { Directory.Delete(work,true); }
    }
}
