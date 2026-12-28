using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CsHighlights.Player;

internal sealed record Chapter(int Round, int Kills, [property: JsonRequired] int StartFrame, int Frames, int[] KillFrames);
internal sealed record Movie(string Name, string Url, string Map, string Date, long Size, int Fps,
    int TotalFrames, Chapter[] Rounds)
{
    internal DateTime WrittenUtc { get; init; }
}

internal sealed class Library
{
    private readonly string root;
    private readonly string ffmpeg;
    private const int Fps = 60;
    private static readonly Regex Naming = new(
        @"\A(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}-[0-9]{2}-[0-9]{2}-[0-9]{3})_" +
        @"(?<map>[a-zA-Z0-9_-]{1,56})_(?<best>[1-9][0-9]?)K_(?<count>[1-9][0-9]{0,3})R\.mp4\z");
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private sealed record Index(int Version, string Map, int Fps, int TotalFrames, Chapter[] Rounds);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 6
    };

    public Library(string root, string ffmpeg)
    {
        this.root = Path.GetFullPath(root);
        this.ffmpeg = ffmpeg;
    }

    private static Match? ParseName(string name, out DateTime date)
    {
        date = default;
        if (string.IsNullOrEmpty(name) || name.Length > 100) return null;
        Match match = Naming.Match(name);
        return match.Success &&
            DateTime.TryParseExact(match.Groups["date"].Value, "yyyy-MM-dd HH-mm-ss-fff",
                Invariant, DateTimeStyles.None, out date) &&
            int.Parse(match.Groups["best"].Value, Invariant) is >= 3 and <= 32 &&
            int.Parse(match.Groups["count"].Value, Invariant) <= 1000 ? match : null;
    }

    private static bool Regular(FileInfo file) => file.Exists &&
        (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.Length > 0;

    public string FileFor(string name)
    {
        // The fixed recording pattern excludes all path separators, drives and NTFS streams.
        if (ParseName(name, out _) == null) throw new ArgumentException("集锦文件名无效。", nameof(name));
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("目录不能是链接。");
        var file = new FileInfo(Path.Combine(root, name));
        if (!Regular(file)) throw new FileNotFoundException("找不到本地集锦。", name);
        return file.FullName;
    }

    private static Movie? Describe(FileInfo file)
    {
        var match = ParseName(file.Name, out var date);
        if (match == null || !Regular(file)) return null;
        var index = ReadIndex(file.FullName, match);
        return new Movie(file.Name, new Uri(file.FullName).AbsoluteUri, index?.Map ?? match.Groups["map"].Value,
            date.ToString("yyyy-MM-dd HH:mm", Invariant), file.Length, Fps, index?.TotalFrames ?? 0, index?.Rounds ?? [])
            { WrittenUtc = file.LastWriteTimeUtc };
    }

    public Movie? Find(string name)
    {
        if (ParseName(name, out _) == null || !Directory.Exists(root) ||
            File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) return null;
        return Describe(new FileInfo(Path.Combine(root, name)));
    }

    public Movie[] List()
    {
        var movies = new List<Movie>();
        if (!Directory.Exists(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) return [];
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.mp4", SearchOption.TopDirectoryOnly))
            if (Describe(file) is { } movie) movies.Add(movie);
        return movies.OrderByDescending(movie => movie.Name, StringComparer.Ordinal).ToArray();
    }

    private static Index? ReadIndex(string video, Match match)
    {
        try
        {
            var file = new FileInfo(Path.ChangeExtension(video, ".json"));
            if (!Regular(file) || file.Length > 1024 * 1024) return null;
            using var stream = file.OpenRead();
            var index = JsonSerializer.Deserialize<Index>(stream, Json);
            if (index is not { Version: 1, Fps: Fps, TotalFrames: > 0, Rounds.Length: > 0, Map.Length: > 0 and <= 256 }
                || index.Rounds.Length != int.Parse(match.Groups["count"].Value, Invariant)) return null;

            // Match the recorder's normalization while retaining the original workshop map ID.
            if (!Regex.IsMatch(index.Map, @"\A[a-zA-Z0-9_/-]+\z")
                || index.Map.Replace('/', '_')[..Math.Min(56, index.Map.Length)] != match.Groups["map"].Value)
                return null;
            int next = 0, previous = 0, best = 0;
            foreach (var c in index.Rounds)
            {
                if (c is null || c.Round <= previous || c.Round > 1000 || c.Kills is < 3 or > 32
                    || c.StartFrame != next || c.Frames is < 1 or > 180 * Fps
                    || c.KillFrames is null || c.KillFrames.Length > c.Kills) return null;
                // Multiple kills can share one snapshot. Expired source frames have no marker.
                int last = next;
                next += c.Frames;
                foreach (int frame in c.KillFrames)
                {
                    if (frame < last || frame >= next) return null;
                    last = frame;
                }
                previous = c.Round;
                best = Math.Max(best, c.Kills);
            }
            return next == index.TotalFrames && best == int.Parse(match.Groups["best"].Value, Invariant) ? index : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null; // An absent, incomplete or corrupt index must not hide the full movie.
        }
    }

    public async Task<string> ExportAsync(string name, int round)
    {
        string source = FileFor(name);
        Chapter chapter = ReadIndex(source, Naming.Match(name))?.Rounds.FirstOrDefault(c => c.Round == round)
            ?? throw new InvalidDataException("这段集锦没有对应的回合索引。");
        var directory = Directory.CreateDirectory(Path.Combine(root, "片段"));
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("片段文件夹不能是链接。");
        string dest = Path.Combine(directory.FullName,
            $"{Path.GetFileNameWithoutExtension(name)}_R{round}_{chapter.Kills}K.mp4");
        if (!File.Exists(dest))
        {
            string temp = Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                await CopyAsync(source, chapter, temp).ConfigureAwait(false);
                File.Move(temp, dest);
                return dest;
            }
            catch (IOException) when (File.Exists(dest)) { } // Concurrent export. Check the winner below.
            finally { File.Delete(temp); }
        }
        if (!Regular(new FileInfo(dest))) throw new IOException("已有同名文件，无法复用。");
        await CopyAsync(dest, chapter, null).ConfigureAwait(false);
        return dest;
    }

    // Every chapter starts on an IDR. Stream copy preserves the encoded video and game audio.
    // An existing clip goes to the null muxer to validate it without changing the file.
    private async Task CopyAsync(string input, Chapter chapter, string? output)
    {
        static string Time(int frames) => (frames / (double)Fps).ToString("F6", Invariant);
        var info = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        void Add(params string[] args) { foreach (string arg in args) info.ArgumentList.Add(arg); }
        Add("-nostdin", "-n", "-hide_banner", "-v", "error", "-progress", "pipe:1", "-nostats", "-xerror");
        if (output != null) Add("-ss", Time(chapter.StartFrame));
        Add("-protocol_whitelist", "file", "-f", "mov", "-i", input, "-map", "0:v:0", "-map", "0:a:0", "-c", "copy");
        if (output != null) Add("-t", Time(chapter.Frames), "-movflags", "+faststart", output);
        else Add("-f", "null", "-");

        using var process = Process.Start(info) ?? throw new IOException("无法启动 FFmpeg。");
        var progress = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw new TimeoutException("导出回合超时。");
        }

        string[] lines = (await progress.ConfigureAwait(false)).Split('\n');
        long Value(string key) => long.TryParse(lines.LastOrDefault(l => l.StartsWith(key, StringComparison.Ordinal))?[key.Length..],
            NumberStyles.Integer, Invariant, out long value) ? value : -1;
        if (process.ExitCode != 0 || !string.IsNullOrWhiteSpace(await errors.ConfigureAwait(false))
            || Value("frame=") != chapter.Frames || Value("out_time_us=") < 0
            || Math.Abs(Value("out_time_us=") / 1e6 - chapter.Frames / (double)Fps) > 0.06)
            throw new InvalidDataException("回合视频导出失败或时长与索引不符，原文件已保留。");
    }
}
