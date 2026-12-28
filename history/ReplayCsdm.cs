using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace CsHighlights.History;

// Only used on the dedicated, paired renderer. A hidden CLI does not
// hide the game, and CSDM's game launcher can close pre-existing CS processes.
internal static class ReplayCsdm
{
    internal static byte[] Configuration(string demo, string output, string player, ReplayMatch match)
    {
        if (player.Length != 17 || !player.All(char.IsAsciiDigit) ||
            !Path.IsPathFullyQualified(demo) || !demo.EndsWith(".dem", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(output)) throw new InvalidDataException();

        var segments = match.Rounds.SelectMany(r => r.Sequences).ToArray();
        int last = 0, number = 0;
        foreach (var s in segments)
        {
            if (s.Number <= number || s.StartTick <= last || s.EndTick <= s.StartTick)
                throw new InvalidDataException();
            last = s.EndTick;
            number = s.Number;
        }
        if (number == 0) throw new InvalidDataException();

        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            demoPath = demo, outputFolderPath = output, recordingSystem = "CS",
            recordingOutput = "video", encoderSoftware = "FFmpeg",
            width = 1920, height = 1080, framerate = 60, trueView = false,
            closeGameAfterRecording = true, keepRawFilesOnGameError = false, concatenateSequences = false,
            ffmpegSettings = new
            {
                audioBitrate = 192, constantRateFactor = 18, customLocationEnabled = false,
                customExecutableLocation = "", videoContainer = "mp4", videoCodec = "libx264",
                audioCodec = "aac", inputParameters = "",
                // CSDM replaces its default pix_fmt and CRF when a custom string is supplied.
                outputParameters = "-pix_fmt yuv420p -crf 18 -bf 0 -preset veryfast -threads:v 2"
            },
            sequences = segments.Select(s => new
            {
                number = s.Number, startTick = s.StartTick, endTick = s.EndTick,
                showXRay = false, showAssists = true, showOnlyDeathNotices = false,
                deathNoticesDuration = 5, recordAudio = true, playerVoicesEnabled = true,
                playersOptions = Array.Empty<object>(), cameras = Array.Empty<object>(),
                playerCameras = new[] { new { tick = s.StartTick, playerSteamId = player, playerName = "POV" } }
            })
        });
    }

    internal static void RefuseRecorder(string local)
    {
        if (!Path.IsPathFullyQualified(local)) throw new InvalidDataException();
        var home = Path.Combine(local, "CS2Highlights");
        foreach (string marker in new[] { "route.txt", Path.Combine("history", "options.json") })
        {
            try { File.GetAttributes(Path.Combine(home, marker)); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            throw new InvalidOperationException("Recorder host cannot render replays.");
        }
    }

    private static void RequireDedicatedSession()
    {
        foreach (var name in new[] { "CsHighlights", "cs2", "csgo", "ffmpeg", "hlae", "VirtualDub" })
        {
            var running = Process.GetProcessesByName(name);
            foreach (var p in running) p.Dispose();
            if (running.Length > 0) throw new InvalidOperationException("Renderer busy.");
        }
    }

    internal static ProcessStartInfo Command(string folder, string[] args)
    {
        string cli = Path.Combine(folder, "csdm.exe");
        bool native = File.Exists(cli);
        if (!native) cli = Path.Combine(folder, "cs-demo-manager.exe");
        if (!Path.IsPathFullyQualified(folder) || !File.Exists(cli) ||
            (!native && !File.Exists(Path.Combine(folder, "resources", "app.asar"))))
            throw new FileNotFoundException("Missing CSDM CLI.");
        var info = new ProcessStartInfo(cli)
        {
            CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = false,
            WorkingDirectory = folder, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (!native)
        {
            // Equivalent to the installed csdm.cmd, without a command shell.
            info.Environment["ELECTRON_RUN_AS_NODE"] = "1";
            info.ArgumentList.Add(Path.Combine(folder, "resources", "app.asar", "cli.js"));
        }
        info.Environment["GOMAXPROCS"] = "1";
        info.Environment["GOMEMLIMIT"] = "512MiB";
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    private static async Task<bool> Drain(Stream stream, bool inspect)
    {
        if (!inspect)
        {
            await stream.CopyToAsync(Stream.Null).ConfigureAwait(false);
            return false;
        }
        byte[] help = new byte[65536];
        int used = 0;
        while (used < help.Length)
        {
            int n = await stream.ReadAsync(help.AsMemory(used)).ConfigureAwait(false);
            if (n == 0) break;
            used += n;
        }
        if (used == help.Length) await stream.CopyToAsync(Stream.Null).ConfigureAwait(false);
        return help.AsSpan(0, used).IndexOf("--config-file"u8) >= 0;
    }

    internal static void Run(ProcessStartInfo info, Action check, TimeSpan timeout, bool help = false)
    {
        check();
        var clock = Stopwatch.StartNew();
        using var cli = Process.Start(info) ?? throw new InvalidOperationException("CSDM failed to start.");
        try
        {
            cli.StandardInput.Close();
            var stdout = Drain(cli.StandardOutput.BaseStream, help);
            var stderr = Drain(cli.StandardError.BaseStream, help);
            while (!cli.WaitForExit(500))
            {
                check();
                if (clock.Elapsed > timeout) throw new TimeoutException("CSDM timed out.");
            }
            check();
            if (cli.ExitCode != 0) throw new InvalidDataException($"CSDM exited with code {cli.ExitCode}.");
            if (help && (!Task.WaitAll([stdout, stderr], 1000) || !(stdout.Result || stderr.Result)))
                throw new NotSupportedException("CSDM video --config-file is required.");
        }
        finally
        {
            try { if (!cli.HasExited) cli.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
    }

    internal static void Render(string demo, string output, string player, ReplayMatch match, Action check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
            throw new PlatformNotSupportedException("A dedicated Windows graphics session is required.");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        RefuseRecorder(local);
        check();
        RequireDedicatedSession();
        var config = Configuration(demo, output, player, match);
        if (new Uri(demo).IsUnc || new Uri(output).IsUnc ||
            new DriveInfo(Path.GetPathRoot(demo)!).DriveType != DriveType.Fixed ||
            new DriveInfo(Path.GetPathRoot(output)!).DriveType != DriveType.Fixed || !File.Exists(demo) ||
            Directory.EnumerateFileSystemEntries(output).Any()) throw new InvalidDataException();
        EditQueue.CheckDirectory(output);
        EditQueue.CheckDirectory(Path.GetDirectoryName(demo)!);
        if (File.GetAttributes(demo).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();

        var folder = Path.Combine(local, "Programs", "cs-demo-manager");
        if (!Directory.Exists(folder)) folder = Path.Combine(local, "Programs", "CS Demo Manager");
        EditQueue.CheckDirectory(folder);
        // This particular CSDM 3.17.1 analyzer requested tens of GiB on the
        // current demo format. Never feed it a replay, even on the guest.
        string analyzer = Path.Combine(folder, "resources", "static", "csda.exe");
        if (File.Exists(analyzer))
        {
            using var file = File.OpenRead(analyzer);
            if (Convert.ToHexString(SHA256.HashData(file)) ==
                "2A690A92E330A419FC39F0B6B8EC7F1881DC9B79627D3A06691C51328AC1645A")
                throw new NotSupportedException("Update the renderer's CS Demo Manager.");
        }
        Record(demo, config, args => Command(folder, args), check);
    }

    internal static void Record(string demo, byte[] config, Func<string[], ProcessStartInfo> command, Action check)
    {
        RequireDedicatedSession();
        Run(command(["video", "--help"]), check, TimeSpan.FromSeconds(30), help: true);
        Run(command(["analyze", demo, "--force"]), check, TimeSpan.FromMinutes(5));
        check();
        RefuseRecorder(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        RequireDedicatedSession();
        // Keep account information off command lines, console logs and returned files.
        var path = Path.Combine(Path.GetDirectoryName(demo)!, Guid.NewGuid().ToString("N") + ".json");
        var temp = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (temp) temp.Write(config);
            Run(command(["video", "--config-file", path]), check, TimeSpan.FromMinutes(30));
        }
        finally { File.Delete(path); }
    }
}
