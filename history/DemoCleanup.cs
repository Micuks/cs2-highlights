using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CsHighlights.Player;
using CsHighlights.Shared;
using Microsoft.Win32.SafeHandles;

namespace CsHighlights.History;

internal sealed record DownloadReceipt(int Version, string Key, string Extension, string Sha256,
    long Size, long Modified, DateTimeOffset Start);

internal sealed record CleanupStatus(DateTimeOffset UpdatedAt, RetentionPolicy Policy, int Removed,
    long RemovedBytes, int ProtectedCount, int Eligible, long EligibleBytes, bool Complete);

internal static class DemoCleanup
{
    private static readonly Regex Hash = new(@"\A[A-F0-9]{64}\z", RegexOptions.CultureInvariant);
    private sealed record Clip(string Key, string File);

    private static T Read<T>(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > 4096 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
        return Store.Read<T>(path);
    }

    // Save the match-to-original association before it leaves the three-month history view.
    // Keep the report, index and videos independent of the disposable download.
    public static void Remember(string root, string player, PerfectBackfill perfect, Action check)
    {
        string directory = Path.Combine(root, "pw-downloads");
        if (!Directory.Exists(directory)) return;
        EditQueue.CheckDirectory(directory);
        foreach (var (key, row) in perfect.CompleteRecordings)
        {
            check();
            string prefix = Path.Combine(directory, Store.Hash(player + key));
            if (!File.Exists(prefix + ".json") || File.Exists(prefix + ".clip")) continue;
            EditQueue.AtomicJson(prefix + ".clip", new Clip(key, row.File!));
        }
    }

    private static bool Finished(string receipt, PerfectReport report, string output)
    {
        if (report.Incomplete || report.Count <= 0) return false;
        var clip = Read<Clip>(Path.ChangeExtension(receipt, ".clip"));
        if (clip.Key != report.Key) return false;
        EditQueue.CheckDirectory(output);
        var film = new Library(output, "").Find(clip.File);
        if (film == null || film.Map != report.Map || film.Rounds.Length != report.Count ||
            !report.Matches(film.Rounds.Select(r => r.Kills))) return false;
        var video = Mp4.Video(Path.Combine(output, film.Name));
        return video.Frames == film.TotalFrames && Math.Abs(video.Duration * film.Fps - film.TotalFrames) <= .01;
    }

    public static void Run(string root, string player, string output, DateTimeOffset now, Action check)
    {
        check();
        var policy = DemoRetention.Read(root);
        if (policy.Months == 0) return;
        var status = Path.Combine(root, "pw-retention.json");
        var last = File.Exists(status) ? Read<CleanupStatus>(status) : null;
        if (last?.UpdatedAt.LocalDateTime.Date == now.LocalDateTime.Date && last.Policy == policy && last.Complete)
            return;

        var cutoff = now.LocalDateTime.Date.AddMonths(-policy.Months);
        string directory = Path.Combine(root, "pw-downloads"), files = Path.Combine(root, "perfect-import");
        string archive = Path.Combine(root, "pw-reports");
        int removed = 0, protectedCount = 0, eligible = 0;
        long removedBytes = 0, eligibleBytes = 0;
        bool complete = false;
        try
        {
            if (Directory.Exists(directory) && Directory.Exists(files) && Directory.Exists(archive))
            {
                foreach (var dir in new[] { directory, files, archive }) EditQueue.CheckDirectory(dir);
                foreach (string path in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
                {
                    check();
                    try
                    {
                        var item = Read<DownloadReceipt>(path);
                        string name = Path.GetFileName(path);
                        if (item.Version != 1 || item.Key == null || !Hash.IsMatch(item.Key) ||
                            item.Extension is not (".dem" or ".zip") || item.Size is < 16 or > 1073741824 ||
                            item.Sha256 == null || !Hash.IsMatch(item.Sha256) || item.Start.Year < 2012 ||
                            name != Store.Hash(player + item.Key) + ".json" ||
                            item.Start.LocalDateTime.Date >= cutoff) continue;
                        var report = Read<PerfectReport>(Path.Combine(archive, name));
                        if (report.Key != item.Key || report.Start != item.Start || report.Count <= 0) continue;
                        var file = new FileInfo(Path.Combine(files, item.Key + item.Extension));
                        if (!file.Exists) continue;
                        eligible++;
                        eligibleBytes += item.Size;
                        if (!Unchanged(file, item) || policy.KeepUnfinished && !Finished(path, report, output) ||
                            !Remove(file, item, root, policy, check))
                        {
                            protectedCount++;
                            continue;
                        }
                        removed++;
                        removedBytes += item.Size;
                        File.Delete(path);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
                        or InvalidDataException or System.ComponentModel.Win32Exception)
                    {
                        // An unverified or busy candidate stays in place.
                        protectedCount++;
                    }
                }
            }
            complete = true;
        }
        finally
        {
            if (complete || removed != 0)
                EditQueue.AtomicJson(status, new CleanupStatus(now, policy, removed, removedBytes,
                    protectedCount, eligible, eligibleBytes, complete));
        }
    }

    // Written only after the closed, validated file was atomically renamed.
    // This is an import readiness hint only. Cleanup still verifies file hashes.
    internal static bool Published(string root, string player, FileInfo file)
    {
        var key = Path.GetFileNameWithoutExtension(file.Name);
        if (!Hash.IsMatch(key) || file.Extension is not (".dem" or ".zip") ||
            !StringComparer.OrdinalIgnoreCase.Equals(file.DirectoryName, Path.Combine(root, "perfect-import"))) return false;
        try
        {
            string dir = Path.Combine(root, "pw-downloads");
            EditQueue.CheckDirectory(dir);
            var receipt = Read<DownloadReceipt>(Path.Combine(dir, Store.Hash(player + key) + ".json"));
            return receipt.Version == 1 && receipt.Key == key && receipt.Extension == file.Extension &&
                receipt.Size is >= 16 and <= 1073741824 && receipt.Sha256 != null &&
                Hash.IsMatch(receipt.Sha256) && Unchanged(file, receipt);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { return false; }
    }

    private static bool Unchanged(FileInfo file, DownloadReceipt item)
    {
        file.Refresh();
        return file.Exists && (file.Attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint |
            FileAttributes.Directory | FileAttributes.System | FileAttributes.Hidden)) == 0 &&
            file.Length == item.Size && file.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks == item.Modified;
    }

    private static bool Remove(FileInfo file, DownloadReceipt item, string root, RetentionPolicy policy, Action check)
    {
        // Open one exclusive handle for verification and deletion, without following a final symlink.
        EditQueue.CheckDirectory(file.DirectoryName!);
        using var input = OperatingSystem.IsWindows() ? OpenExclusive(file.FullName) : file.Open(FileMode.Open, FileAccess.Read, FileShare.None);
        if (!Unchanged(file, item) || input.Length != item.Size) return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[256 * 1024];
        long next = 0;
        int n;
        while ((n = input.Read(buffer)) != 0)
        {
            if (input.Position >= next)
            {
                check();
                next = input.Position + 8 * 1024 * 1024;
            }
            hash.AppendData(buffer, 0, n);
        }
        if (Convert.ToHexString(hash.GetHashAndReset()) != item.Sha256 || !Unchanged(file, item)) return false;
        check();
        if (DemoRetention.Read(root) != policy) throw new OperationCanceledException();
        if (OperatingSystem.IsWindows())
        {
            int delete = 1;
            if (!SetFileInformationByHandle(input.SafeFileHandle, 4, ref delete, 4))
                throw new System.ComponentModel.Win32Exception();
        }
        else File.Delete(file.FullName); // Portable test harness. The worker itself is Windows-only.
        return true;
    }

    private static FileStream OpenExclusive(string path)
    {
        const uint readDelete = 0x80010000, openExisting = 3, openReparseSequential = 0x08200000;
        var handle = CreateFileW(path, readDelete, 0, 0, openExisting, openReparseSequential, 0);
        if (handle.IsInvalid) { handle.Dispose(); throw new IOException(); }
        try { return new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int value, uint size);
}
