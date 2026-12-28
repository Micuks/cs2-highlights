using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow
{
    private void Notify(string text)
    {
        Note.Text = text;
        Toast.Visibility = Visibility.Visible;
        toastUntil = Environment.TickCount64 + 3000;
    }

    private void OpenShare(object sender, RoutedEventArgs e)
    {
        CloseEpisodes();
        if (current == null || exporting) return;
        Pause();
        DialogTitle.Text = $"分享视频 · {(IsRebuilt(current.Map) ? RebuiltDetail : EditionLabel)}";
        Scope.Items.Clear();
        Scope.Items.Add(edition == Edition.Original ? "整局素材" : "整部集锦");
        foreach (var c in current.Rounds) Scope.Items.Add($"第 {c.Round} 回合 · {Caption(c)}");
        Scope.SelectedIndex = 0;
        Options.Visibility = Visibility.Collapsed;
        Sharing.Visibility = Shade.Visibility = Visibility.Visible;
        Surface.IsEnabled = false;
        if (!check) Scope.Focus();
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        CloseEpisodes();
        Pause();
        DialogTitle.Text = "播放设置";
        Sharing.Visibility = Visibility.Collapsed;
        Options.Visibility = Shade.Visibility = Visibility.Visible;
        Surface.IsEnabled = false;
        if (!check) Mode.Focus();
    }

    private void Dismiss(object sender, RoutedEventArgs e) => ClosePanel();
    private void ClosePanel()
    {
        Shade.Visibility = Visibility.Collapsed;
        Surface.IsEnabled = true;
    }
    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (check || !Options.IsVisible || Mode.SelectedIndex < 0) return;
        try
        {
            File.WriteAllText(settings, Modes[Mode.SelectedIndex]);
            ClosePanel();
            Notify("已更新自动打开设置");
        }
        catch (Exception ex) { Program.Log("Mode: " + ex.Message); Notify("无法保存设置"); }
    }

    private static void Explore(string path, bool select)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            Arguments = (select ? "/select," : "") + "\"" + path + "\"",
            UseShellExecute = false, CreateNoWindow = true
        };
        using var process = Process.Start(info);
    }
    private void ShowFile(object sender, RoutedEventArgs e)
    {
        if (check) return;
        var selected = PlaybackTab.IsSelected ? current : null;
        try
        {
            if (selected != null) Explore(CurrentLibrary.FileFor(selected.Name), true);
            else if (GalleryTab.IsSelected)
            {
                var dir = Directory.CreateDirectory(CutRoot);
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                Explore(dir.FullName, false);
            }
            else Explore(Program.Root, false);
        }
        catch (Exception ex) { Program.Log("Reveal: " + ex.Message); Notify("找不到本地视频"); }
    }

    private enum Operation { Share, Copy, Path, Export }
    private void CopyMovie(object sender, RoutedEventArgs e) => Run(Operation.Copy, Scope.SelectedIndex - 1);
    private void CopyPath(object sender, RoutedEventArgs e) => Run(Operation.Path, Scope.SelectedIndex - 1);
    private void SystemShare(object sender, RoutedEventArgs e) => Run(Operation.Share, Scope.SelectedIndex - 1);
    private void ExportChapter(object sender, RoutedEventArgs e) => Run(Operation.Export, active);
    private async void Run(Operation operation, int index)
    {
        if (check || current == null || exporting || retiring) return;
        ClosePanel();
        exporting = true;
        Export.IsEnabled = Share.IsEnabled = false;
        try
        {
            string file = index < 0 ? CurrentLibrary.FileFor(current.Name) :
                await CurrentLibrary.ExportAsync(current.Name, current.Rounds[index].Round);
            if (closed || retiring || WindowState == WindowState.Minimized || (!live && playing.WaitOne(0))) return;
            switch (operation)
            {
                case Operation.Export: Explore(file, true); break;
                case Operation.Copy:
                    Clipboard.SetFileDropList(new StringCollection { file });
                    Notify("已复制视频文件，可粘贴到聊天窗口");
                    break;
                case Operation.Path:
                    Clipboard.SetText(file);
                    Notify("已复制本地路径");
                    break;
                case Operation.Share: await share.ShowAsync(Hwnd, file); break;
            }
        }
        catch (Exception ex)
        {
            Program.Log($"Action {operation}: {ex.Message}");
            Notify(operation == Operation.Share ? "系统分享不可用，请选择「复制视频文件」" : "操作失败，请检查本地文件");
        }
        finally
        {
            exporting = false;
            Export.IsEnabled = active >= 0;
            Share.IsEnabled = current != null;
            if (retiring && !closed) Close();
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (exporting)
        {
            retiring = true;
            e.Cancel = true;
            Hide();
            Pause();
            Video.Close();
            previews.Clear();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        poll.Stop();
        progress.Stop();
        previews.Dispose();
        Video.Close();
        share.Dispose();
        Program.Log("Native player closed");
        base.OnClosed(e);
    }
}
