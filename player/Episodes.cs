using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow
{
    // Snapshot only the filtered movie order. The gallery releases its visual
    // rows on tab change and a later backfill must not move the next button.
    private Movie[] episodes = [];
    private int episodeIndex = -1;
    private bool fromGallery, autoNext;
    private Edition preferredEdition;
    private sealed record Episode(int Index, Movie Movie, bool Current)
    {
        public int Number => Index + 1;
        public string Mark => Current ? "active" : "";
        public string Heading => Movie.Rounds.Length == 0 ? MapName(Movie.Map) :
            $"{MapName(Movie.Map)}  ·  {Movie.Rounds.Sum(r => r.Kills)} 杀";
        public string Detail => CompactDate(Movie);
        public string Length => Movie.TotalFrames > 0 ? Clock(Math.Round((double)Movie.TotalFrames / Movie.Fps)) : "";
        public string Description => $"{Number}  {Heading}    {Movie.Date}" + (Current ? "  正在播放" : "");
        public BitmapSource? Cover => CoverFor(Movie, thumbnail: true);
    }

    private void SetEpisodes(IEnumerable<Movie> source, bool gallery)
    {
        episodes = source.ToArray();
        fromGallery = gallery;
        preferredEdition = gallery ? Edition.Rhythm : Edition.Original;
        UpdateEpisodes();
    }

    private void UpdateEpisodes()
    {
        episodeIndex = Array.FindIndex(episodes, m => m.Name == current?.Name);
        bool listed = episodeIndex >= 0;
        EpisodeToggle.IsEnabled = listed;
        EpisodePosition.Text = listed ? $"{episodeIndex + 1}/{episodes.Length}" : "";
        void SetButton(Button button, int index, string label)
        {
            button.IsEnabled = listed && index >= 0 && index < episodes.Length;
            button.ToolTip = button.IsEnabled ? $"{label}  ·  {MapName(episodes[index].Map)}  {CompactDate(episodes[index])}" : label;
        }
        SetButton(PriorEpisode, episodeIndex - 1, "上一集（Ctrl + ← 或 Alt + ←）");
        SetButton(LaterEpisode, episodeIndex + 1, "下一集（Ctrl + → 或 Alt + →）");
    }

    private void CloseEpisodes()
    {
        if (EpisodePanel.Visibility != Visibility.Visible) return;
        if (!check && IsActive && EpisodePanel.IsKeyboardFocusWithin) EpisodeToggle.Focus();
        EpisodePanel.Visibility = Visibility.Collapsed;
        EpisodeList.ItemsSource = null;
        WakeControls();
    }

    private void ToggleEpisodes(object sender, RoutedEventArgs e)
    {
        if (EpisodePanel.Visibility == Visibility.Visible) { CloseEpisodes(); return; }
        if (!PlaybackTab.IsSelected || episodeIndex < 0 || exporting) return;
        WakeControls();
        EpisodeTitle.Text = $"{(fromGallery ? "集锦" : "历史对局")}  ·  {episodes.Length}";
        EpisodeList.ItemsSource = episodes.Select((m, i) => new Episode(i, m, i == episodeIndex)).ToArray();
        EpisodePanel.Visibility = Visibility.Visible;
        EpisodeList.UpdateLayout();
        EpisodeList.ScrollIntoView(EpisodeList.Items[episodeIndex]);
    }

    private void ToggleAutoNext(object sender, RoutedEventArgs e)
    {
        autoNext = !autoNext;
        AutoNext.Tag = autoNext ? "active" : "";
        AutoNext.Content = autoNext ? "连续播放 · 开" : "连续播放 · 关";
        if (autoNext && repeat) LoopClick(sender, e);
    }

    private void ChooseEpisode(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Episode row })
        {
            if (row.Index == episodeIndex) CloseEpisodes();
            else PlayEpisode(row.Index);
        }
    }

    private void StepEpisode(object sender, RoutedEventArgs e) =>
        PlayEpisode(episodeIndex + (sender == PriorEpisode ? -1 : 1));

    private bool PlayEpisode(int index)
    {
        if (!PlaybackTab.IsSelected || exporting || closed || retiring || episodeIndex < 0 ||
            index < 0 || index >= episodes.Length) return false;
        try
        {
            // Resolve on demand, so a freshly finished rhythm version is usable.
            var item = (fromGallery ? cuts : library).Find(episodes[index].Name);
            if (item != null)
            {
                var original = !fromGallery ? item : preferredEdition == Edition.Original ? FindVersion(library, item) : null;
                var cut = fromGallery ? item : preferredEdition != Edition.Original ? FindVersion(cuts, item) : null;
                var rhythm = preferredEdition == Edition.Rhythm && cut != null ? FindVersion(rhythms, cut, exact: true) : null;
                if (preferredEdition == Edition.Original && original != null) Select(original, play: true);
                else if (rhythm != null) Select(rhythm, version: Edition.Rhythm, play: true);
                else if (cut != null) Select(cut, version: Edition.Cut, play: true);
                else Select(item, play: true);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Notify("该视频已不可用，请重新打开片库");
        return false;
    }

    private bool EpisodeKey(Key key, ModifierKeys modifiers, bool held, Key systemKey = Key.None)
    {
        // WPF reports Alt+arrow as Key.System in PreviewKeyDown.
        if (key == Key.System && modifiers == ModifierKeys.Alt) key = systemKey;
        if (key == Key.Escape && EpisodePanel.Visibility == Visibility.Visible) { CloseEpisodes(); return true; }
        if (modifiers == ModifierKeys.None && key == Key.L)
        {
            if (!held) ToggleEpisodes(this, new RoutedEventArgs());
            return true;
        }
        if ((modifiers is ModifierKeys.Control or ModifierKeys.Alt) && key is Key.Left or Key.Right)
        {
            if (!held) PlayEpisode(episodeIndex + (key == Key.Left ? -1 : 1));
            return true;
        }
        if (modifiers == ModifierKeys.Shift && key is Key.Left or Key.Right)
        {
            int index = active + (key == Key.Left ? -1 : 1);
            if (!held && current?.Rounds.ElementAtOrDefault(index) is { } chapter) Jump(chapter);
            return true;
        }
        return false;
    }
}
