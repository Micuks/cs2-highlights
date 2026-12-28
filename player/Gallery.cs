using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow
{
    private static string CutRoot => Path.Combine(Program.Root, "集锦");
    private static string RhythmRoot => Path.Combine(CutRoot, "节奏版");
    private readonly Library cuts = new(CutRoot, Path.Combine(Program.Home, "ffmpeg.exe"));
    private readonly Library rhythms = new(RhythmRoot, Path.Combine(Program.Home, "ffmpeg.exe"));
    private enum Edition { Original, Cut, Rhythm }
    private Edition edition;
    private Library CurrentLibrary => edition switch { Edition.Rhythm => rhythms, Edition.Cut => cuts, _ => library };
    private const string RebuiltLabel = "3D 重建";
    private const string RebuiltDetail = RebuiltLabel + " · 合成音效";
    private string EditionLabel => IsRebuilt(current?.Map) ? RebuiltLabel :
        edition switch { Edition.Rhythm => "节奏版", Edition.Cut => "原声精剪", _ => "原始素材" };
    private bool playOnOpen;
    private double resumeAt;
    private Movie[] films = [];
    private Film[] visibleFilms = [];
    private Dictionary<string, Movie> originals = new();
    private Dictionary<string, Origin> filmOrigins = new();

    private sealed record Film(Movie Clip, Lazy<bool>? Rhythm, Movie? Original, Origin? Source, bool Current,
        bool ByGeneration = false) : ILibraryItem
    {
        public bool HasRhythm => Rhythm?.Value == true;
        public BitmapSource? Cover => CoverFor(Clip);
        public bool Rebuilt => IsRebuilt(Clip.Map);
        public string SourceBadge => Rebuilt ? RebuiltLabel : Source?.IsMoment == true ? Source.MomentLabel : "";
        public string ShortDate => ByGeneration ? Clip.WrittenUtc.ToLocalTime().ToString("MM-dd HH:mm") : CompactDate(Clip);
        public string Heading => $"{MapName(Clip.Map)}  ·  {Clip.Rounds.Sum(c => c.Kills)} 杀";
        public string Best => $"{Clip.Rounds.Max(c => c.Kills)}K";
        public string Length => Clock(Math.Round(Clip.TotalFrames / (double)Clip.Fps));
        public string Savings => Original != null && Original.TotalFrames > Clip.TotalFrames
            ? $"缩短 {(Original.TotalFrames-Clip.TotalFrames)/(double)Clip.Fps:0.#} 秒" : "";
        public string RoundLabels => string.Join("    ", Clip.Rounds.Select(r => $"R{r.Round} {Caption(r)}"));
        public string Byline => Clip.Date + "   ·   " + (Rebuilt ? RebuiltLabel : Source?.Label ?? "本机录制");
        public string Description => $"{Heading}    {Length}\n对局 {Byline}\n生成 {Clip.WrittenUtc.ToLocalTime():yyyy-MM-dd HH:mm}\n{RoundLabels}\n" +
            (Rebuilt ? "合成音效" : HasRhythm ? "节奏版" : "原声精剪") +
            (Source?.IsMoment == true ? "   ·   按回合定位" : $"   ·   {Clip.Rounds.Sum(c => c.KillFrames.Length)} 个击杀标记") +
            (Savings.Length > 0 ? "   ·   " + Savings : "") +
            (Source is { Missing.Length: > 0 } ? "\n缺录像 " + string.Join(" ", Source.Missing.Select(n => $"R{n}")) : "");
    }

    private static string CompactDate(Movie item) =>
        item.Date.StartsWith($"{DateTime.Now.Year}-", StringComparison.Ordinal) ? item.Date[5..] : item.Date;

    private static bool IncludesBest(Movie movie, int selection)
    {
        if (selection <= 0) return true;
        int best = movie.Rounds.Length == 0 ? 0 : movie.Rounds.Max(chapter => chapter.Kills);
        return selection == 3 ? best >= 5 : best == selection + 2;
    }

    // The idle worker prepares covers. The gallery never launches a second video decoder.
    private static BitmapSource? CoverFor(Movie movie, bool thumbnail = false)
    {
        try
        {
            var file = new FileInfo(Path.Combine(CutRoot, "封面", Path.ChangeExtension(movie.Name, ".jpg")));
            if (!file.Exists || file.Length is < 1 or > 1024 * 1024 ||
                ((file.Attributes | file.Directory!.Attributes) & FileAttributes.ReparsePoint) != 0) return null;
            using var input = file.OpenRead();
            var jpeg = new JpegBitmapDecoder(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (jpeg.Frames.Count != 1 || jpeg.Frames[0].PixelWidth != 480 || jpeg.Frames[0].PixelHeight != 270) return null;
            if (thumbnail)
            {
                input.Position = 0;
                var small = new BitmapImage();
                small.BeginInit();
                small.CacheOption = BitmapCacheOption.OnLoad;
                small.DecodePixelWidth = 120;
                small.StreamSource = input;
                small.EndInit();
                small.Freeze();
                return small;
            }
            var bitmap = new WriteableBitmap(jpeg.Frames[0]);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception) { return null; }
    }

    private long nextEditCheck;
    private readonly record struct EditStamp(DateTime Folder, DateTime Covers, DateTime Rhythm, DateTime Origins);
    private EditStamp lastEdit;

    private static EditStamp ReadEditStamp()
    {
        try
        {
            return new(Directory.GetLastWriteTimeUtc(CutRoot), Directory.GetLastWriteTimeUtc(Path.Combine(CutRoot, "封面")),
                Directory.GetLastWriteTimeUtc(RhythmRoot), File.GetLastWriteTimeUtc(Path.Combine(Program.Home, "history", "finished.json")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return default; }
    }

    // Refresh a page left open during an idle edit without seeking or replacing its video.
    private void PollEditStatus()
    {
        if (HistoryTab.IsSelected || Environment.TickCount64 < nextEditCheck) return;
        nextEditCheck = Environment.TickCount64 + 5000;
        var stamp = ReadEditStamp();
        if (stamp == default || lastEdit == stamp) return;
        lastEdit = stamp;
        if (GalleryTab.IsSelected) RefreshGallery();
        else RefreshVersion();
    }

    private void RefreshGallery()
    {
        // Opening the tab already scans the library. Don't rebuild its visible
        // rows again on the first poll unless the worker published a new file.
        if (GalleryList.ItemsSource == null) lastEdit = ReadEditStamp();
        try
        {
            films = cuts.List().Where(f => f.Rounds.Length > 0).ToArray();
            originals = library.List().ToDictionary(m => m.Name);
            filmOrigins = Backfilled();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            films = [];
            originals.Clear();
            filmOrigins.Clear();
            Notify("无法读取集锦目录");
        }
        ShowFilms(GalleryList.ItemsSource == null ? filmPosition : PositionOf(GalleryList, visibleFilms));
    }

    private void ShowFilms(BrowsePosition position = default)
    {
        int best = BestFilter.SelectedIndex;
        bool byGeneration = FilmOrder.SelectedIndex == 0;
        var selection = films.Where(f => IncludesBest(f, best));
        // A replay can be edited months after its match. Keep the original match order for ties.
        var filtered = (byGeneration ? selection.OrderByDescending(f => f.WrittenUtc) : selection).ToArray();
        int perfect = filtered.Count(f => filmOrigins.GetValueOrDefault(f.Name)?.Source == "perfectworld");
        FilmCount.Text = perfect > 0 ? $"{filtered.Length} 部 · 完美 {perfect} 部" :
            $"{filtered.Length} 部 · {filtered.Sum(f => f.Rounds.Length)} 回合";
        visibleFilms = filtered.Select(f => new Film(f, new(() => FindVersion(rhythms, f, exact: true) != null),
            originals.GetValueOrDefault(f.Name), filmOrigins.GetValueOrDefault(f.Name),
            edition != Edition.Original && f.Name == current?.Name, byGeneration)).ToArray();
        Populate(GalleryList, visibleFilms, position);
        NoFilms.Visibility = VisibleIf(filtered.Length == 0);
        NoFilmTitle.Text = films.Length == 0 ? "暂无集锦" : "无匹配集锦";
        NoFilmNote.Text = films.Length == 0
            ? "退出游戏后，负载较低时自动剪辑"
            : "切换到「全部」查看";
        CutStatus.Text = "";
        FilmCount.ToolTip = CutStatus.ToolTip = null;
        if (check) return;
        var rhythm = ReadStatus(RhythmRoot);
        if (rhythm != null)
            FilmCount.ToolTip = CutStatus.ToolTip =
                $"节奏版已生成 {rhythm.Ready} 部，待生成 {rhythm.Pending} 部，失败 {rhythm.Failed} 部";
        string flag = Path.Combine(Program.Home, "history.disabled");
        if (File.Exists(flag) || File.Exists(Path.Combine(Program.Home, "recording.disabled")))
            CutStatus.Text = "自动精剪已暂停";
        else if (ReadStatus(CutRoot) is { } job)
        {
            var edited = films.Select(f => f.Name).ToHashSet();
            int waiting = originals.Values.Count(m => m.Rounds.Any(c => c.KillFrames.Length > 0)
                && !edited.Contains(m.Name));
            int pending = Math.Max(job.Pending, waiting - job.Unchanged - job.Failed);
            CutStatus.Text = pending > 0 ? $"待精剪 {pending} 局" : job.Failed > 0 ? $"{job.Failed} 局稍后重试" : "";
        }
        if (CutStatus.Text.Length == 0 && rhythm is { Ready: > 0 } or { Pending: > 0 } or { Failed: > 0 })
            CutStatus.Text = rhythm.Pending > 0 ? $"节奏版待生成 {rhythm.Pending} 部" :
                rhythm.Failed > 0 ? $"节奏版失败 {rhythm.Failed} 部" : $"节奏版 {rhythm.Ready} 部";
    }

    private sealed record EditStatus(int Pending, int Ready, int Failed, int Unchanged);

    private static EditStatus? ReadStatus(string folder)
    {
        try
        {
            var status = new FileInfo(Path.Combine(folder, "status.json"));
            if (!status.Exists || status.Length > 4096 ||
                ((status.Attributes | status.Directory!.Attributes | File.GetAttributes(CutRoot)) & FileAttributes.ReparsePoint) != 0)
                return null;
            using var file = status.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var job = JsonSerializer.Deserialize<EditStatus>(file, HistoryJson);
            return job is { Pending: >= 0, Ready: >= 0, Failed: >= 0, Unchanged: >= 0 } ? job : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void FilterFilms(object sender, SelectionChangedEventArgs e)
    {
        if (!GalleryTab.IsSelected) return;
        ShowFilms();
    }

    private void OpenFilm(Film film)
    {
        SetEpisodes(visibleFilms.Select(f => f.Clip), true);
        var rhythm = FindVersion(rhythms, film.Clip, exact: true);
        var target = rhythm ?? film.Clip;
        if (target.Url == current?.Url && opened)
        {
            Pages.SelectedItem = PlaybackTab;
            Start();
        }
        else Select(target, version: rhythm == null ? Edition.Cut : Edition.Rhythm, play: true);
    }

    // The rhythm mix uses the exact cut timeline. The original can contain
    // extra footage between kills, so only its round identities have to match.
    private static Movie? FindVersion(Library collection, Movie reference, bool exact = false)
    {
        try
        {
            var other = collection.Find(reference.Name);
            if (other == null || other.Map != reference.Map || other.Fps != reference.Fps ||
                other.Rounds.Length == 0 || other.Rounds.Length != reference.Rounds.Length) return null;
            foreach (var (a, b) in reference.Rounds.Zip(other.Rounds))
            {
                if (a.Round != b.Round || a.Kills != b.Kills) return null;
                if (exact && (a.StartFrame != b.StartFrame || a.Frames != b.Frames ||
                    !a.KillFrames.SequenceEqual(b.KillFrames))) return null;
            }
            return other;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private Movie? VersionFor(Edition version)
    {
        if (current is not { Rounds.Length: > 0 }) return null;
        if (version == edition) return current;
        if (version == Edition.Original) return FindVersion(library, current);
        var cut = edition == Edition.Cut ? current : FindVersion(cuts, current, exact: edition == Edition.Rhythm);
        return version == Edition.Cut || cut == null ? cut : FindVersion(rhythms, cut, exact: true);
    }

    private void RefreshVersion()
    {
        bool rebuilt = IsRebuilt(current?.Map);
        CutVersion.Content = rebuilt ? "重建" : "原声";
        CutVersion.ToolTip = rebuilt ? RebuiltDetail : "原声精剪";
        OriginalVersion.Content = rebuilt ? "基础" : "原片";
        OriginalVersion.ToolTip = rebuilt ? RebuiltDetail : "原始素材";
        int available = 0;
        void ShowOption(Button button, Edition version)
        {
            bool show = VersionFor(version) != null;
            if (show) available++;
            button.Visibility = VisibleIf(show);
            button.Tag = version == edition ? "active" : "";
        }
        ShowOption(RhythmVersion, Edition.Rhythm);
        ShowOption(CutVersion, Edition.Cut);
        ShowOption(OriginalVersion, Edition.Original);
        VersionSwitch.Visibility = VisibleIf(available > 1);
        VersionLabel.Visibility = VisibleIf(available <= 1 && current != null);
    }

    private void SwitchVersion(object sender, RoutedEventArgs e)
    {
        var version = sender == RhythmVersion ? Edition.Rhythm : sender == CutVersion ? Edition.Cut : Edition.Original;
        if (version == edition || current == null || exporting || (!opened && !Empty.IsVisible)) return;
        if (VersionFor(version) is not { } next) { RefreshVersion(); Notify("该版本暂不可用"); return; }
        double now = opened ? Video.Position.TotalSeconds * current.Fps : 0;
        int i = Math.Max(0, Array.FindLastIndex(current.Rounds, c => c.StartFrame <= now + .01));
        var before = current.Rounds[i];
        var after = next.Rounds[i];
        double frame = after.StartFrame + (now - before.StartFrame);
        if (before.KillFrames.Length > 0 && before.KillFrames.Length == after.KillFrames.Length)
        {
            int closest = Enumerable.Range(0, before.KillFrames.Length).MinBy(n => Math.Abs(before.KillFrames[n] - now));
            frame = after.KillFrames[closest] + now - before.KillFrames[closest];
        }
        frame = Math.Clamp(frame, after.StartFrame, after.StartFrame + after.Frames - 1);
        preferredEdition = version;
        Select(next, version: version, at: frame / next.Fps, play: running);
    }
}
