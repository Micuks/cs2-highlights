using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Image = System.Windows.Controls.Image;

namespace CsHighlights.Player;

internal sealed class Thumbnails : IDisposable
{
    private const int Width = 256, Height = 144, Stride = Width * 3;
    private CancellationTokenSource? current;
    private Task worker = Task.CompletedTask;
    private Image[] images = [];

    // All selection changes and WPF image assignments run on the UI thread.
    public void Load(Movie movie, IReadOnlyList<Image> targets)
    {
        Clear();
        images = targets.Take(Math.Max(1, movie.Rounds.Length)).ToArray();
        if (images.Length == 0) return;
        current = new CancellationTokenSource();
        worker = PopulateAsync(worker, movie, images, current);
    }

    public void Clear()
    {
        current?.Cancel();
        current = null;
        foreach (var image in images) image.Source = null;
        images = [];
    }

    public void Dispose() => Clear();

    private async Task PopulateAsync(Task previous, Movie movie, Image[] targets, CancellationTokenSource selection)
    {
        try
        {
            // Wait for the previous pipe to close even on rapid selection changes.
            await previous;
            var token = selection.Token;
            token.ThrowIfCancellationRequested();
            var uri = new Uri(movie.Url);
            if (!uri.IsFile || uri.IsUnc) throw new InvalidDataException("Expected a local recording.");
            var pixels = new byte[Stride * Height];
            for (int i = 0; i < targets.Length; i++)
            {
                int frame = (int)(movie.TotalFrames * .36);
                if (movie.Rounds.Length > 0)
                {
                    var chapter = movie.Rounds[i];
                    frame = chapter.KillFrames.Length > 0 ? chapter.KillFrames[0]
                        : chapter.StartFrame + (int)(chapter.Frames * .36);
                }
                double seconds = frame / (double)movie.Fps;
                await Task.Run(() => ReadFrameAsync(uri.LocalPath, seconds, pixels, token), token);
                token.ThrowIfCancellationRequested();
                var bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgr24, null, pixels, Stride);
                bitmap.Freeze();
                targets[i].Source = bitmap;
            }
            Program.Log($"Thumbnails ready: {targets.Length}");
        }
        catch (Exception) when (selection.IsCancellationRequested) { }
        catch (Exception ex) { Program.Log("Thumbnail unavailable: " + ex.Message); }
        finally
        {
            if (current == selection) current = null;
            selection.Dispose();
        }
    }

    private static async Task ReadFrameAsync(string path, double seconds, byte[] pixels, CancellationToken token)
    {
        var info = new ProcessStartInfo(Path.Combine(Program.Home, "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Input-side seek decodes from the nearest IDR. Raw BGR avoids encoding a temporary image.
        string[] args = ["-nostdin", "-v", "error", "-threads", "1", "-filter_threads", "1",
            "-ss", seconds.ToString("F6", CultureInfo.InvariantCulture), "-protocol_whitelist", "file",
            "-f", "mov", "-i", path, "-map", "0:v:0", "-an", "-sn", "-dn", "-frames:v", "1",
            "-vf", $"scale={Width}:{Height}:flags=fast_bilinear", "-threads", "1", "-pix_fmt", "bgr24",
            "-f", "rawvideo", "pipe:1"];
        foreach (var arg in args) info.ArgumentList.Add(arg);

        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("Cannot start FFmpeg.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var stop = limit.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception ex) { Program.Log("Thumbnail stop: " + ex.Message); }
        });
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        var errors = process.StandardError.ReadToEndAsync();
        // Cancellation kills only this child; let EOF and process exit complete before the next selection.
        int read = await process.StandardOutput.BaseStream.ReadAtLeastAsync(pixels, pixels.Length, throwOnEndOfStream: false);
        await process.WaitForExitAsync();
        string error = await errors;
        token.ThrowIfCancellationRequested();
        if (limit.IsCancellationRequested) throw new TimeoutException("Thumbnail seek timed out.");
        if (read != pixels.Length || process.ExitCode != 0)
            throw new IOException(string.IsNullOrWhiteSpace(error) ? "No frame at the requested time." : error.Trim());
    }
}
