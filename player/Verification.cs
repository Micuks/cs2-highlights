using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow
{
    // Isolated fixture only. Never capture the desktop or a recording from the live library.
    private void SampleImage(string name)
    {
        if (!sample) return;
        var root = (FrameworkElement)Content;
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96,96,PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(Program.Root, name + ".png"));
        encoder.Save(stream);
    }

    private async Task VerifyEpisodes()
    {
        if (EpisodePosition.Text != "1/3" || PriorEpisode.IsEnabled || !LaterEpisode.IsEnabled || autoNext)
            throw new InvalidDataException("First episode controls");
        EpisodeKey(Key.L, ModifierKeys.None, false);
        await Task.Delay(120);
        if (!EpisodePanel.IsVisible || EpisodeList.Items.Count != 3 ||
            EpisodeList.Items[0] is not Episode { Current: true, Cover: not null })
            throw new InvalidDataException("Episode picker");
        SampleImage("episodes");
        LaterEpisode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForMovie();
        if (EpisodePanel.IsVisible || current?.Map != "de_mirage" || edition != Edition.Cut || !running)
            throw new InvalidDataException("Next episode fallback");
        if (EpisodeKey(Key.PageDown, ModifierKeys.None, false) || EpisodeKey(Key.Left, ModifierKeys.None, false) ||
            !EpisodeKey(Key.System, ModifierKeys.Alt, true, Key.Right) || episodeIndex != 1)
            throw new InvalidDataException("Unmodified or held episode key");
        EpisodeKey(Key.System, ModifierKeys.Alt, false, Key.Right);
        await WaitForMovie();
        if (current?.Map != "de_inferno" || LaterEpisode.IsEnabled || PlayEpisode(3))
            throw new InvalidDataException("Final episode");
        EpisodeKey(Key.Left, ModifierKeys.Control, false);
        await WaitForMovie();
        if (episodeIndex != 1) throw new InvalidDataException("Previous episode");
        EpisodeKey(Key.Right, ModifierKeys.Control, false);
        await WaitForMovie();
        if (episodeIndex != 2) throw new InvalidDataException("Ctrl+Right");
        EpisodeKey(Key.System, ModifierKeys.Alt, false, Key.Left);
        await WaitForMovie();
        if (episodeIndex != 1) throw new InvalidDataException("Alt+Left");
        EpisodeToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (EpisodeList.ItemContainerGenerator.ContainerFromIndex(0) is not { } container ||
            FindButton(container) is not { } first) throw new InvalidDataException("Missing picker row");
        AutoNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        first.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForMovie();
        if (episodeIndex != 0 || edition != Edition.Rhythm || !autoNext || !running)
            throw new InvalidDataException("Picker lost preferred version");
        EpisodeKey(Key.Right, ModifierKeys.Shift, false);
        if (active != 1 || episodeIndex != 0) throw new InvalidDataException("Chapter vs episode");
        Seek(duration - .6);
        for (int i = 0; episodeIndex == 0 && i < 40; i++) await Task.Delay(75);
        await WaitForMovie();
        Loop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (episodeIndex != 1 || autoNext || !repeat || !running)
            throw new InvalidDataException("Continuous playback or single repeat");
        Loop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PriorEpisode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForMovie();
        Program.Log("Episodes: keys, picker, versions, natural advance and repeat verified");
    }

    private async Task WaitForMovie()
    {
        for (int i = 0; i < 80 && !opened && Empty.Visibility != Visibility.Visible; i++)
            await Task.Delay(125);
        if (!opened || current == null || Video.NaturalVideoWidth <= 0 || duration < .4)
            throw new InvalidDataException("No playable H264");
    }

    private static Button? FindButton(DependencyObject element, Movie? match = null)
    {
        if (element is Button button &&
            (match == null || button.DataContext is MatchRow row && row.Movie == match)) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindButton(VisualTreeHelper.GetChild(element, i), match) is { } child) return child;
        return null;
    }

    private static Button? RoundButton(DependencyObject node, int round)
    {
        if (node is Button { DataContext: RoundLink link } button && link.Chapter.Round == round) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (RoundButton(VisualTreeHelper.GetChild(node, i), round) is { } result) return result;
        return null;
    }

    private void ClickHistoryItem(int index)
    {
        Matches.ScrollIntoView(Matches.Items[index]);
        Matches.UpdateLayout();
        var item = Matches.ItemContainerGenerator.ContainerFromIndex(index);
        if (item == null || FindButton(item) is not { IsVisible: true } button)
            throw new InvalidDataException("Missing history item");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void VerifyViewPreference()
    {
        // The sample must neither change nor depend on the real preference.
        var scratch = Directory.CreateTempSubdirectory("cs2-view-");
        try
        {
            if (ReadHistoryView(scratch.FullName) != 0) throw new InvalidDataException("History default");
            SaveHistoryView(scratch.FullName, true);
            if (ReadHistoryView(scratch.FullName) != 1) throw new InvalidDataException("Remember grid");
            SaveHistoryView(scratch.FullName, false);
            if (ReadHistoryView(scratch.FullName) != 0) throw new InvalidDataException("Remember list");
            File.WriteAllText(Path.Combine(scratch.FullName, "history-view.txt"), "oops");
            if (ReadHistoryView(scratch.FullName) != 0) throw new InvalidDataException("History preference fallback");
        }
        finally { scratch.Delete(recursive: true); }
    }

    // Exercise the real controls, including recycled grid rows, using only the isolated fixture.
    private void SampleHistoryView(bool grid)
    {
        int filter = MatchFilter.SelectedIndex;
        HistoryView.SelectedIndex = grid ? 1 : 0;
        UpdateLayout();
        if (!HistoryView.IsVisible || HistoryView.ActualWidth < 50 || MatchFilter.SelectedIndex != filter ||
            (grid ? Matches : HistoryCards).ItemsSource != null)
            throw new InvalidDataException("History switch lost filter or left both views bound");
        var expected = matches.Where(r => IncludesBest(r.Movie, filter)).ToArray();
        var visible = grid ? HistoryCards.Items.Cast<MatchRow[]>().SelectMany(row => row) : Matches.Items.Cast<MatchRow>();
        if (!visible.Select(row => row.Movie).SequenceEqual(expected.Select(row => row.Movie)) ||
            NoMatches.IsVisible != (expected.Length == 0) ||
            (expected.Length != 0 && (HistoryCards.IsVisible != grid || MatchTable.IsVisible == grid)))
            throw new InvalidDataException("History switch changed the original collection or order");
    }

    private void ClickHistoryCard(Movie target)
    {
        UpdateLayout();
        var row = HistoryCards.Items.Cast<MatchRow[]>().Single(group => group.Any(match => match.Movie == target));
        HistoryCards.ScrollIntoView(row);
        HistoryCards.UpdateLayout();
        var container = HistoryCards.ItemContainerGenerator.ContainerFromItem(row);
        if (container == null || FindButton(container, target) is not { IsVisible: true, ActualWidth: > 180 } card)
            throw new InvalidDataException("Missing history card");
        card.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static bool LastRowInView(ListBox list)
    {
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromIndex(list.Items.Count - 1) is not FrameworkElement row)
            return false;
        double top = row.TranslatePoint(new Point(), list).Y;
        return top < list.ActualHeight - 8 && top + row.ActualHeight > 8;
    }

    private async Task VerifyGalleryFlow()
    {
        var originals = films;
        double width = Width;
        Width = 1570;
        films = Enumerable.Range(0, 60).Select(i => originals[i % originals.Length] with
            { WrittenUtc = DateTime.UnixEpoch.AddHours(60 - i) }).ToArray();
        ShowFilms();
        await Task.Delay(200);
        var rows = GalleryList.Items.Cast<Film[]>().ToArray();
        if (rows.Length != 12 || rows.Any(row => row.Length != 5) ||
            !rows.SelectMany(row => row).Select(f => f.Clip).SequenceEqual(films) ||
            GalleryList.ItemContainerGenerator.ContainerFromIndex(2) == null ||
            GalleryList.ItemContainerGenerator.ContainerFromIndex(11) != null ||
            visibleFilms[^1].Rhythm?.IsValueCreated == true)
            throw new InvalidDataException("Gallery flow or row virtualization");
        SampleImage("gallery-flow");
        if (!ScrollLibrary(Key.PageDown)) throw new InvalidDataException("Gallery page down");
        await Task.Delay(130);
        if (Viewport(GalleryList)?.VerticalOffset is not > 0 || !ScrollLibrary(Key.Home))
            throw new InvalidDataException("Gallery scroll shortcut");
        await Task.Delay(130);
        if (Viewport(GalleryList)?.VerticalOffset != 0 || !ScrollLibrary(Key.End))
            throw new InvalidDataException("Gallery home shortcut");
        await Task.Delay(150);
        if (!LastRowInView(GalleryList) || GalleryList.ItemContainerGenerator.ContainerFromIndex(0) != null)
            throw new InvalidDataException("Gallery end or row recycling");
        Width = 850;
        await Task.Delay(180);
        if (GalleryList.Items.Count != 20 || !LastRowInView(GalleryList))
            throw new InvalidDataException("Gallery compact resize lost last film");
        FilmOrder.SelectedIndex = 1;
        await Task.Delay(130);
        if (Viewport(GalleryList)?.VerticalOffset != 0)
            throw new InvalidDataException("Gallery order did not reset scroll");
        films = originals;
        Width = width;
        FilmOrder.SelectedIndex = 0;
        await Task.Delay(150);
    }

    private async Task VerifyGallery(Movie original)
    {
        var platform = new Film(original, null, null, new(original.Name, "perfectworld", false, [], "moment", 2), false);
        if (platform.SourceBadge != "完美时刻 · 缺 2 回合" || !platform.Description.Contains("按回合定位") ||
            platform.Description.Contains("时间推断") || platform.Description.Contains("击杀标记"))
            throw new InvalidDataException("Missing platform clip provenance");
        var rebuilt = new Film(original with { Map = "de_dust2_3D" }, null, null, null, false);
        if (!rebuilt.Rebuilt || !rebuilt.Heading.StartsWith(MapName("de_dust2"), StringComparison.Ordinal) ||
            MapName("de_ancient_3D") != MapName("de_ancient") || IsRebuilt("de_3D_test") ||
            !rebuilt.Description.Contains("3D 重建") || !rebuilt.Description.Contains("合成音效") ||
            rebuilt.Description.Contains("本机录制") || rebuilt.Description.Contains("原声精剪"))
            throw new InvalidDataException("Incorrect reconstruction provenance");
        Button FirstCard()
        {
            GalleryList.UpdateLayout();
            var item = GalleryList.ItemContainerGenerator.ContainerFromIndex(0);
            return item != null && FindButton(item) is { IsVisible: true } button
                ? button : throw new InvalidDataException("Missing movie button");
        }
        void CheckFilm(Edition expected, Library collection, string folder, bool playing)
        {
            if (edition != expected || !PlaybackTab.IsSelected || !VersionSwitch.IsVisible ||
                current?.Name != original.Name || Video.Source != new Uri(current.Url) ||
                !ReferenceEquals(CurrentLibrary, collection) ||
                CurrentLibrary.FileFor(current.Name) != Path.Combine(folder, current.Name) ||
                !RhythmVersion.IsVisible || !CutVersion.IsVisible || !OriginalVersion.IsVisible ||
                running != playing || progress.IsEnabled != playing || !Video.IsMuted)
                throw new InvalidDataException($"Wrong version or playback state: {expected}");
        }
        void CheckShare(string label, string scope)
        {
            OpenShare(this, new RoutedEventArgs());
            if (DialogTitle.Text != $"分享视频 · {label}" || Scope.Items[0].ToString() != scope ||
                Scope.Items.Count != original.Rounds.Length + 1 || running)
                throw new InvalidDataException($"Share scope: {label}");
            if (edition == Edition.Rhythm) SampleImage("rhythm-share");
            ClosePanel();
        }

        OpenRecentFilms();
        await Task.Delay(230);
        if (running || !GalleryPage.IsVisible || HistoryPage.IsVisible || Body.IsVisible || Share.IsVisible ||
            FolderLabel.Text != "打开集锦目录" || visibleFilms.Length != 3 ||
            visibleFilms.Any(f => f.Cover == null) || movies.Length != 4 ||
            visibleFilms.Single(f => f.HasRhythm).Clip.Name != original.Name)
            throw new InvalidDataException("Missing films, covers or separate collection");
        await VerifyGalleryFlow();
        // Simulate an older match being backfilled last, even when an installer
        // assigned identical modification timestamps to all fixture files.
        films = films.Select((m, i) => m with { WrittenUtc = DateTime.UnixEpoch.AddDays(i) }).ToArray();
        ShowFilms();
        if (visibleFilms[0] is not { Clip.Map: "de_inferno", ByGeneration: true })
            throw new InvalidDataException("Recent edit order");
        FilmOrder.SelectedIndex = 1;
        if (visibleFilms[0] is not { Clip.Map: "de_dust2", ByGeneration: false })
            throw new InvalidDataException("Match order");
        var first = FirstCard();
        if (first.ActualHeight > first.ActualWidth * 9 / 16 + 90 ||
            first.Template.FindName("RhythmBadge", first) is not Border { IsVisible: true })
            throw new InvalidDataException("Gallery card height or rhythm badge");
        SampleImage("gallery");
        BestFilter.SelectedIndex = 3;
        if (visibleFilms.Length != 1 || visibleFilms[0] is not { Best: "5K", HasRhythm: false })
            throw new InvalidDataException("Gallery filter");
        FirstCard().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForMovie();
        if (edition != Edition.Cut || current?.Map != "de_mirage" || !running || RhythmVersion.IsVisible ||
            !CutVersion.IsVisible || !OriginalVersion.IsVisible || !ReferenceEquals(CurrentLibrary, cuts))
            throw new InvalidDataException("Missing quick cut fallback");
        if (episodes.Length != 1 || PriorEpisode.IsEnabled || LaterEpisode.IsEnabled || PlayEpisode(1))
            throw new InvalidDataException("Episode filter");
        Pages.SelectedItem = GalleryTab;
        BestFilter.SelectedIndex = 0;
        FirstCard().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForMovie();
        CheckFilm(Edition.Rhythm, rhythms, RhythmRoot, true);
        await VerifyEpisodes();
        CheckFilm(Edition.Rhythm, rhythms, RhythmRoot, true);
        CheckShare("节奏版", "整部集锦");
        Seek(5.5);
        await Task.Delay(400);
        SampleImage("rhythm");
        CutVersion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForMovie();
        await Task.Delay(260);
        CheckFilm(Edition.Cut, cuts, CutRoot, false);
        if (active != 1 || Math.Abs(Video.Position.TotalSeconds-5.5) > .15)
            throw new InvalidDataException("Paused cut switch lost position");
        CheckShare("原声精剪", "整部集锦");
        Start();
        await Task.Delay(240);
        double before = Video.Position.TotalSeconds;
        RhythmVersion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForMovie();
        CheckFilm(Edition.Rhythm, rhythms, RhythmRoot, true);
        await Task.Delay(400);
        if (Video.Position.TotalSeconds <= before + .05 || Video.Position.TotalSeconds > before + 1.5)
            throw new InvalidDataException("Playing rhythm switch lost position");
        Pause();
        Seek(5.5);
        Width = 850;
        Height = 520;
        await Task.Delay(260);
        SampleImage("rhythm-compact");
        EpisodeKey(Key.L, ModifierKeys.None, false);
        SampleImage("episodes-compact");
        EpisodeKey(Key.Escape, ModifierKeys.None, false);
        if (EpisodePanel.IsVisible || Loop.ActualWidth < 24 || !EpisodeToggle.IsVisible)
            throw new InvalidDataException("Compact episode controls");
        // Exercise the full-screen layout without ever maximizing the hidden test window.
        var saved = episodes;
        SetEpisodes(Enumerable.Range(1, 99).Select(i => saved[1] with { Name = $"sample-{i}.mp4" })
            .Append(saved[0]), true);
        full = true;
        Grid.SetRow(Deck, 0);
        TopBar.Visibility = Visibility.Collapsed;
        Fit();
        EpisodeKey(Key.L, ModifierKeys.None, false);
        await Task.Delay(180);
        if (EpisodePosition.Text != "100/100" || !LastRowInView(EpisodeList) ||
            EpisodeList.ItemContainerGenerator.ContainerFromIndex(0) != null ||
            EpisodePanel.TranslatePoint(new Point(0, EpisodePanel.ActualHeight), Deck).Y > 0 ||
            Next.ActualWidth < 20) throw new InvalidDataException("Full screen episode list");
        SampleImage("episodes-full");
        EpisodeKey(Key.Escape, ModifierKeys.None, false);
        full = false;
        Grid.SetRow(Deck, 1);
        TopBar.Visibility = Visibility.Visible;
        Fit();
        SetEpisodes(saved, true);
        UpdateLayout();
        if (new[] { RhythmVersion, CutVersion, OriginalVersion }.Any(b => b.ActualWidth < 54))
            throw new InvalidDataException("Compact version controls");
        OriginalVersion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForMovie();
        await Task.Delay(280);
        CheckFilm(Edition.Original, library, Program.Root, false);
        if (current?.Url != original.Url || active != 1 || Math.Abs(Video.Position.TotalSeconds-5.5) > .15)
            throw new InvalidDataException("Source return");
        CheckShare("原始素材", "整局素材");
        Program.Log("Gallery: covers, rhythm, quick cut, original, playback and share scopes verified");
    }

    private static string VerifyPlaybackLabel()
    {
        const string idle = "空闲补剪";
        var sample = JsonSerializer.Deserialize<HistoryStatus>(
            """{"playback":{"pending":11,"rounds":18,"state":"unpaired"}}""", HistoryJson)!;
        var label = PlaybackLabel(idle, false, 177, sample.Playback);
        if (PlaybackLabel(idle, false, 177, sample.Playback, 11).Summary != "3D 重建 11 局" ||
            PlaybackLabel(idle, false, 177, sample.Playback, 7).Summary != "3D 重建 7/11 局" ||
            PlaybackLabel("已暂停", true, 177, sample.Playback, 11).Summary != "已暂停 · 3D 重建 11 局" ||
            label.Summary != "待录 11 局 · 待接回放机" || !label.Detail.Contains("18 回合") ||
            !label.Detail.Contains("缺可用回放 166 局") || !label.Detail.Contains("独立") ||
            PlaybackLabel("已暂停", true, 177, sample.Playback).Summary != "已暂停 · 待录 11 局" ||
            PlaybackLabel(idle, false, 177, default).Summary != "空闲补剪 · 缺视频 177 局" ||
            PlaybackLabel(idle, false, 1, sample.Playback).Summary != "空闲补剪 · 缺视频 1 局")
            throw new InvalidDataException("Perfect World replay count or fallback");
        foreach (var (state, expected) in new[] { ("ready", idle), ("recording", "回放录制中"), ("error", "回放异常") })
        {
            var plan = JsonSerializer.SerializeToElement(new PlaybackProgress(1, 2, state), HistoryJson);
            if (PlaybackLabel(idle, false, 1, plan).Summary != $"待录 1 局 · {expected}")
                throw new InvalidDataException("Perfect World replay state");
        }
        var empty = JsonSerializer.SerializeToElement(new PlaybackProgress(0, 0, "empty"), HistoryJson);
        if (PlaybackLabel(idle, false, 0, empty).Summary != idle ||
            PlaybackLabel(idle, false, 2, empty).Summary != "空闲补剪 · 缺可用回放 2 局")
            throw new InvalidDataException("Empty replay queue");
        return label.Summary;
    }

    // The sample uses only in-memory state. The regular --verify run never
    // accesses this panel, and neither mode reads credentials or opens a browser.
    private void VerifyPerfectPanel(bool compact)
    {
        if (!sample) return;
        if (compact)
        {
            HistoryControls.Visibility = Visibility.Visible;
            HistoryToggle.Content = "暂停补剪";
            HistorySummary.Text = VerifyPlaybackLabel();
        }
        void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click(PwToggle);
        ShowPerfectSync(false, null);
        ShowRetentionStatus(new RetentionStatus(new DateTimeOffset(2026, 12, 26, 21, 30, 0, TimeSpan.Zero),
            4, 1610612736, 7, 4, 1610612736));
        UpdateLayout();
        var policies = PwRetentionOptions.Children.OfType<Button>().ToArray();
        if (!PwKeepUnfinished.IsVisible || PwKeepUnfinished.IsChecked != true || policies.Length != 4 ||
            !Equals(policies[1].Tag, "active") || !PwRetentionStatus.Text.Contains("4 份") ||
            !PwRetentionStatus.Text.Contains("GiB") || !PwRetentionStatus.Text.Contains("保护 7 份"))
            throw new InvalidDataException("Demo retention defaults");
        if (!PwPanel.IsVisible || !PwBrowser.IsVisible || PwConnect.IsEnabled || PwActions.IsVisible ||
            PwAddress.ActualWidth < 200 || Matches.ActualHeight < 140 || PwPanel.ActualHeight > 146)
            throw new InvalidDataException("Perfect World login layout");
        SampleImage(compact ? "pw-connect-compact" : "pw-connect");
        var sync = new SyncProgress("downloading", 30, 23, 7, 5, 1, 0,
            new DateTimeOffset(2026, 12, 26, 21, 30, 0, TimeSpan.Zero), true);
        ShowPerfectSync(true, sync);
        UpdateLayout();
        if (!PwSync.IsVisible || PwSync.IsEnabled || !PwLimited.IsVisible || PwSignIn.IsVisible ||
            !PwNumbers.Text.Contains("23/30") || !PwNumbers.Text.Contains("不可用 1") || PwShort.Text != "下载中" ||
            (compact && (!HistoryToggle.IsVisible || HistoryToggle.ActualWidth < 70)))
            throw new InvalidDataException("Perfect World download progress");
        SampleImage(compact ? "pw-progress-compact" : "pw-progress");
        if (compact)
        {
            SampleHistoryView(grid: true);
            if (!PwPanel.IsVisible || HistoryCards.ActualHeight < 160 || !PwNumbers.IsVisible)
                throw new InvalidDataException("Compact history grid with Perfect World panel");
            SampleImage("history-grid-pw-compact");
            SampleHistoryView(grid: false);
        }
        var missing = new SyncProgress("error", 576, 45, 0, 0, 0, 45, sync.UpdatedAt, true, LastIssue: "payload");
        ShowPerfectSync(true, missing);
        UpdateLayout();
        if (PwShort.Text != "战报不可用" || !PwNumbers.Text.Contains("候选 576 局") ||
            !PwNumbers.Text.Contains("3K+ 待核实") || PwNumbers.Text.Contains("45/576") ||
            !PwNumbers.Text.Contains("失败 45") || !PwSync.IsEnabled || PwPanel.ActualHeight > 146)
            throw new InvalidDataException("Unverified Perfect World reports shown as checked");
        SampleImage(compact ? "pw-unavailable-compact" : "pw-unavailable");
        var fresh = missing with { LastIssue = null, Failed = 0, CheckedMatches = 0, Verified = 0 };
        foreach (var (issue, expected) in new[] { ("report901", "战报不可用"), ("reports", "战报不可用"),
            ("download", "下载异常"), ("network", "网络异常") })
        {
            ShowPerfectSync(true, fresh with { Issue = issue });
            if (PwShort.Text != expected || !PwState.Text.Contains("自动重试") ||
                !PwNumbers.Text.Contains("3K+ 待核实") || (issue == "report901" && !PwState.Text.Contains("901")))
                throw new InvalidDataException("Perfect World retry state " + issue);
        }
        foreach (var state in new[] { "queued", "scanning" })
        {
            ShowPerfectSync(true, fresh with { State = state, Found = 0 });
            if (PwNumbers.Text.Length != 0 || PwSync.IsEnabled)
                throw new InvalidDataException("Perfect World missing list shown as zero qualifying matches");
        }
        ShowPerfectSync(true, sync with { State = "partial", Verified = 19, Failed = 4 });
        if (PwShort.Text != "部分待核实" || !PwNumbers.Text.Contains("已核实 19/30") ||
            !PwNumbers.Text.Contains("3K+ 7 局") || !PwNumbers.Text.Contains("已下载 5"))
            throw new InvalidDataException("Perfect World partial success");
        ShowPerfectSync(true, fresh with { State = "complete", Verified = 576, CheckedMatches = 576, Limited = false });
        if (!PwNumbers.Text.Contains("3K+ 0 局")) throw new InvalidDataException("Verified zero 3K matches");
        ShowPerfectSync(true, sync with { State = "complete", Moments = 1, MomentRounds = 2 });
        if (!PwNumbers.Text.Contains("Demo 不可用 1（时刻补回 1 局）") || !PwState.Text.Contains("2 个回合"))
            throw new InvalidDataException("Separate Demo and platform video counts");
        var waiting = sync with { State = "paused" };
        ShowPerfectSync(true, waiting);
        if (PwShort.Text != "等待下批" || !PwSync.IsEnabled) throw new InvalidDataException("Next sync batch");
        ShowPerfectSync(true, waiting, paused: true);
        if (PwShort.Text != "已暂停" || PwSync.IsEnabled) throw new InvalidDataException("User-paused sync");
        foreach (var policy in policies)
        {
            Click(policy);
            if (!Equals(policy.Tag, "active") || policies.Count(p => Equals(p.Tag, "active")) != 1)
                throw new InvalidDataException("Demo retention period");
        }
        foreach (bool keep in new[] { false, true })
        {
            PwKeepUnfinished.IsChecked = keep;
            PwKeepUnfinished.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            if (!PwRetentionPolicy.Text.Contains(keep ? "受保护" : "也会按期清理"))
                throw new InvalidDataException("Unfinished Demo protection");
        }
        Click(policies[1]);
        ShowPerfectSync(true, sync with { State = "complete" });
        if (!PwSync.IsEnabled) throw new InvalidDataException("Perfect World manual sync");
        ShowPerfectSync(true, sync with { State = "auth" });
        PwAddress.Password = "synthetic";
        if (!PwConnect.IsEnabled || !PwSignIn.IsVisible || !PwDisconnect.IsVisible || PwSync.IsVisible)
            throw new InvalidDataException("Perfect World reconnect");
        Click(PwToggle);
        using var cleared = PwAddress.SecurePassword;
        if (PwPanel.IsVisible || cleared.Length != 0 || PwConnect.IsEnabled)
            throw new InvalidDataException("Perfect World panel cleanup");
        ShowPerfectSync(false, null);
        if (compact) HistoryControls.Visibility = Visibility.Collapsed;
    }

    private async Task VerifyTabs(Movie selected, double saved)
    {
        var original = Video.Source;
        var card = Cards.Children[0];
        // saved comes from the running clock. Immediately after Play/Pause the
        // WPF decoder can still report the previous seek target for one tick.
        if (!running) throw new InvalidDataException("Expected a playing video");
        Pages.SelectedItem = HistoryTab;
        await Task.Delay(220);
        var paused = Video.Position.TotalSeconds;
        if (running || progress.IsEnabled || !HistoryPage.IsVisible || Body.IsVisible || Share.IsVisible ||
            Matches.Items.Count != movies.Length || !Video.IsLoaded || FolderLabel.Text != "打开素材目录" ||
            Math.Abs(paused - saved) > .15)
            throw new InvalidDataException("History tab");
        if (sample)
        {
            HistoryControls.Visibility = Visibility.Visible;
            HistoryToggle.Content = "暂停补剪";
            HistorySummary.Text = VerifyPlaybackLabel();
        }
        SampleImage("history");
        if (sample)
        {
            VerifyViewPreference();
            if (HistoryView.SelectedIndex != 0) throw new InvalidDataException("Sample must start in list view");
            SampleHistoryView(grid: true);
            SampleImage("history-grid");
            SampleHistoryView(grid: false);
        }
        VerifyPerfectPanel(compact: false);
        Pages.SelectedItem = PlaybackTab;
        await Task.Delay(150);
        Program.Log($"Tab position: playing={saved:F3}, history={paused:F3}, returned={Video.Position.TotalSeconds:F3}");
        if (!Body.IsVisible || !Share.IsVisible || !opened || running || Video.Source != original ||
            Cards.Children[0] != card || Math.Abs(Video.Position.TotalSeconds - saved) > .15)
            throw new InvalidDataException("Tab return lost playback state");
        Start();
        Pages.SelectedItem = HistoryTab;
        Pages.SelectedItem = PlaybackTab;
        await Task.Delay(250);
        if (running || Math.Abs(Video.Position.TotalSeconds - paused) > .15)
            throw new InvalidDataException("Rapid tab switch lost playback state");
        Program.Log($"History tab preserved playback after rapid switch at {Video.Position.TotalSeconds:F3}s");
        if (!sample)
        {
            await VerifyRecentFilm();
            return;
        }

        OpenShare(this, new RoutedEventArgs());
        if (Scope.Items.Count != selected.Rounds.Length+1) throw new InvalidDataException("Share scope");
        SampleImage("share");
        ClosePanel();
        OpenSettings(this, new RoutedEventArgs());
        SampleImage("settings");
        ClosePanel();
        await VerifyGallery(selected);
        await Task.Delay(240);
        SampleImage("compact");
        double originalWidth = Stage.ActualWidth;
        ToggleRail.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UpdateLayout();
        if (Rail.IsVisible || Stage.ActualWidth < originalWidth + 180 || !opened || running)
            throw new InvalidDataException("Collapsed rail");
        SampleImage("collapsed");
        ToggleRail.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pages.SelectedItem = GalleryTab;
        await Task.Delay(220);
        SampleImage("gallery-compact");
        if (!GalleryTab.IsVisible || !GalleryList.IsVisible || visibleFilms.Length != 3)
            throw new InvalidDataException("Compact gallery");
        saved = Video.Position.TotalSeconds;
        Pages.SelectedItem = HistoryTab;
        await Task.Delay(200);
        if (FindButton(Matches.ItemContainerGenerator.ContainerFromIndex(0)) is not { ActualHeight: <= 50 })
            throw new InvalidDataException("History row density");
        SampleImage("history-compact");
        SampleHistoryView(grid: true);
        SampleImage("history-grid-compact");
        SampleHistoryView(grid: false);
        MatchFilter.SelectedIndex = 3;
        if (Matches.Items.Count != 1 || Matches.Items[0] is not MatchRow { Best: "5K" })
            throw new InvalidDataException("History filter");
        SampleHistoryView(grid: true);
        MatchFilter.SelectedIndex = 1;
        if (HistoryCards.Items.Count != 1 || HistoryCards.Items[0] is not MatchRow[] filtered ||
            filtered.Length != 1 || filtered[0].Best != "3K")
            throw new InvalidDataException("History grid filter");
        var allMatches = matches;
        matches = matches.Where(row => row.Best != "3K").ToArray();
        ShowMatches();
        SampleHistoryView(grid: true);
        if (!NoMatches.IsVisible || EmptyMatches.Text != "无匹配对局")
            throw new InvalidDataException("History grid empty filter");
        SampleHistoryView(grid: false);
        matches = allMatches;
        MatchFilter.SelectedIndex = 0;
        VerifyPerfectPanel(compact: true);
        ClickHistoryItem(0);
        if (HistoryTab.IsSelected || !opened || current?.Url != selected.Url || Math.Abs(Video.Position.TotalSeconds - saved) > .15)
            throw new InvalidDataException("Reopening current match reset playback");
        Pages.SelectedItem = HistoryTab;
        Matches.ScrollIntoView(Matches.Items[0]);
        Matches.UpdateLayout();
        if (RoundButton(Matches, 18) is not { IsVisible: true } round)
            throw new InvalidDataException("Missing chapter shortcut");
        round.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (active != 2 || !running || !PlaybackTab.IsSelected) throw new InvalidDataException("Chapter shortcut");
        Pages.SelectedItem = HistoryTab;
        var rows = matches;
        // ScrollIntoView uses record equality. Reused dates must not cause a
        // later copy to compare equal to an earlier row in the test library.
        matches = Enumerable.Range(0, 6).SelectMany(day => rows.Select(row => row with
        {
            Current = false,
            Movie = row.Movie with { Date = DateTime.ParseExact(row.Movie.Date, "yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture).AddDays(-7*day).ToString("yyyy-MM-dd HH:mm") }
        })).ToArray();
        ShowMatches();
        await Task.Delay(140);
        Matches.ScrollIntoView(Matches.Items[^1]);
        await Task.Delay(150);
        SampleImage("history-scroll");
        if (Matches.ItemContainerGenerator.ContainerFromIndex(4) is not null ||
            Matches.ItemContainerGenerator.ContainerFromIndex(Matches.Items.Count - 1) == null)
            throw new InvalidDataException("History list virtualization");
        SampleHistoryView(grid: true);
        await Task.Delay(150);
        SampleImage("history-grid-scroll");
        if (!LastRowInView(HistoryCards) || HistoryCards.ItemContainerGenerator.ContainerFromIndex(0) != null)
            throw new InvalidDataException("History grid virtualization or scroll anchor");
        Width = 1440;
        await Task.Delay(160);
        if (HistoryCards.Items.Count != 6 || !LastRowInView(HistoryCards))
            throw new InvalidDataException("Grid wide resize lost last match");
        Width = 850;
        await Task.Delay(160);
        if (HistoryCards.Items.Count != 8 || !LastRowInView(HistoryCards))
            throw new InvalidDataException("Grid compact resize lost last match");
        SampleHistoryView(grid: false);
        await Task.Delay(150);
        if (!LastRowInView(Matches)) throw new InvalidDataException("History list return lost scroll anchor");
        matches = rows;
        ShowMatches();
        ClickHistoryItem(1);
        await WaitForMovie();
        if (!PlaybackTab.IsSelected || current != movies[1] || active != 0 || running ||
            Video.Source == original || Video.Position.TotalSeconds > .15 || Cards.Children.Count != 2)
            throw new InvalidDataException("Selecting another match");
        if (episodeIndex != 1 || fromGallery || !PlayEpisode(0)) throw new InvalidDataException("History queue");
        await WaitForMovie();
        if (edition != Edition.Original || current?.Name != movies[0].Name || !running)
            throw new InvalidDataException("Previous history movie");
        Select(null, new Result("", "de_dust2", "2026-12-26 21:30"));
        if (Share.IsEnabled || Export.IsEnabled || !Browse.IsVisible || !Body.IsVisible)
            throw new InvalidDataException("Empty result");
        SampleImage("empty");
        Browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!HistoryTab.IsSelected) throw new InvalidDataException("Browse empty result");
        ClickHistoryItem(movies.Length - 1);
        await WaitForMovie();
        if (current != movies[^1] || current.Rounds.Length != 0 || Export.IsEnabled || !Share.IsEnabled)
            throw new InvalidDataException("Unindexed movie");
        Pages.SelectedItem = HistoryTab;
        SampleHistoryView(grid: true);
        ClickHistoryCard(movies[0]);
        await WaitForMovie();
        if (!PlaybackTab.IsSelected || current != movies[0] || edition != Edition.Original || running ||
            !ReferenceEquals(CurrentLibrary, library) || Video.Source != original)
            throw new InvalidDataException("History card must open the original, even if a rhythm edit exists");
        Pages.SelectedItem = HistoryTab;
        if (HistoryView.SelectedIndex != 1) throw new InvalidDataException("History grid lost across tabs");
        ClickHistoryCard(movies[^1]);
        await WaitForMovie();
        if (!PlaybackTab.IsSelected || current != movies[^1] || edition != Edition.Original ||
            Export.IsEnabled || !Share.IsEnabled)
            throw new InvalidDataException("Unindexed history card");
        movies = [];
        Select(null);
        Pages.SelectedItem = HistoryTab;
        SampleHistoryView(grid: true);
        SampleHistoryView(grid: false);
        if (!NoMatches.IsVisible || Matches.Items.Count != 0) throw new InvalidDataException("Empty library");
        SampleImage("no-history");
        Program.Log("History: list/grid switch, filters, scroll, original, other, empty and unindexed verified");
    }

    // Exercise the same gallery and first-card path as a manual launch. No screenshots.
    private async Task VerifyRecentFilm()
    {
        OpenRecentFilms();
        if (films.Length == 0) return;
        UpdateLayout();
        var cards = GalleryList.Items.Cast<Film[]>().SelectMany(row => row).ToArray();
        if (!cards.Select(c => c.Clip).SequenceEqual(films.OrderByDescending(f => f.WrittenUtc)) ||
            !GalleryPage.IsVisible || !Video.IsMuted)
            throw new InvalidDataException("Recent gallery");
        Program.Log($"Gallery: {FilmCount.Text}, {GalleryList.Items.Count} rows, " +
            $"perfect={cards.Count(f => f.Source?.Source == "perfectworld")}");
        Viewport(GalleryList)?.ScrollToBottom();
        await Task.Delay(150);
        if (!LastRowInView(GalleryList)) throw new InvalidDataException("Gallery end unreachable");
        FilmOrder.SelectedIndex = 1;
        await Task.Delay(150);
        if (Viewport(GalleryList)?.VerticalOffset != 0 || visibleFilms[0].Clip != films[0])
            throw new InvalidDataException("Match order or scroll reset");
        FilmOrder.SelectedIndex = 0;
        GalleryList.UpdateLayout();
        var first = GalleryList.ItemContainerGenerator.ContainerFromIndex(0);
        if (first == null || FindButton(first) is not { IsVisible: true } button)
            throw new InvalidDataException("No recent film card");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForMovie();
        await Task.Delay(850);
        if (!PlaybackTab.IsSelected || !Video.IsMuted || !running || Video.Position.TotalSeconds <= 0 ||
            current?.Name != cards[0].Clip.Name) throw new InvalidDataException("Recent film playback");
        Program.Log($"Recent film verified: {edition}, {current.Map}, {current.Rounds.Sum(c => c.Kills)} kills, " +
            $"{Video.NaturalVideoWidth}x{Video.NaturalVideoHeight}, {duration:F2}s");
    }

    private async void Verify()
    {
        try
        {
            await WaitForMovie();
            await Task.Delay(750);
            SampleImage("layout");
            var selected = current!;
            var part = selected.Rounds.ElementAtOrDefault(1);
            double target = part != null ? part.StartFrame / (double)selected.Fps : Math.Min(.5, duration * .2);
            Seek(target);
            await Task.Delay(350);
            if (Math.Abs(Video.Position.TotalSeconds-target) > .15 || (part != null && active != 1))
                throw new InvalidDataException("Seek failed");
            Start();
            await Task.Delay(650);
            double saved = Video.Position.TotalSeconds;
            if (saved <= target + .08) throw new InvalidDataException("Playback clock not advancing");
            await VerifyTabs(selected, saved);
            Program.Log($"Native seek and playback verified at {target:F2} -> {saved:F2}s");
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            Program.Log($"Native check process {process.Id}: private={process.PrivateMemorySize64/1048576d:F1} MiB, working set={process.WorkingSet64/1048576d:F1} MiB");
            Verified = true;
            Program.Log("Native verification passed");
        }
        catch (Exception ex) { Program.Log("Native verification failed: " + ex.Message); }
        finally { Close(); }
    }
}
