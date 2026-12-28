using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CsHighlights.History;

internal static class Program
{
    [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 1;
        SetErrorMode(0x8003);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        try
        {
            // This short-lived child waits for the parent to put it inside the
            // capped job. It never acquires the worker lock or runs other tasks.
            if (args is ["--analyze", var demo]) return DemoAnalyzer.Start(folder, demo);
            using var self = Process.GetCurrentProcess();
            self.PriorityClass = ProcessPriorityClass.Idle;
            using var idle = new Idle(Directory.GetParent(folder)!.FullName);
            bool local = args is ["--finish-local"];
            using var single = HistoryLease.Acquire(folder, local ? idle.Check : null);
            if (args is ["--check-idle"]) return idle.Available() ? 0 : 3;
            if (args is ["--refresh-music"]) { MusicRefresh.Run(folder, idle); return 0; }
            if (args is ["--edit-only"])
            {
                Editing.Run(Directory.GetParent(folder)!.FullName, idle);
                return 0;
            }
            Backfill worker;
            try { worker = new Backfill(folder, idle); }
            catch
            {
                if (args.Length == 0) Editing.Run(Directory.GetParent(folder)!.FullName, idle);
                throw;
            }
            if (args is ["--inventory"]) worker.Inventory();
            else if (local) worker.FinishLocal();
            else if (args.Length == 0)
            {
                worker.Run();
                ProSync.TryRun(folder, idle.Check);
            }
            else return 2;
            return 0;
        }
        catch (OperationCanceledException) { return args is ["--finish-local"] ? 3 : 0; }
        catch (Exception e)
        {
            try { Store.Save(Path.Combine(folder, "problem.json"), new { error = e.GetType().Name, e.HResult, time = DateTime.Now }); }
            catch { }
            return 1;
        }
    }
}

internal sealed class Backfill
{
    private readonly string root, home, output, cache, jobs, videos, player, analyzer;
    private readonly Idle idle;
    private readonly Catalog catalog = new();
    private readonly ReplayHost replay;
    private ReplayMatch[] playback = [];
    private readonly Dictionary<string, Receipt> saved = new();
    private readonly Snapshot options;
    private readonly string pw = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Wmpvp");
    private PerfectReports reports = new();
    private PerfectBackfill perfect = null!;
    private HeatWorker? heat;
    private readonly HashSet<string> dated = [];
    private readonly DateTimeOffset through;
    private readonly PerfectBatch? request;

    public Backfill(string root, Idle idle)
    {
        this.root = root;
        request = PerfectBatch.Pending(root, DateTimeOffset.Now);
        through = request?.Through ?? DateTimeOffset.Now;
        home = Directory.GetParent(root)!.FullName;
        cache = Path.Combine(root, "cache");
        jobs = Path.Combine(root, "completed");
        videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        output = Path.Combine(videos, "CS2 Highlights");
        this.idle = idle;
        options = Store.Read<Snapshot>(Path.Combine(root, "options.json"));
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        using var settings = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(profile, ".csdm", "settings.json")));
        player = settings.RootElement.GetProperty("pinnedPlayerSteamId").ToString();
        if (!Regex.IsMatch(player, @"\A[0-9]{17}\z") || Store.Hash(player) != options.PlayerHash ||
            !Path.IsPathFullyQualified(videos) || !Path.IsPathFullyQualified(options.Replays))
            throw new InvalidDataException();
        analyzer = DemoAnalyzer.Executable(root);
        replay = new ReplayHost(root, player);
    }

    private Plan[] Load(Action check)
    {
        string seed = Path.Combine(root, "seed.json");
        var games = File.Exists(seed) ? Store.Read<Game[]>(seed) : [];
        reports = PerfectReports.Load(pw, options.Replays, root, player, check);
        dated.UnionWith(games.Where(Pw).Select(g => g.Id));
        catalog.Discover(games, options.Replays, Path.Combine(pw, "demo"), cache, check, Path.Combine(root, "perfect-import"),
            file => DemoCleanup.Published(root, player, file));
        // Use the actual report date whenever the archive name has a verified association.
        DateTimeOffset MatchTime(Pending item) => reports.ForDemo(item.File.Name)?.Start ??
            item.Seed?.Date ?? item.File.LastWriteTimeUtc;
        catalog.Pending.Sort((a, b) => MatchTime(b).CompareTo(MatchTime(a)));
        foreach (var g in catalog.Games.Values)
        {
            string f = Job(g);
            if (File.Exists(f)) saved[g.Id] = Store.Read<Receipt>(f);
            else if (File.Exists(f + ".failed") && File.GetLastWriteTimeUtc(f + ".failed") > DateTime.UtcNow.AddDays(-1))
                catalog.Errors.Add(g.Id);
        }
        return Plans(check);
    }
    private Plan[] Plans(Action check)
    {
        perfect = new PerfectBackfill(reports, through);
        foreach (var game in catalog.Games.Values.Where(Pw).ToArray())
        {
            var identified = perfect.Identify(game, dated.Contains(game.Id));
            catalog.Games[game.Id] = identified;
            if (saved.TryGetValue(game.Id, out var old) && File.Exists(Path.Combine(output, old.File)))
                perfect.Rendered(identified, old);
        }
        string gameDir = Directory.GetParent(options.Replays)?.FullName ?? options.Replays;
        perfect.MatchRecordings(home, output, gameDir, player,
            saved.Values.Select(s => s.File).ToHashSet(StringComparer.OrdinalIgnoreCase), check);
        perfect.MatchMoments(output, player, check);
        var sources = new List<Source>();
        foreach (var source in Source.Find(Path.Combine(videos, "Counter-strike 2")))
        {
            check();
            sources.Add(source);
        }
        // Resolve identity against all platforms before filtering by date.
        // Never let an ambiguous 5E folder become a match by discarding 5E first.
        var plans = catalog.Match(sources).Where(p => !Pw(p.Game) || (!p.Exact && perfect.Eligible(p.Game)));
        var parts = PerfectSequences.Find(Path.Combine(videos, "Counter-strike 2"), catalog.Games.Values,
            perfect.Eligible, check);
        return parts.Concat(plans).GroupBy(p => p.Game.Id)
            .Select(g => g.OrderByDescending(p => p.Exact).ThenByDescending(p => p.Reels.Length).First())
            .OrderByDescending(p => Pw(p.Game)).ThenByDescending(p => p.Game.Date).ToArray();
    }

    // No game, parser, editor, player or child processes for an explicit diagnostic.
    public void Inventory()
    {
        var plans = Load(() => { });
        if (!File.Exists(Path.Combine(root, "status.json"))) Update(false, true);
        Store.Save(Path.Combine(root, "inventory.json"), new
        {
            perfectRecent = perfect.Counts,
            catalog.TotalDemos,
            pending = catalog.Pending.Count,
            known = catalog.Games.Count,
            rounds = catalog.Games.Values.Sum(g => g.Rounds().Length),
            plans = plans.Select(p => new { p.Game.Map, p.Exact, rounds = p.Reels.Select(r => r.Round) })
        });
    }

    private string Job(Game game) => Path.Combine(jobs, Store.Hash(game.Id) + ".json");
    private static bool Pw(Game game) => PerfectBackfill.IsPerfect(game);

    private void Update(bool active, bool queue = false)
    {
        var eligible = catalog.Games.Values.Where(g => (catalog.Demos.Contains(g.File) || saved.ContainsKey(g.Id)) &&
            (!Pw(g) || perfect.Imported(g)) && g.Rounds().Length > 0).OrderByDescending(g => g.Date).ToArray();
        int complete = eligible.Count(g => saved.ContainsKey(g.Id) ||
            (Pw(g) && !perfect.Eligible(g)));
        if (queue)
        {
            playback = PerfectPlayback.Save(root, catalog.Games.Values.Where(g => catalog.Demos.Contains(g.File)), perfect, saved);
            var finished = catalog.Games.Values.Where(g => saved.ContainsKey(g.Id)).Select(g => new
            {
                g.Source,
                saved[g.Id].File,
                saved[g.Id].Exact,
                missing = g.Rounds().Select(r => r.Key).Except(saved[g.Id].Rounds).ToArray(),
                missingCount = 0,
                proof = (string?)null
            });
            Store.Save(Path.Combine(root, "finished.json"), finished.Concat(perfect.Movies.Select(r => new
            {
                Source = "perfectworld",
                File = r.File!,
                Exact = false,
                missing = Array.Empty<int>(),
                missingCount = Math.Max(0, r.Expected - r.Available),
                proof = r.Proof
            })));
            Store.Save(Path.Combine(root, "perfect-world.json"), new
            {
                summary = perfect.Counts,
                badInputs = reports.BadInputs,
                matches = perfect.Items
            });
            Store.Save(Path.Combine(root, "queue.json"), eligible.Select(g => new
            {
                g.Date,
                g.Map,
                g.Source,
                g.Rate,
                g.Id,
                video = saved.GetValueOrDefault(g.Id)?.File,
                exact = saved.GetValueOrDefault(g.Id)?.Exact,
                rounds = g.Rounds().Select(r => new
                {
                    round = r.Key,
                    ticks = r.Select(k => k.Tick),
                    rendered = saved.GetValueOrDefault(g.Id)?.Rounds.Contains(r.Key) ?? false
                })
            }));
        }
        Store.Save(Path.Combine(root, "status.json"), new
        {
            active,
            playback = replay.Progress(playback),
            perfectRecent = perfect.Counts,
            pending = catalog.Pending.Count,
            ready = complete,
            waiting = eligible.Length - complete,
            failed = catalog.Errors.Count,
            rounds = eligible.Sum(g => g.Rounds().Length),
            perfectWorld = catalog.Games.Values.Count(Pw),
            known = catalog.Games.Count,
            catalog.TotalDemos,
            partial = eligible.Count(g => saved.TryGetValue(g.Id, out var r) && r.Rounds.Length < g.Rounds().Length),
            sources = catalog.Games.Values.GroupBy(g => g.Source).ToDictionary(g => g.Key, g => g.Count())
        });
    }

    private void Check()
    {
        idle.Check();
        foreach (var path in new[] { output, root })
            if (new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace < 12L * 1024 * 1024 * 1024)
                throw new OperationCanceledException();
    }

    private void Analyze(Pending pending, string dir)
    {
        if (!File.Exists(analyzer)) throw new FileNotFoundException();
        long size = pending.File.Length;
        DateTime changed = pending.File.LastWriteTimeUtc;
        using var input = new FileStream(pending.File.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        string demo = PerfectWorld.Prepare(pending.File, input, dir, idle.Check);
        SpatialReplay? spatial = null;
        Game? game = null;
        if (heat is { Installed: true })
        {
            try
            {
                spatial = heat.Parse(demo, dir);
                game = spatial.CatalogGame(pending.File.Name, changed);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { spatial = null; } // Preserve ordinary clipping if the optional sampler fails.
        }
        if (game == null)
        {
            idle.Run(Path.Combine(root, "HighlightsHistory.exe"), ["--analyze", demo],
                dir, TimeSpan.FromMinutes(3), input: [1], parser: true);
            var path = Directory.EnumerateFiles(dir, "*.json").Single(p => Path.GetFileName(p) != "spatial.json");
            game = Game.FromDemo(path, player, pending.File.Name, changed);
        }
        if (pending.Seed?.Id == game.Id)
        {
            game = game with { Date = pending.Seed.Date };
            dated.Add(game.Id);
        }
        Check();
        pending.File.Refresh();
        if (size != pending.File.Length || changed != pending.File.LastWriteTimeUtc) throw new IOException();
        Store.Save(pending.Cache, game);
        catalog.Games.TryAdd(game.Id, game);
        if (spatial != null)
        {
            try { heat!.Accept(game, spatial); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { /* Next idle pass will retry via ParsedFiles. */ }
        }
    }

    private void Export(Plan plan, string temp)
    {
        var game = plan.Game;
        string stub = game.Date.LocalDateTime.ToString("yyyy-MM-dd HH-mm-ss-fff", CultureInfo.InvariantCulture);
        string name = $"{stub}_{game.Map}_{plan.Reels.Max(r => r.Cuts.Sum(c => c.Marks.Length))}K_{plan.Reels.Length}R.mp4";
        string final = Path.Combine(output, name);
        string index = Path.ChangeExtension(final, ".json");
        string movie = Path.Combine(temp, "render.mp4");
        string side = Path.ChangeExtension(movie, ".json");
        if (File.Exists(final) || File.Exists(index)) throw new IOException();
        var chapters = Render.Encode(plan.Reels, movie, args =>
            idle.Run(Path.Combine(home, "ffmpeg.exe"), args, temp, TimeSpan.FromMinutes(6)), native: plan.LocalNative);
        Check();
        Store.Save(side, new { version = 1, game.Map, fps = 60, totalFrames = chapters.Sum(c => c.Frames), rounds = chapters });
        File.Move(side, index);
        try { File.Move(movie, final); }
        catch { File.Delete(index); throw; }
        var receipt = new Receipt(name, chapters.Select(c => c.Round).ToArray(), plan.Exact);
        Store.Save(Job(game), receipt);
        saved[game.Id] = receipt;
        if (Pw(game)) perfect.Rendered(game, receipt);
    }

    // Work areas are exclusively owned and named by this app. On interruption
    // the next idle run starts again from the first unfinished game.
    private static void Work(string folder, Action<string> action)
    {
        string dir = Store.DirectoryAt(Path.Combine(folder, Guid.NewGuid().ToString("N")));
        try { action(dir); }
        finally { Directory.Delete(dir, true); }
    }

    private void ProcessPlans(Plan[] plans, string temp)
    {
        int before = saved.Count;
        foreach (var p in plans)
        {
            if (saved.ContainsKey(p.Game.Id) || catalog.Errors.Contains(p.Game.Id)) continue;
            Check();
            try { Work(temp, dir => Export(p, dir)); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                Store.Save(Job(p.Game) + ".failed", new { error = e.GetType().Name, e.HResult });
                catalog.Errors.Add(p.Game.Id);
            }
            Update(true, true);
        }
        if (saved.Count > before) Editing.Run(home, idle, perfect);
    }

    // Called by the opt-in local replay worker immediately after atomic delivery.
    // No online requests, retention, general demo analysis or replay dispatch.
    public void FinishLocal()
    {
        Check();
        Store.DirectoryAt(cache);
        Store.DirectoryAt(jobs);
        Store.DirectoryAt(output);
        string temp = Store.DirectoryAt(Path.Combine(Store.DirectoryAt(Path.Combine(output, ".work")), "history"));
        var plans = Load(Check).Where(p => p.LocalNative).ToArray();
        Update(true, true);
        try { ProcessPlans(plans, temp); RefreshFullHd(); }
        finally { Update(false, true); }
    }

    private void RefreshFullHd()
    {
        try
        {
            FullHd.Refresh(root,output,player,catalog.Games.Values,saved,Check,(args,work) =>
                idle.Run(Path.Combine(home,"ffmpeg.exe"),args,work,TimeSpan.FromMinutes(6)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            Store.Save(Path.Combine(root,"hd-error.json"),new { type=e.GetType().Name, code=e.HResult, stage="queue" });
        }
    }

    public void Run()
    {
        DateTimeOffset? localHighlight = null;
        // Capture a single small, recently replaced scoreboard before the next
        // match overwrites it. Scans, decodes and rendering stay behind Check().
        if (File.Exists(Path.Combine(home, "route.txt")) && !Path.Exists(Path.Combine(home, "history.disabled")) &&
            !Path.Exists(Path.Combine(home, "recording.disabled")))
        {
            try { localHighlight = PerfectReports.Remember(pw, root, player); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        // Cleanup runs under the same single-worker lock and idle checks, even
        // when there is too little free space for downloading or rendering.
        try { DemoCleanup.Run(root, player, output, DateTimeOffset.Now, idle.Check); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        { /* Unavailable retention settings or storage must not block local editing. */ }
        Check();
        Store.DirectoryAt(cache);
        Store.DirectoryAt(jobs);
        Store.DirectoryAt(output);
        string temp = Store.DirectoryAt(Path.Combine(Store.DirectoryAt(Path.Combine(output, ".work")), "history"));
        string scratch = Store.DirectoryAt(Path.Combine(root, "scratch"));
        foreach (var folder in new[] { temp, scratch })
            foreach (var dir in new DirectoryInfo(folder).EnumerateDirectories())
                if (Guid.TryParseExact(dir.Name, "N", out _) && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    dir.Delete(true);
        if (File.Exists(Path.Combine(root, "pw-sync.request")))
            Work(scratch, dir => PerfectOnline.Run(root, idle, player, DateTimeOffset.Now, dir, localHighlight));
        Plan[] plans;
        try { plans = Load(idle.Check); }
        catch (OperationCanceledException) { throw; }
        catch { Editing.Run(home, idle); throw; }
        try { heat = new HeatWorker(root, player, idle, reports, Check); }
        catch (Exception e) { HeatError(e); }
        perfect.MatchMoments(output, player, Check, (args, work) =>
            idle.Run(Path.Combine(home, "ffmpeg.exe"), args, work, TimeSpan.FromMinutes(4)));
        if (File.Exists(Path.Combine(root, "problem.json"))) File.Delete(Path.Combine(root, "problem.json"));
        Update(true, true);
        try
        {
            Editing.Run(home, idle, perfect);
            ProcessPlans(plans, temp);
            bool changed = false;
            while (catalog.Pending.Count > 0)
            {
                Check();
                var job = catalog.Pending[0];
                try
                {
                    Work(scratch, dir => Analyze(job, dir));
                    changed = true;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (e is not FileNotFoundException || File.Exists(analyzer))
                {
                    Store.Save(job.Cache + ".failed", new { error = e.GetType().Name, e.HResult });
                    catalog.Errors.Add(job.Cache);
                }
                catalog.Pending.RemoveAt(0);
                Update(true, catalog.Pending.Count % 5 == 0);
            }
            if (changed)
            {
                ProcessPlans(Plans(idle.Check), temp);
                Update(true, true);
            }
            if (playback.Length > 0 || Directory.Exists(Path.Combine(root, "replay-out")))
                Work(scratch, dir => replay.Run(playback, catalog.Games, catalog.Errors, dir, Check, () => Update(true), plan =>
                {
                    ProcessPlans([plan], temp);
                    return saved.ContainsKey(plan.Game.Id);
                }));
            request?.Complete(root, output, perfect, catalog.Errors.Count + reports.BadInputs, Check);
            RefreshFullHd();
            try
            {
                heat?.Run(catalog.ParsedFiles, scratch);
                if (heat != null) File.Delete(Path.Combine(root, "heat-error.json"));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { HeatError(e); }
            try { DemoCleanup.Remember(root, player, perfect, idle.Check); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        finally { Update(false, true); }
        // Wake only the already installed, opt-in scheduled task. Its own
        // admission checks, mutex and independent timer still apply.
        string replayRoot = Path.Combine(home, "localreplay");
        if (playback.Length > 0 && File.Exists(Path.Combine(replayRoot, "enabled")) &&
            !Path.Exists(Path.Combine(replayRoot, "stop")))
        {
            try
            {
                idle.Run(Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                    ["/run", "/tn", @"\CS2Highlights-LocalReplay"], root, TimeSpan.FromSeconds(8));
            }
            catch (Exception) { /* Timer fallback also covers an already-running batch. */ }
        }
    }

    private void HeatError(Exception e)
    {
        try { EditQueue.AtomicJson(Path.Combine(root, "heat-error.json"), new { type = e.GetType().Name, code = e.HResult }); }
        catch (Exception) { /* Diagnostics must never block clip processing. */ }
    }
}
