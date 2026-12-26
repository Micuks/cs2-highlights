using System.Windows;
using System.Windows.Controls;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow
{
    // History uses only the index already read for this library. Never start a
    // second decoder or a thumbnail job for the other matches in the list.
    private sealed record MatchRow(Movie Movie, bool Current)
    {
        public string Map => MapName(Movie.Map);
        public string Best => Movie.Rounds.Length == 0 ? "▶" : $"{Movie.Rounds.Max(c => c.Kills)}K";
        public string Summary => Movie.Rounds.Length == 0 ? "完整集锦" :
            $"{Movie.Rounds.Length} 个片段  ·  {Movie.Rounds.Sum(c => c.Kills)} 次击杀";
        public string Rounds => Movie.Rounds.Length == 0 ? "暂无回合索引" :
            string.Join("    ", Movie.Rounds.Select(c => $"R{c.Round} {Caption(c)}"));
        public string Length => Movie.TotalFrames == 0 ? "—" : Clock(Math.Round((double)Movie.TotalFrames / Movie.Fps));
        public string Size => $"{Movie.Size/1048576d:F1} MB";
        public string AccessibleName => $"{Map} {Movie.Date} {Summary}" + (Current ? " 当前对局" : "");
    }

    private void ShowHistory(object sender, RoutedEventArgs e) => Pages.SelectedItem = HistoryTab;

    private void ChangePage(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Pages) return;
        bool history = HistoryTab.IsSelected;
        if (history)
        {
            SetFull(false);
            Pause();
            if (Track.IsMouseCaptured) Track.ReleaseMouseCapture();
            var rows = movies.Select(m => new MatchRow(m, m.Name == current?.Name)).ToArray();
            Matches.ItemsSource = rows;
            HistoryCount.Text = $"共 {rows.Length} 局";
            NoMatches.Visibility = VisibleIf(rows.Length == 0);
        }
        Body.Visibility = Share.Visibility = VisibleIf(!history);
        HistoryPage.Visibility = VisibleIf(history);
        FolderLabel.Text = history || current == null ? "打开集锦目录" : "打开文件位置";
        if (history && Matches.Items.Count > 0)
            Matches.ScrollIntoView(Matches.Items.OfType<MatchRow>().FirstOrDefault(r => r.Current) ?? Matches.Items[0]);
        if (!check && IsActive && !Pages.IsKeyboardFocusWithin)
            (history ? HistoryTab : PlaybackTab).Focus();
    }

    private void OpenMatch(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MatchRow row } || !HistoryTab.IsSelected) return;
        if (row.Current && opened) Pages.SelectedItem = PlaybackTab;
        else Select(row.Movie);
    }
}
