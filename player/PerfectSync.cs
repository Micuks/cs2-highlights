using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CsHighlights.Shared;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow
{
    private sealed record SyncProgress(string State, int Found, int CheckedMatches, int Eligible, int Downloaded,
        int Expired, int Failed, DateTimeOffset UpdatedAt, bool Limited, string? Issue = null,
        string? LastIssue = null, int? Verified = null, int Moments = 0, int MomentRounds = 0,
        int MomentFailed = 0, string? MomentIssue = null);

    private sealed record RetentionStatus(DateTimeOffset UpdatedAt, int Removed, long RemovedBytes,
        int ProtectedCount, int Eligible, long EligibleBytes);

    private static T? ReadPerfectStatus<T>(string name) where T : class
    {
        var file = new FileInfo(Path.Combine(Program.Home, "history", name));
        if (!file.Exists) return null;
        if (((File.GetAttributes(Program.Home) | file.Directory!.Attributes | file.Attributes)
             & FileAttributes.ReparsePoint) != 0) throw new IOException();
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is < 1 or >= 4096) throw new JsonException();
        return JsonSerializer.Deserialize<T>(stream, HistoryJson) ?? throw new JsonException();
    }

    private static SyncProgress? ReadPerfectSync()
    {
        var progress = ReadPerfectStatus<SyncProgress>("pw-sync.json");
        if (progress == null) return null;
        return progress is { Found: >= 0, CheckedMatches: >= 0, Eligible: >= 0, Downloaded: >= 0,
            Expired: >= 0, Failed: >= 0, Verified: null or >= 0, Moments: >= 0, MomentRounds: >= 0,
            MomentFailed: >= 0 } && progress.UpdatedAt != default
            ? progress : throw new JsonException();
    }

    private static string DemoSpace(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / 1073741824d:0.##} GiB",
        >= 1L << 20 => $"{bytes / 1048576d:0.##} MiB",
        >= 1024 => $"{bytes / 1024d:0.##} KiB",
        _ => $"{bytes} B"
    };

    private void ShowRetentionStatus(RetentionStatus? status)
    {
        PwRetentionStatus.Text = status == null ? "暂无清理记录" :
            $"上次清理 {status.Removed} 份 · {DemoSpace(status.RemovedBytes)} · 保护 {status.ProtectedCount} 份";
        PwRetentionStatus.ToolTip = status == null ? null :
            $"{status.UpdatedAt.LocalDateTime:yyyy-MM-dd HH:mm}  ·  清理前符合条件 {status.Eligible} 份，{DemoSpace(status.EligibleBytes)}";
    }

    private void RefreshRetentionStatus()
    {
        if (check || !PwPanel.IsVisible) return;
        try
        {
            var status = ReadPerfectStatus<RetentionStatus>("pw-retention.json");
            if (status != null && (status.UpdatedAt == default || status.Removed < 0 || status.RemovedBytes < 0 ||
                status.ProtectedCount < 0 || status.Eligible < 0 || status.EligibleBytes < 0)) throw new JsonException();
            ShowRetentionStatus(status);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            PwRetentionStatus.Text = "暂时无法读取清理记录";
            PwRetentionStatus.ToolTip = null;
        }
    }

    private int displayedMonths;

    private void ShowDemoRetention(int months, bool keep)
    {
        displayedMonths = months;
        foreach (var option in PwRetentionOptions.Children.OfType<Button>())
        {
            bool selected = Equals(option.CommandParameter, months.ToString());
            option.Tag = selected ? "active" : null;
            AutomationProperties.SetItemStatus(option, selected ? "已选择" : "");
        }
        PwKeepUnfinished.IsChecked = keep;
        PwRetentionPolicy.Text = months == 0 ? "已关闭清理" :
            keep ? "未成片的 3杀+ 受保护" : "未成片也会按期清理";
    }

    private void LoadDemoRetention()
    {
        PwRetentionError.Visibility = Visibility.Collapsed;
        try
        {
            if (check) ShowDemoRetention(3, true);
            else ShowDemoRetention(DemoRetention.Months, DemoRetention.KeepUnfinished);
            PwRetentionOptions.IsEnabled = PwKeepUnfinished.IsEnabled = true;
        }
        catch
        {
            PwRetentionOptions.IsEnabled = PwKeepUnfinished.IsEnabled = false;
            PwRetentionError.Text = "保留设置读取失败，请重新展开面板";
            PwRetentionError.Visibility = Visibility.Visible;
        }
    }

    // Click handlers only. Rendering a saved choice or refreshing history must
    // never change the retention policy, even when the account is disconnected.
    private void ChangeDemoRetention(object sender, RoutedEventArgs e)
    {
        if (closed || retiring || !PwPanel.IsVisible || (check && !sample)) return;
        int months = displayedMonths;
        bool keep = PwKeepUnfinished.IsChecked == true;
        try
        {
            if (sender == PwKeepUnfinished)
            {
                if (!check) DemoRetention.KeepUnfinished = keep;
            }
            else if (sender is Button { CommandParameter: string choice } &&
                int.TryParse(choice, out months) && months is 0 or 3 or 6 or 12)
            {
                if (!check) DemoRetention.Months = months;
            }
            else return;
            ShowDemoRetention(months, keep);
            PwRetentionError.Visibility = Visibility.Collapsed;
        }
        catch
        {
            LoadDemoRetention();
            PwRetentionError.Text = "保留设置保存失败，请稍后重试";
            PwRetentionError.Visibility = Visibility.Visible;
        }
    }

    // The history timer reads only progress. Re-check the local connection on
    // entry or user actions, without retaining the credential itself.
    private bool? pwConnected;

    private void RefreshPerfectSync(bool checkConnection = true)
    {
        if (check || closed || retiring || !HistoryPage.IsVisible || WindowState == WindowState.Minimized) return;
        RefreshRetentionStatus();
        if (checkConnection || pwConnected == null)
        {
            try { pwConnected = PerfectAccount.IsConnected; }
            catch { pwConnected = null; ShowPerfectSync(null, null); return; }
        }
        try
        {
            ShowPerfectSync(pwConnected, ReadPerfectSync(),
                paused: File.Exists(Path.Combine(Program.Home, "history.disabled")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ShowPerfectSync(pwConnected, null, unreadable: true);
        }
    }

    private static string PerfectNumbers(SyncProgress? sync)
    {
        if (sync == null || sync.Found == 0 || sync.State == "queued") return "";

        // Older workers counted failed lookups in checkedMatches. The number of
        // verified reports cannot be reconstructed from mixed report/download failures.
        int? verified = sync.Verified ?? (sync.Failed == 0 ? sync.CheckedMatches : (int?)null);
        string progress = verified is > 0 ? $"已核实 {verified}/{sync.Found} 局" :
            verified == null && sync.CheckedMatches > sync.Failed ? $"已处理 {sync.CheckedMatches}/{sync.Found} 局" :
            $"候选 {sync.Found} 局";
        bool complete = sync.State == "complete" && verified == sync.Found && !sync.Limited;
        string qualifying = sync.Eligible > 0 || complete ? $"3K+ {sync.Eligible} 局" : "3K+ 待核实";
        return $"{progress}  ·  {qualifying}" +
            (sync.Downloaded > 0 || sync.Eligible > 0 ? $"  ·  已下载 {sync.Downloaded}" : "") +
            (sync.Expired > 0 ? $"  ·  Demo 不可用 {sync.Expired}" : "") +
            (sync.Moments > 0 ? $"（时刻补回 {sync.Moments} 局）" : "") +
            (sync.Failed > 0 ? $"  ·  失败 {sync.Failed}" : "");
    }

    private void ShowPerfectSync(bool? connected, SyncProgress? sync, bool unreadable = false, bool paused = false)
    {
        bool linked = connected == true;
        bool expired = sync?.State == "auth";
        bool signIn = connected == false || expired;
        if (!linked && !expired) sync = null;
        var (brief, detail) = (connected, sync?.State) switch
        {
            (null, _) => ("读取失败", "无法访问 Windows 凭据管理器，请稍后重试"),
            (_, "auth") => ("需授权", "授权失效，请重新登录"),
            (false, _) => ("", "未连接"),
            (_, null) when unreadable => ("状态异常", "暂时无法读取同步进度"),
            (_, _) when paused => ("已暂停", "恢复补剪后继续同步"),
            (_, null or "disconnected") => ("已连接", "已连接，可手动同步"),
            (_, "queued") => ("等待空闲", "已排队，退出游戏且负载较低时同步"),
            (_, "scanning") when sync.Found == 0 => ("读取中", "正在读取对局列表"),
            (_, "scanning") => ("核对中", "正在核对本人击杀记录"),
            (_, "downloading") => ("下载中", "正在下载 Demo"),
            (_, "paused") => ("等待下批", "下次空闲时自动继续"),
            (_, "complete") when sync.Failed > 0 => ("部分失败", "有对局未能同步"),
            (_, "complete") when sync.MomentIssue == "disk" => ("空间不足", "Demo 已同步，完美时刻等待释放空间"),
            (_, "complete") when sync.MomentFailed > 0 || sync.MomentIssue != null =>
                ("时刻待重试", "Demo 已同步，下次同步时重试完美时刻"),
            (_, "complete") when sync.Moments > 0 => ("已完成", $"完美时刻已保存 {sync.MomentRounds} 个回合"),
            (_, "complete") => ("已完成", "本次同步已完成"),
            (_, "empty") => ("暂无对局", "未找到近期对局"),
            (_, "partial" or "error") when sync.Issue == "download" => ("下载异常", "Demo 下载服务不可用，稍后自动重试"),
            (_, "partial" or "error") when sync.Issue == "network" => ("网络异常", "网络连接异常，稍后自动重试"),
            (_, "partial") => ("部分待核实", "部分战报待核实，稍后自动重试"),
            (_, "error") when sync.Issue == "report901" => ("战报不可用", "完美未返回战报（901），稍后自动重试"),
            (_, "error") when sync.Issue == "reports" || sync.LastIssue == "payload" =>
                ("战报不可用", "暂未获取战报，稍后自动重试"),
            (_, "error") => ("同步失败", "同步失败，稍后自动重试"),
            (_, "disk") => ("空间不足", "请释放磁盘空间后重试"),
            _ => ("状态异常", "无法识别同步状态")
        };
        PwTitle.Text = linked ? "完美同步" : "连接完美";
        PwShort.Text = brief;
        PwShort.Visibility = VisibleIf(brief.Length > 0);
        PwState.Text = detail;
        PwUpdated.Text = sync == null ? "" : $"{sync.UpdatedAt.LocalDateTime:MM-dd HH:mm} 更新";
        PwSignIn.Visibility = VisibleIf(signIn);
        if (!signIn && PwConnect.IsEnabled) PwAddress.Clear();
        PwActions.Visibility = VisibleIf(linked);
        PwNumbers.Visibility = VisibleIf(!signIn);
        PwSync.Visibility = VisibleIf(!expired);
        PwSync.IsEnabled = !paused && sync?.State is not ("queued" or "scanning" or "downloading");
        PwNumbers.Text = PerfectNumbers(sync);
        PwLimited.Visibility = VisibleIf(!signIn && sync?.Limited == true);
    }

    private void PerfectError(string message)
    {
        PwState.Visibility = PwUpdated.Visibility = VisibleIf(message.Length == 0);
        PwError.Text = message;
        PwError.Visibility = VisibleIf(message.Length > 0);
    }

    private void PerfectAddressChanged(object sender, RoutedEventArgs e)
    {
        using var input = PwAddress.SecurePassword;
        PwPlaceholder.Visibility = VisibleIf(input.Length == 0);
        PwConnect.IsEnabled = input.Length > 0;
    }

    private void ClosePerfectPanel()
    {
        PwAddress.Clear();
        PerfectError("");
        PwPanel.Visibility = Visibility.Collapsed;
        PwChevron.Text = "\uE70D";
    }

    private void TogglePerfectPanel(object sender, RoutedEventArgs e)
    {
        if (PwPanel.IsVisible) { ClosePerfectPanel(); return; }
        PwChevron.Text = "\uE70E";
        PwPanel.Visibility = Visibility.Visible;
        LoadDemoRetention();
        RefreshPerfectSync();
    }

    private void OpenPerfectLogin(object sender, RoutedEventArgs e)
    {
        if (check || closed || retiring || !PwBrowser.IsVisible) return;
        PerfectError("");
        try
        {
            using var browser = Process.Start(new ProcessStartInfo("https://partner.wmpvp.com/#/login")
                { UseShellExecute = true });
        }
        catch { PerfectError("无法打开浏览器，请检查默认设置"); }
    }

    // Only explicit user actions change the account store. Never log exception
    // details or pass the login redirect to a browser, command line or history.
    private void ConnectPerfect(object sender, RoutedEventArgs e)
    {
        if (check || closed || retiring || !PwConnect.IsVisible || !PwConnect.IsEnabled) return;
        PerfectError("");
        try { PerfectAccount.Connect(PwAddress.Password); }
        catch { PerfectError("授权失败，请重新登录并复制完整地址"); }
        finally { PwAddress.Clear(); }
        RefreshPerfectSync();
    }

    private void RequestPerfectSync(object sender, RoutedEventArgs e)
    {
        if (check || closed || retiring || !PwSync.IsVisible || !PwSync.IsEnabled) return;
        PerfectError("");
        try { PerfectAccount.RequestSync(); }
        catch { PerfectError("同步请求失败，请稍后重试"); }
        RefreshPerfectSync();
    }

    private void DisconnectPerfect(object sender, RoutedEventArgs e)
    {
        if (check || closed || retiring || !PwDisconnect.IsVisible) return;
        PerfectError("");
        PwAddress.Clear();
        try { PerfectAccount.Disconnect(); }
        catch { PerfectError("断开授权失败，请稍后重试"); }
        RefreshPerfectSync();
    }
}
