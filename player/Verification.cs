using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow
{
    // Synthetic sample only. Never capture a user window or real recording.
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

    private async Task WaitForMovie()
    {
        for (int i = 0; i < 80 && !opened && Empty.Visibility != Visibility.Visible; i++)
            await Task.Delay(125);
        if (!opened || current == null || Video.NaturalVideoWidth <= 0 || duration < .4)
            throw new InvalidDataException("No playable H264");
    }

    private static Button? FindButton(DependencyObject element)
    {
        if (element is Button button) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindButton(VisualTreeHelper.GetChild(element, i)) is { } child) return child;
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
            Matches.Items.Count != movies.Length || !Video.IsLoaded || FolderLabel.Text != "打开集锦目录" ||
            Math.Abs(paused - saved) > .15)
            throw new InvalidDataException("History tab");
        SampleImage("history");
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
        if (!sample) return;

        OpenShare(this, new RoutedEventArgs());
        if (Scope.Items.Count != selected.Rounds.Length+1) throw new InvalidDataException("Share scope");
        SampleImage("share");
        ClosePanel();
        OpenSettings(this, new RoutedEventArgs());
        SampleImage("settings");
        ClosePanel();
        Width = 850;
        Height = 520;
        await Task.Delay(240);
        SampleImage("compact");
        Pages.SelectedItem = HistoryTab;
        await Task.Delay(200);
        SampleImage("history-compact");
        ClickHistoryItem(0);
        if (HistoryTab.IsSelected || !opened || current != selected || Math.Abs(Video.Position.TotalSeconds - saved) > .15)
            throw new InvalidDataException("Reopening current match reset playback");
        Pages.SelectedItem = HistoryTab;
        ClickHistoryItem(1);
        await WaitForMovie();
        if (!PlaybackTab.IsSelected || current != movies[1] || active != 0 || running ||
            Video.Source == original || Video.Position.TotalSeconds > .15 || Cards.Children.Count != 2)
            throw new InvalidDataException("Selecting another match");
        Select(null, new Result("", "de_dust2", "2024-01-05 12:00"));
        if (Share.IsEnabled || Export.IsEnabled || !Browse.IsVisible || !Body.IsVisible)
            throw new InvalidDataException("Empty result");
        SampleImage("empty");
        Browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!HistoryTab.IsSelected) throw new InvalidDataException("Browse empty result");
        ClickHistoryItem(movies.Length - 1);
        await WaitForMovie();
        if (current != movies[^1] || current.Rounds.Length != 0 || Export.IsEnabled || !Share.IsEnabled)
            throw new InvalidDataException("Unindexed movie");
        movies = [];
        Select(null);
        Pages.SelectedItem = HistoryTab;
        if (!NoMatches.IsVisible || Matches.Items.Count != 0) throw new InvalidDataException("Empty library");
        SampleImage("no-history");
        Program.Log("History: current, other, empty, unindexed and no movies verified");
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
