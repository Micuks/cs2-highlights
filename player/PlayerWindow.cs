using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow : Window
{
    private readonly WindowsShare share = new();
    private readonly Library library = new(Program.Root, Path.Combine(Program.Home, "ffmpeg.exe"));
    private readonly Thumbnails previews = new();
    private readonly List<Grid> thumbs = [];
    private readonly string settings = Path.Combine(Program.Home, "player-mode.txt");
    private readonly EventWaitHandle playing, wakeAuto, wakeManual;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(360) };
    private readonly DispatcherTimer progress = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly bool check, sample;
    private Movie[] movies = [];
    private Movie? current;
    private bool live, opened, running, repeat, full, exporting, retiring, closed;
    private int active = -1;
    private long toastUntil, controlsUntil;
    private WindowState beforeFull;
    private double duration;
    private static readonly double[] Speeds = [1, 1.25, 1.5, 2, .5, .75];
    private static readonly string[] Modes = ["always", "clips", "never"];
    private int rate;
    public bool Verified { get; private set; }

    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(nint hwnd, int key, ref int value, int size);
    [DllImport("user32")] private static extern bool ShowWindow(nint hwnd, int mode);
    private nint Hwnd => new WindowInteropHelper(this).Handle;
    private static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private static string Clock(double at) => $"{(int)(at/60):00}:{(int)(at%60):00}";
    private static string Caption(Chapter c) => c.Kills switch { 3 => "三杀", 4 => "四杀", 5 => "五杀", _ => $"{c.Kills} 杀" };
    private static string MapName(string? name) => name switch
    {
        "de_dust2" => "炙热沙城 II", "de_inferno" => "炼狱小镇", "de_mirage" => "荒漠迷城",
        "de_ancient" => "远古遗迹", "de_nuke" => "核子危机", "de_overpass" => "死亡游乐园",
        "de_train" => "列车停放站", "de_vertigo" => "殒命大厦", "de_anubis" => "阿努比斯",
        "de_cache" => "死城之谜", null or "" => "本地集锦", _ => name
    };

    public PlayerWindow(bool automatic, bool check, bool sample, EventWaitHandle playing,
        EventWaitHandle wakeAuto, EventWaitHandle wakeManual)
    {
        this.playing = playing;
        this.wakeAuto = wakeAuto;
        this.wakeManual = wakeManual;
        this.check = check;
        this.sample = sample;
        live = !automatic && playing.WaitOne(0);
        InitializeComponent();
        ShowActivated = !automatic && !check;
        var work = SystemParameters.WorkArea;
        Width = Math.Min(1570, work.Width * .87);
        Height = Math.Min(work.Height * .93, Width * .57 + 66);
        if (check)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Top = -26000;
            Width = 1440;
            Height = 850;
            ShowInTaskbar = false;
            Opacity = 0;
            Video.IsMuted = true;
        }
        Track.Seek += Seek;
        Pages.SelectionChanged += ChangePage;
        Volume.ValueChanged += (_, _) => { Video.Volume = Volume.Value; Video.IsMuted = check || Volume.Value == 0; AudioIcon(); };
        SourceInitialized += (_, _) => { int dark = 1; DwmSetWindowAttribute(Hwnd, 20, ref dark, 4); };
        SizeChanged += (_, _) => Fit();
        MouseMove += (_, _) => WakeControls();
        PreviewKeyDown += Keyboard;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Pause(); };
        progress.Tick += (_, _) => Update(Video.Position.TotalSeconds);
        poll.Tick += Poll;
        Loaded += (_, _) =>
        {
            if (automatic && playing.WaitOne(0)) { Close(); return; }
            try { WindowsShare.CheckInterop(Hwnd); Program.Log("Share interop ready"); }
            catch (Exception ex) { Program.Log("Share interop unavailable: " + ex.Message); }
            string mode = File.Exists(settings) ? File.ReadAllText(settings).Trim() : Modes[0];
            Mode.SelectedIndex = Math.Max(0, Array.IndexOf(Modes, mode));
            Mode.SelectionChanged += ModeChanged;
            RefreshLibrary(automatic);
            poll.Start();
            if (check) Verify();
        };
    }

    private void Fit()
    {
        double pad = ActualWidth < 1050 ? 12 : 22;
        double rail = Math.Clamp(ActualWidth * .21, 225, 324);
        TopBar.Padding = new Thickness(pad, 0, pad, 0);
        TopBar.Height = ActualHeight < 700 ? 58 : 68;
        Brand.Width = rail + pad;
        Rail.Width = rail;
        Rail.Margin = new Thickness(0,0,pad,0);
        Body.Margin = new Thickness(full ? 0 : pad);
        HistoryPage.Margin = new Thickness(pad);
        Now.Visibility = VisibleIf(full || ActualWidth >= 1030);
        Format.Visibility = VisibleIf(full || ActualWidth >= 1240);
        Volume.Visibility = VisibleIf(full || ActualWidth >= 985);
        foreach (var thumb in thumbs) ResizePreview(thumb);
    }

    private void ResizePreview(Grid thumb)
    {
        thumb.Width = Math.Clamp(Rail.Width * .40, 84, 126);
        thumb.Height = thumb.Width * 9/16;
    }

    private void Poll(object? sender, EventArgs e)
    {
        if (retiring) return;
        bool next = playing.WaitOne(0);
        if (!check && next && !live)
        {
            // Release the decoder, UI and thumbnails before the next match.
            // An explicit file export may finish without raising Explorer.
            retiring = true;
            Program.Log("New game, releasing native player");
            if (exporting) { Pause(); Video.Close(); previews.Clear(); Hide(); }
            else Close();
            return;
        }
        live = next;
        if (check) return;
        bool auto = wakeAuto.WaitOne(0), manual = wakeManual.WaitOne(0);
        if (manual || (auto && !next))
        {
            SetFull(false);
            RefreshLibrary(!manual);
            ShowWindow(Hwnd, manual ? 9 : 4);
            if (manual) Activate();
        }
        if (Environment.TickCount64 > toastUntil) Toast.Visibility = Visibility.Collapsed;
        if (full && running && !Deck.IsMouseOver && Environment.TickCount64 > controlsUntil)
            Deck.Visibility = Visibility.Hidden;
    }

    private sealed record Result(string File, string Map, string Date);
    private void RefreshLibrary(bool latest)
    {
        Result? result = null;
        if (latest)
        {
            try
            {
                result = JsonSerializer.Deserialize<Result>(File.ReadAllBytes(Path.Combine(Program.Home, "latest.json")),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
            }
            catch (Exception ex) when (ex is JsonException or IOException) { Program.Log("Index: " + ex.Message); }
        }
        movies = library.List();
        Select(result == null ? movies.FirstOrDefault() : movies.FirstOrDefault(m => m.Name == result.File), result);
        Program.Log($"Native player ready, movies={movies.Length}, automatic={latest}, verification={check}");
    }

    private void Select(Movie? movie, Result? result = null)
    {
        ClosePanel();
        Pages.SelectedItem = PlaybackTab;
        Pause();
        Video.Close();
        Video.Source = null;
        opened = false;
        current = movie;
        active = -1;
        duration = movie == null ? 0 : movie.TotalFrames / (double)movie.Fps;
        Map.Text = MapName(movie?.Map ?? result?.Map);
        Date.Text = movie?.Date ?? result?.Date ?? "";
        Date.Visibility = VisibleIf(Date.Text.Length != 0);
        Stats.Text = movie is { Rounds.Length: > 0 }
            ? $"{movie.Rounds.Length} 段  ·  {movie.Rounds.Sum(c => c.Kills)} 杀" : "";
        Fit();
        Share.IsEnabled = movie != null && !exporting;
        FolderLabel.Text = movie == null ? "打开集锦目录" : "打开文件位置";
        Prev.IsEnabled = Next.IsEnabled = Export.IsEnabled = false;
        ExportLabel.Text = "导出本回合";
        Format.Text = Now.Text = "";
        Duration.Text = Clock(duration);
        Track.SetMovie(movie);
        Deck.Visibility = VisibleIf(movie != null);
        Empty.Visibility = VisibleIf(movie == null);
        BuildChapters();
        Update(0);
        if (movie == null)
        {
            EmptyTitle.Text = result == null ? "还没有本地集锦" : "本局没有可播放的集锦";
            EmptyNote.Text = "同一回合取得三杀或以上时，片段会自动保留。";
            Browse.Visibility = VisibleIf(movies.Length != 0);
            return;
        }
        Video.IsMuted = true;
        Video.Source = new Uri(movie.Url);
        Video.Play();
    }

    private void BuildChapters()
    {
        previews.Clear();
        thumbs.Clear();
        ChapterScroll.ScrollToTop();
        Cards.Children.Clear();
        if (current is { } selected)
        {
            var images = new List<Image>();
            for (int i = 0; i < Math.Max(1, selected.Rounds.Length); i++)
            {
                var chapter = selected.Rounds.ElementAtOrDefault(i);
                var image = new Image { Stretch = Stretch.UniformToFill };
                images.Add(image);
                var thumb = new Grid { Background = Brushes.Black, ClipToBounds = true, Margin = new Thickness(0,0,11,0) };
                thumbs.Add(thumb);
                ResizePreview(thumb);
                thumb.Children.Add(image);
                thumb.Children.Add(new TextBlock
                {
                    VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Right,
                    Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromArgb(190,10,10,12)),
                    FontSize = 11, Padding = new Thickness(4,1,4,1), Margin = new Thickness(3),
                    Text = chapter == null ? "全片" : Clock(Math.Round(chapter.Frames / (double)selected.Fps))
                });
                var card = AddCard(thumb, chapter == null ? "完整集锦" : Caption(chapter) + "时刻",
                    chapter == null ? $"{selected.Size / 1048576d:F1} MB" : $"第 {chapter.Round} 回合", () => Jump(chapter));
                if (i == active || chapter == null) card.Tag = "active";
            }
            previews.Load(selected, images);
        }
        if (Cards.Children.Count == 0)
            Cards.Children.Add(new TextBlock { Text = "本局没有已保存的片段",
                Foreground = (Brush)FindResource("Muted"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,20,0,0) });
    }

    private Button AddCard(FrameworkElement visual, string title, string detail, Action action)
    {
        var content = new DockPanel();
        content.Children.Add(visual);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = 15, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = detail, Foreground = (Brush)FindResource("Muted"), FontWeight = FontWeights.Normal,
            Margin = new Thickness(0,5,0,0), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        content.Children.Add(text);
        var card = new Button { Content = content, Style = (Style)FindResource("Card") };
        card.Click += (_, _) => action();
        AutomationProperties.SetName(card, title + " " + detail);
        Cards.Children.Add(card);
        return card;
    }

    private void Update(double at)
    {
        Track.Update(at, duration);
        string clock = Clock(at);
        if (At.Text != clock) At.Text = clock;
        if (current == null) return;
        int index = Array.FindLastIndex(current.Rounds, c => c.StartFrame <= at * current.Fps + .01);
        if (index == active) return;
        if (active >= 0) ((Button)Cards.Children[active]).Tag = "";
        active = index;
        if (active < 0) return;
        var card = (Button)Cards.Children[active];
        card.Tag = "active";
        card.BringIntoView();
        var chapter = current.Rounds[active];
        Prev.IsEnabled = active > 0;
        Next.IsEnabled = active + 1 < current.Rounds.Length;
        Now.Text = $"第 {chapter.Round} 回合  ·  {Caption(chapter)}";
        ExportLabel.Text = $"导出第 {chapter.Round} 回合";
        Export.IsEnabled = !exporting;
    }

    private void Opened(object sender, RoutedEventArgs e)
    {
        if (current == null || closed || retiring) return;
        if (Video.Source != new Uri(current.Url)) { Program.Log("Stale MediaOpened"); return; }
        Video.Pause();
        Video.Position = TimeSpan.Zero;
        Video.IsMuted = check || Volume.Value == 0;
        AudioIcon();
        opened = true;
        // Some decoders expose a whole-second estimate at MediaOpened.
        // The encoder's exact frame count is available for indexed clips.
        if (Video.NaturalDuration.HasTimeSpan)
        {
            double reported = Video.NaturalDuration.TimeSpan.TotalSeconds;
            if (duration <= 0 || Math.Abs(reported - duration) > 1) duration = reported;
        }
        Duration.Text = Clock(duration);
        Format.Text = $"{Video.NaturalVideoHeight}p{current.Fps}  ·  {current.Size/1048576d:F1} MB";
        Video.SpeedRatio = Speeds[rate];
        Update(Video.Position.TotalSeconds);
        Program.Log($"Decoded {Video.NaturalVideoWidth}x{Video.NaturalVideoHeight} {duration:F2}s, chapters={current.Rounds.Length}");
    }
    private void Failed(object sender, ExceptionRoutedEventArgs e)
    {
        if (retiring || closed || current == null) return;
        Program.Log("Video error: " + e.ErrorException);
        Pause();
        opened = false;
        Empty.Visibility = Visibility.Visible;
        Deck.Visibility = Visibility.Collapsed;
        EmptyTitle.Text = "无法播放视频";
        EmptyNote.Text = "可以打开文件位置，检查原文件是否完整。";
        Browse.Visibility = VisibleIf(movies.Length > 1);
    }
    private void Ended(object sender, RoutedEventArgs e)
    {
        if (repeat && !HistoryTab.IsSelected) { Seek(0); Start(); }
        else { Pause(); Update(duration); }
    }
    private void Start()
    {
        if (!opened || HistoryTab.IsSelected) return;
        if (Video.Position.TotalSeconds >= duration - .01) Seek(0);
        Video.Play();
        running = true;
        progress.Start();
        Center.Visibility = CenterArrow.Visibility = Visibility.Collapsed;
        Play.Content = "\uE769";
        WakeControls();
    }
    private void Pause()
    {
        if (opened) Video.Pause();
        running = false;
        progress.Stop();
        Center.Visibility = CenterArrow.Visibility = Visibility.Visible;
        Play.Content = "\uE768";
        WakeControls();
    }
    private void Seek(double seconds)
    {
        if (!opened) return;
        seconds = Math.Clamp(seconds, 0, duration);
        Video.Position = TimeSpan.FromSeconds(seconds);
        Update(seconds);
    }
    private void Toggle() { if (running) Pause(); else Start(); }
    private void StageClick(object sender, MouseButtonEventArgs e) { if (!Empty.IsVisible) Toggle(); }
    private void PlayClick(object sender, RoutedEventArgs e) => Toggle();
    private void Jump(Chapter? chapter)
    {
        if (current == null || !opened) return;
        Seek((chapter?.StartFrame ?? 0) / (double)current.Fps);
        Start();
    }
    private void Previous(object sender, RoutedEventArgs e) => Jump(current?.Rounds.ElementAtOrDefault(active-1));
    private void Following(object sender, RoutedEventArgs e) => Jump(current?.Rounds.ElementAtOrDefault(active+1));
    private void SpeedClick(object sender, RoutedEventArgs e)
    {
        rate = (rate + 1) % Speeds.Length;
        Rate.Content = Speeds[rate].ToString("0.##") + "×";
        Video.SpeedRatio = Speeds[rate];
    }
    private void LoopClick(object sender, RoutedEventArgs e)
    {
        repeat = !repeat;
        Loop.Foreground = repeat ? (Brush)FindResource("Mint") : Brushes.White;
    }
    private void AudioIcon() => Mute.Content = Video.IsMuted ? "\uE74F" : "\uE767";
    private void MuteClick(object sender, RoutedEventArgs e)
    {
        if (Video.Volume == 0) Volume.Value = .7;
        else Video.IsMuted = !Video.IsMuted;
        AudioIcon();
    }
    private void WakeControls()
    {
        controlsUntil = Environment.TickCount64 + 2400;
        if (Deck.Visibility == Visibility.Hidden) Deck.Visibility = Visibility.Visible;
    }
    private void Fullscreen(object sender, RoutedEventArgs e) => SetFull(!full);
    private void SetFull(bool value)
    {
        if (value == full) return;
        full = value;
        if (full)
        {
            beforeFull = WindowState;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = beforeFull;
        }
        TopBar.Visibility = Rail.Visibility = VisibleIf(!full);
        Grid.SetRow(Deck, full ? 0 : 1);
        WakeControls();
        Fit();
    }
    private void Keyboard(object sender, KeyEventArgs e)
    {
        if (Shade.IsVisible)
        {
            if (e.Key == Key.Escape && !Mode.IsDropDownOpen && !Scope.IsDropDownOpen) { ClosePanel(); e.Handled = true; }
            return;
        }
        if (e.Key == Key.Tab && e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Control))
        {
            SetFull(false);
            Pages.SelectedItem = HistoryTab.IsSelected ? PlaybackTab : HistoryTab;
            e.Handled = true;
            return;
        }
        if (HistoryTab.IsSelected)
        {
            if (e.Key == Key.Escape) { Pages.SelectedItem = PlaybackTab; e.Handled = true; }
            return;
        }
        if (!full && Pages.IsKeyboardFocusWithin && e.Key is Key.Left or Key.Right) return;
        if (!opened) { if (e.Key == Key.Escape) SetFull(false); return; }
        switch (e.Key)
        {
            case Key.Space: Toggle(); break;
            case Key.Left: Seek(Video.Position.TotalSeconds-5); break;
            case Key.Right: Seek(Video.Position.TotalSeconds+5); break;
            case Key.F: SetFull(!full); break;
            case Key.Escape: SetFull(false); break;
            case Key.M: MuteClick(sender, e); break;
            default: return;
        }
        e.Handled = true;
    }
}
