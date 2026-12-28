using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow
{
    // Recycled rows use only the local indexes and already-generated gallery covers.
    private sealed record Origin(string File, string Source, bool Exact, int[] Missing, string? Proof = null, int MissingCount = 0)
    {
        public bool IsMoment => Source == "perfectworld" && Proof == "moment";
        public string MomentLabel => "完美时刻" + (MissingCount > 0 ? $" · 缺 {MissingCount} 回合" : "");
        public string Platform => Source switch
        {
            "5eplay" => "5E", "valve" => "官匹", "perfectworld" => "完美", _ => "本地"
        };
        public string Label => (Source?.ToLowerInvariant(), Proof) switch
        {
            ("perfectworld", "moment") => MomentLabel,
            ("perfectworld", "report") => "完美 · 战报核对",
            ("perfectworld", "log") => "完美 · 对局日志",
            _ => Platform + (Exact ? " · 逐段核对" : " · 时间推断")
        };
    }

    private Dictionary<string, Origin> Backfilled()
    {
        var result = new Dictionary<string, Origin>(StringComparer.OrdinalIgnoreCase);
        if (sample) return result;
        try
        {
            var file = new FileInfo(Path.Combine(Program.Home, "history", "finished.json"));
            if (!file.Exists || file.Length > 2_000_000 ||
                ((file.Directory!.Attributes | file.Attributes) & FileAttributes.ReparsePoint) != 0) return result;
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            foreach (var entry in JsonSerializer.Deserialize<Origin[]>(stream, HistoryJson) ?? [])
                if (entry is { File.Length: > 0, Missing.Length: <= 1000 }) result[entry.File] = entry;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return result;
    }

    private sealed record MatchRow(Movie Movie, bool Current, Origin? Origin) : ILibraryItem
    {
        public Movie Clip => Movie;
        public string Map => MapName(Movie.Map);
        public bool Rebuilt => IsRebuilt(Movie.Map);
        public string SourceBadge => Rebuilt ? RebuiltLabel : "";
        public string Platform => Rebuilt ? RebuiltLabel : Origin?.Platform ?? "本地";
        public string ShortDate => CompactDate(Movie);
        public BitmapSource? Thumbnail => CoverFor(Movie, thumbnail: true);
        public BitmapSource? Cover => CoverFor(Movie);
        public string Heading => Movie.Rounds.Length == 0 ? Map : $"{Map}  ·  {Movie.Rounds.Sum(c => c.Kills)} 杀";
        public string Description => $"{Map}  ·  {(Rebuilt ? RebuiltDetail : "原片")}  ·  {Length}  ·  {Size}\n{Details}";
        public bool HasRhythm => false; // History always opens the original, including paired recordings.
        public string Details => $"{Movie.Date}   ·   {Summary}\n{Rounds}";
        public string Fallback => Movie.Rounds.Length == 0 ? "完整素材" : "";
        public IEnumerable<RoundLink> Links => Movie.Rounds.Take(3).Select(r => new RoundLink(Movie, r));
        public string More => Movie.Rounds.Length > 3 ? $"+{Movie.Rounds.Length - 3}" : "";
        public string Best => Movie.Rounds.Length == 0 ? "—" : $"{Movie.Rounds.Max(c => c.Kills)}K";
        public string Summary => Movie.Rounds.Length == 0 ? "完整素材" :
            $"{Movie.Rounds.Length} 个片段  ·  {Movie.Rounds.Sum(c => c.Kills)} 次击杀" +
            (Origin == null ? "" : $"  ·  {Origin.Label}");
        public string Rounds => Movie.Rounds.Length == 0 ? "暂无回合索引" :
            string.Join("    ", Movie.Rounds.Select(c => $"R{c.Round} {Caption(c)}")) +
            (Origin is { Missing.Length: > 0 } ? "  ·  缺录像 " + string.Join(" ", Origin.Missing.Select(n => $"R{n}")) : "");
        public string Length => Movie.TotalFrames == 0 ? "—" : Clock(Math.Round((double)Movie.TotalFrames / Movie.Fps));
        public string Size => $"{Movie.Size/1048576d:F1} MB";
        public string AccessibleName => $"{Map} {Movie.Date} {Summary}" + (Current ? " 当前对局" : "");
    }

    private sealed record RoundLink(Movie Movie, Chapter Chapter)
    {
        public string Score => $"{Chapter.Kills}K";
        public string Number => $"R{Chapter.Round}";
        public string Hint => $"播放第 {Chapter.Round} 回合 · {Caption(Chapter)}";
    }

    private void PlayRound(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RoundLink link } || !HistoryTab.IsSelected) return;
        SetEpisodes(visibleMatches.Select(m => m.Movie), false);
        if (current?.Url == link.Movie.Url && opened)
        {
            Pages.SelectedItem = PlaybackTab;
            Jump(link.Chapter);
        }
        else Select(link.Movie, at: link.Chapter.StartFrame / (double)link.Movie.Fps, play: true);
    }

    private void AlignTable(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroll || e.ViewportWidth <= 0) return;
        double bar = Math.Max(0, Matches.ActualWidth - scroll.ViewportWidth);
        if (bar <= 24) ColumnHeaders.Margin = new Thickness(10, 0, 10 + bar, 0);
    }

    private MatchRow[] matches = [], visibleMatches = [];
    private ListBox HistoryList => HistoryCards.Visibility == Visibility.Visible ? HistoryCards : Matches;
    private (DateTime Movies, DateTime Covers, DateTime Origins) historyStamp;

    // The worker publishes files by rename. Most timer ticks only need three
    // timestamps, and a new cover does not require parsing every movie again.
    private void RefreshHistoryRows(bool entering = false)
    {
        var stamp = historyStamp;
        if (!check)
        {
            try
            {
                stamp = (Directory.GetLastWriteTimeUtc(Program.Root),
                    Directory.GetLastWriteTimeUtc(Path.Combine(CutRoot, "封面")),
                    File.GetLastWriteTimeUtc(Path.Combine(Program.Home, "history", "finished.json")));
                if (!entering && stamp == historyStamp) return;
                if (entering || stamp.Movies != historyStamp.Movies) movies = library.List();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!entering) return;
                stamp = default; // Show the last good list and retry on the next tick.
            }
        }

        var origins = Backfilled();
        var previous = historyStamp;
        historyStamp = stamp;
        // A periodic inventory also rewrites finished.json when nothing changed.
        if (!entering && previous.Movies == stamp.Movies && previous.Covers == stamp.Covers &&
            matches.All(row => SameOrigin(row.Origin, origins.GetValueOrDefault(row.Movie.Name)))) return;

        var anchor = entering ? default : PositionOf(HistoryList, visibleMatches);
        matches = movies.Select(m => new MatchRow(m, m.Url == current?.Url, origins.GetValueOrDefault(m.Name))).ToArray();
        if (!entering) ShowMatches(anchor);
    }

    private static bool SameOrigin(Origin? first, Origin? second) =>
        first == null ? second == null : second != null && first.Source == second.Source &&
        first.Proof == second.Proof && first.Exact == second.Exact && first.MissingCount == second.MissingCount &&
        first.Missing.SequenceEqual(second.Missing);

    private static int ReadHistoryView(string home)
    {
        try
        {
            var file = new FileInfo(Path.Combine(home, "history-view.txt"));
            return file.Exists && file.Length == 4 && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                File.ReadAllText(file.FullName) == "grid" ? 1 : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static void SaveHistoryView(string home, bool grid)
    {
        var path = Path.Combine(home, "history-view.txt");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, grid ? "grid" : "list");
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private void ChangeHistoryView(object sender, SelectionChangedEventArgs e)
    {
        if (!HistoryTab.IsSelected || HistoryView.SelectedIndex < 0) return;
        ShowHistoryLayout(PositionOf(HistoryList, visibleMatches) with { Fraction = 0 });
        if (check) return;
        try { SaveHistoryView(Program.Home, HistoryView.SelectedIndex == 1); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Program.Log("History view preference could not be saved"); }
    }

    private void FilterMatches(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryTab.IsSelected) ShowMatches();
    }

    private void ShowMatches(BrowsePosition position = default, bool locateCurrent = false)
    {
        visibleMatches = matches.Where(row => IncludesBest(row.Movie, MatchFilter.SelectedIndex)).ToArray();
        HistoryCount.Text = $"原片 · {visibleMatches.Length} 局";
        NoMatches.Visibility = VisibleIf(visibleMatches.Length == 0);
        EmptyMatches.Text = matches.Length == 0 ? "暂无素材" : "无匹配对局";
        EmptyMatchHint.Text = matches.Length == 0 ? "单回合 3K 以上自动保存" : "切换到「全部」查看";
        if (locateCurrent) position = new(Math.Max(0, Array.FindIndex(visibleMatches, r => r.Current)));
        ShowHistoryLayout(position);
    }

    private void ShowHistoryLayout(BrowsePosition position)
    {
        bool grid = HistoryView.SelectedIndex == 1;
        MatchTable.Visibility = VisibleIf(!grid);
        HistoryCards.Visibility = VisibleIf(grid);
        (grid ? Matches : HistoryCards).ItemsSource = null;
        Populate(HistoryList, visibleMatches, position);
    }

    private void ShowHistory(object sender, RoutedEventArgs e) => Pages.SelectedItem = HistoryTab;

    private sealed record HistoryStatus(int Pending = -1, int Ready = -1, int Waiting = -1, int Failed = -1,
        int Rounds = -1, int PerfectWorld = -1, bool Active = false, JsonElement PerfectRecent = default,
        JsonElement Playback = default);
    private sealed record PlaybackProgress(int Pending = -1, int Rounds = -1, string? State = null);
    private sealed record LocalReplayState(string Phase, DateTimeOffset Time);
    private sealed record FullHdProgress(int Total, int Ready, int Failed, int Waiting, int Pending);
    private sealed record PerfectProgress(DateTimeOffset From, DateTimeOffset Through, int Reports = -1, int Demos = -1,
        int Ready = -1, int Waiting = -1, int Partial = -1, int NoHighlights = -1, int Legacy = -1, int Undated = -1);
    private sealed record IdleCheck(DateTimeOffset CheckedAt, string Reason, double? Cpu, double? Gpu);
    private static readonly JsonSerializerOptions HistoryJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private bool historyPaused;

    private static FullHdProgress? ReadHdProgress()
    {
        try
        {
            string root=Path.Combine(Program.Home,"history");
            if (!File.Exists(Path.Combine(root,"hd-request.json"))) return null;
            var report=JsonSerializer.Deserialize<FullHdProgress>(
                Heat.HeatData.ReadSmall(Path.Combine(root,"hd-status.json"),4096),HistoryJson);
            return report is { Total: >= 1 and <= 1200, Ready: >= 0, Failed: >= 0, Waiting: >= 0, Pending: >= 0 } &&
                report.Total==(long)report.Ready+report.Failed+report.Waiting+report.Pending ? report : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { return null; }
    }

    private static string? LocalReplayLabel(int ready)
    {
        const string waiting = "等待下次空闲";
        var marker = new FileInfo(Path.Combine(Program.Home, "localreplay", "enabled"));
        try
        {
            if (!marker.Exists || ((marker.Attributes | marker.Directory!.Attributes) & FileAttributes.ReparsePoint) != 0)
                return null;
            if (File.Exists(Path.Combine(Program.Home, "recording.disabled"))) return "录制已关闭";
            var file = new FileInfo(Path.Combine(marker.DirectoryName!, "state.json"));
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return waiting;
            using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length is < 1 or > 4096) return waiting;
            var status = JsonSerializer.Deserialize<LocalReplayState>(input, HistoryJson);
            if (status == null || (DateTimeOffset.UtcNow - status.Time).TotalMinutes is < 0 or > 12) return waiting;
            return status.Phase switch
            {
                "setup" => "准备本机回放",
                "analyze" => "解析回放中",
                "prepared" => "回放已就绪",
                "recording" => "本机录制中",
                "raw" => "回放已录制",
                "encoding" => "回放转码中",
                "preview" => "试录完成",
                "published" => "回放待入库",
                "empty" when ready > 0 => $"完美已入库 {ready} 局",
                "empty" => "暂无可录回放",
                "deferred" => waiting,
                "failed" => "回放录制失败",
                _ => waiting
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return waiting; }
    }

    // This is a recent scheduling decision, not a live reading or a progress indicator.
    private static string LastIdleCheck()
    {
        try
        {
            var file = new FileInfo(Path.Combine(Program.Home, "history", "idle.json"));
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return "";
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is < 1 or > 1024) return "";
            var sample = JsonSerializer.Deserialize<IdleCheck>(stream, HistoryJson);
            if (sample is null || (DateTimeOffset.UtcNow - sample.CheckedAt).TotalMinutes is < 0 or > 10 ||
                sample.Cpu is not (null or >= 0 and <= 100) || sample.Gpu is not (null or >= 0 and <= 100)) return "";
            string? reason = sample.Reason switch
            {
                "ready" => "满足条件",
                "game" => "游戏运行中",
                "busy" => "负载较高",
                "power" => "未接电源",
                "paused" => "补剪或录制已暂停",
                "session" => "桌面会话未激活",
                "unavailable" => "无法读取负载",
                _ => null
            };
            if (reason == null) return "";
            return $"上次检查 {sample.CheckedAt.LocalDateTime:HH:mm}  ·  {reason}" +
                (sample.Cpu is double cpu ? $"  ·  CPU {cpu:0.#}%" : "") +
                (sample.Gpu is double gpu ? $"  ·  GPU {gpu:0.#}%" : "") + "\n";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return ""; }
    }

    // A missing or incomplete optional breakdown must not disable the pause switch.
    private static PerfectProgress? ReadPerfectProgress(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var recent = value.Deserialize<PerfectProgress>(HistoryJson);
            return recent is { Reports: >= 0, Demos: >= 0, Ready: >= 0, Waiting: >= 0, Partial: >= 0,
                NoHighlights: >= 0, Legacy: >= 0, Undated: >= 0 } && recent.From != default && recent.Through >= recent.From
                ? recent : null;
        }
        catch (JsonException) { return null; }
    }

    // Waiting covers every missing movie, including matches with no usable Demo.
    // Only the replay plan can say how many matches are actually recordable.
    private static (string Summary, string Detail) PlaybackLabel(string state, bool paused, int waiting, JsonElement value,
        int rebuilt = 0, bool local = false)
    {
        PlaybackProgress? plan = null;
        if (value.ValueKind == JsonValueKind.Object)
        {
            try { plan = value.Deserialize<PlaybackProgress>(HistoryJson); }
            catch (JsonException) { }
        }
        if (plan is not { Pending: > 0, State: "unpaired" or "ready" or "recording" or "error" } ||
            plan.Pending > waiting || plan.Rounds < plan.Pending)
        {
            if (waiting == 0) return (state, "");
            string missing = plan is { Pending: 0, Rounds: 0, State: "empty" }
                ? $"缺可用回放 {waiting} 局" : $"缺视频 {waiting} 局";
            return ($"{state} · {missing}", missing);
        }

        string queue = $"待录 {plan.Pending} 局";
        string status = plan.State switch
        {
            "unpaired" => "待接回放机",
            "recording" => "回放录制中",
            "error" => "回放异常",
            _ => state
        };
        string detail = $"{queue} / {plan.Rounds} 回合";
        if (waiting > plan.Pending) detail += $"  ·  缺可用回放 {waiting - plan.Pending} 局";
        if (!local && plan.State == "unpaired") detail += "\n真实第一视角需要独立的回放环境，本机不会启动游戏。";
        if (rebuilt > 0 && rebuilt <= plan.Pending && plan.State == "unpaired")
        {
            string progress = rebuilt == plan.Pending ? $"3D 重建 {rebuilt} 局" : $"3D 重建 {rebuilt}/{plan.Pending} 局";
            return (paused ? $"{state} · {progress}" : progress,
                    $"{progress}，在「集锦」中查看。重建画面使用合成音效。\n游戏原声实录{detail}");
        }
        return (paused ? $"{state} · {queue}" : $"{queue} · {status}", detail);
    }

    private void HistoryLoaded(object sender, RoutedEventArgs e)
    {
        HistoryPage.Loaded -= HistoryLoaded;
        if (check) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        void UpdateTimer()
        {
            timer.IsEnabled = HistoryPage.IsVisible && WindowState != WindowState.Minimized && !closed && !retiring;
            if (timer.IsEnabled) RefreshHistoryStatus();
            else pwConnected = null;
        }
        timer.Tick += (_, _) => RefreshHistoryStatus();
        HistoryPage.IsVisibleChanged += (_, _) => UpdateTimer();
        StateChanged += (_, _) => UpdateTimer();
        Closed += (_, _) => timer.Stop();
        UpdateTimer();
    }

    private void ToggleHistory(object sender, RoutedEventArgs e)
    {
        RefreshHistoryStatus(toggle: true);
        RefreshPerfectSync(checkConnection: false);
    }

    private void RefreshHistoryStatus(bool toggle = false)
    {
        if (check || closed || retiring || !HistoryPage.IsVisible || WindowState == WindowState.Minimized) return;
        if (!toggle)
        {
            RefreshHistoryRows();
            RefreshPerfectSync(checkConnection: false);
        }
        var file = new FileInfo(Path.Combine(Program.Home, "history", "status.json"));
        HistoryControls.Visibility = VisibleIf(file.Exists);
        if (!file.Exists) return;
        try
        {
            if (((File.GetAttributes(Program.Home) | file.Directory!.Attributes | file.Attributes)
                & FileAttributes.ReparsePoint) != 0) throw new IOException();
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is < 1 or >= 4096) throw new JsonException();
            var status = JsonSerializer.Deserialize<HistoryStatus>(stream, HistoryJson);
            if (status is not { Pending: >= 0, Ready: >= 0, Waiting: >= 0, Failed: >= 0, Rounds: >= 0, PerfectWorld: >= 0 })
                throw new JsonException();

            string flag = Path.Combine(Program.Home, "history.disabled");
            bool paused;
            try
            {
                if ((File.GetAttributes(flag) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException();
                paused = true;
            }
            catch (FileNotFoundException) { paused = false; }

            // A click requests the displayed action even if another process just changed the flag.
            if (toggle && paused == historyPaused)
            {
                if (paused)
                {
                    if (new FileInfo(flag).Length != 0) throw new IOException();
                    File.Delete(flag);
                }
                else File.Open(flag, FileMode.CreateNew, FileAccess.Write).Dispose();
                paused = !paused;
            }
            historyPaused = paused;
            var age = DateTime.UtcNow - file.LastWriteTimeUtc;
            bool active = status.Active && age.TotalSeconds is >= 0 and < 120;
            string state = paused ? "已暂停" : active ? "补剪中" : "空闲补剪";
            string totals = $"已补剪 {status.Ready} 局  ·  待分析 {status.Pending} 局";
            var recent = ReadPerfectProgress(status.PerfectRecent);
            var local = LocalReplayLabel(recent?.Ready ?? 0);
            string summary = state;
            string details = $"全部平台  ·  {totals}  ·  失败 {status.Failed} 局\n" +
                $"3K+ {status.Rounds} 回合  ·  缺录像 {status.Waiting} 局  ·  完美 {status.PerfectWorld} 局";
            if (recent != null)
            {
                var playback = PlaybackLabel(state, paused, recent.Waiting, status.Playback, RebuiltCount(), local != null);
                summary = playback.Summary;
                details = $"完美  ·  {recent.From:yyyy-MM-dd} 至 {recent.Through:yyyy-MM-dd}\n" +
                    $"战报 {recent.Reports} 份  ·  Demo {recent.Demos} 个  ·  未达 3K {recent.NoHighlights} 局\n" +
                    $"入库 {recent.Ready} 局（含缺回合 {recent.Partial} 局）\n" +
                    (playback.Detail.Length == 0 ? "" : playback.Detail + "\n") +
                    $"无逐杀时间 {recent.Legacy} 局  ·  日期不明 Demo {recent.Undated} 个\n\n{details}";
            }
            HistorySummary.Text = local == null ? summary : paused ? "本机回放已暂停" : local;
            if (ReadHdProgress() is { } hd)
            {
                details=$"1080p 重录  ·  完成 {hd.Ready}/{hd.Total}  ·  待录 {hd.Pending}  ·  失败 {hd.Failed}\n"+details;
                if (!paused && local!=null && hd.Ready<hd.Total)
                    HistorySummary.Text=$"1080p {hd.Ready}/{hd.Total}  ·  {local}";
            }
            HistorySummary.ToolTip = (local == null ? "" :
                "空闲时使用本机 Steam 和 CS2 录制回放。\n点「暂停补剪」可停止回放，腾出 CS2 供你游玩。\n\n") + LastIdleCheck() +
                "每 5 分钟检查  ·  需接电并退出游戏  ·  键鼠操作不影响\n" +
                "开始补剪需 CPU < 35%、GPU 3D/计算 < 30%。\n\n" + details;
            HistoryToggle.Content = paused ? "恢复补剪" : "暂停补剪";
            HistoryToggle.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            HistorySummary.Text = toggle ? "无法更改补剪设置" : "暂时无法读取补剪状态";
            HistorySummary.ToolTip = null;
            HistoryToggle.Visibility = Visibility.Collapsed;
        }
    }

    private void ChangePage(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Pages) return;
        bool history = HistoryTab.IsSelected, gallery = GalleryTab.IsSelected, heat = HeatTab.IsSelected;
        if (!PlaybackTab.IsSelected)
        {
            CloseEpisodes();
            SetFull(false);
            Pause();
            if (Track.IsMouseCaptured) Track.ReleaseMouseCapture();
            playOnOpen = false;
        }
        if (GalleryPage.Visibility == Visibility.Visible)
            filmPosition = PositionOf(GalleryList, visibleFilms);
        if (HistoryPage.Visibility == Visibility.Visible)
            historyPosition = PositionOf(HistoryList, visibleMatches);
        if (history) RefreshHistoryRows(entering: true);
        ToggleRail.Visibility = Body.Visibility = Share.Visibility = VisibleIf(PlaybackTab.IsSelected);
        GalleryPage.Visibility = VisibleIf(gallery);
        if (gallery) RefreshGallery();
        else
        {
            GalleryList.ItemsSource = null;
            visibleFilms = [];
        }
        if (PlaybackTab.IsSelected) RefreshVersion();
        if (!history)
        {
            ClosePerfectPanel();
            Matches.ItemsSource = HistoryCards.ItemsSource = null;
            matches = visibleMatches = [];
        }
        HistoryPage.Visibility = VisibleIf(history);
        HeatView.Visibility = VisibleIf(heat);
        HeatView.SetPage(heat);
        Reveal.Visibility = VisibleIf(!heat);
        FolderLabel.Text = gallery ? "打开集锦目录" : history || current == null ? "打开素材目录" : "打开文件位置";
        if (history) ShowMatches(historyPosition ?? default, locateCurrent: historyPosition == null);
        if (!check && IsActive && !Pages.IsKeyboardFocusWithin)
            (heat ? HeatTab : history ? HistoryTab : gallery ? GalleryTab : PlaybackTab).Focus();
    }

    private void OpenMatch(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MatchRow row } || !HistoryTab.IsSelected) return;
        SetEpisodes(visibleMatches.Select(m => m.Movie), false);
        if (row.Current && opened) Pages.SelectedItem = PlaybackTab;
        else Select(row.Movie);
    }
}
