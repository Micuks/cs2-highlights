using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace CsHighlights.History;

internal sealed class Idle(string home) : IDisposable
{
    private readonly SystemLoad meter = new();
    private readonly LoadPolicy policy = new();
    private long sampled;
    private string? lastReason;
    private bool stopped;
    internal bool Busy => lastReason == "busy";

    public void Dispose() => meter.Dispose();

    // Only the first admission and any subsequent interruption are recorded.
    // Never store process names, game IDs or keyboard/mouse activity.
    private bool Report(string reason, double? cpu = null, double? gpu = null)
    {
        stopped = reason != "ready";
        if (lastReason != reason)
        {
            lastReason = reason;
            try
            {
                Store.Save(Path.Combine(home, "history", "idle.json"), new
                {
                    checkedAt = DateTimeOffset.Now, reason, cpu, gpu
                });
            }
            catch (Exception) { /* Status display is optional. */ }
        }
        return !stopped;
    }

    private string? Blocked()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return "session";
        using var current = Process.GetCurrentProcess();
        if (current.SessionId <= 0 || WTSGetActiveConsoleSessionId() != (uint)current.SessionId) return "session";
        if (!GetSystemPowerStatus(out var power) || power.AcLineStatus != 1) return "power";
        if (!File.Exists(Path.Combine(home, "route.txt")) || !FlagAbsent("recording.disabled") || !FlagAbsent("history.disabled"))
            return "paused";

        // CS2 gets an unconditional veto, including minimized and non-Steam sessions.
        var games = Process.GetProcessesByName("cs2");
        foreach (var game in games) game.Dispose();
        if (games.Length != 0) return "game";
        // Also protect Steam apps and exclusive Direct3D games. Ordinary desktop
        // input, media playback and borderless windows alone are not blockers.
        if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "RunningAppID", null) is int id && id != 0)
            return "game";
        if (SHQueryUserNotificationState(out int state) == 0 && state == 3) return "game";
        return null;
    }

    public bool Available()
    {
        if (stopped || !OperatingSystem.IsWindows()) return false;
        try
        {
            if (Blocked() is string reason) return Report(reason);
            if (lastReason == null)
            {
                meter.Begin();
                Thread.Sleep(2000);
                if (Blocked() is string after) return Report(after);
            }
            else if (Environment.TickCount64 - sampled < 1000) return true;

            var (cpu, gpu) = meter.Sample();
            sampled = Environment.TickCount64;
            return Report(policy.Allow(cpu, gpu) ? "ready" : "busy", cpu, gpu);
        }
        catch (Exception) { return Report("unavailable"); }
    }

    private bool FlagAbsent(string name)
    {
        // File.Exists also returns false on access errors, which must inhibit work.
        try { File.GetAttributes(Path.Combine(home, name)); return false; }
        catch (FileNotFoundException) { return true; }
    }

    public void Check()
    {
        if (!Available()) throw new OperationCanceledException("Desktop is not idle.");
    }

    public void Run(string exe, IEnumerable<string> args, string workingDirectory, TimeSpan timeout,
        byte[]? input = null, Action? guard = null, bool parser = false) =>
        RunChild(Check, exe, args, workingDirectory, timeout, input, guard, parser);

    internal static void RunChild(Action check, string exe, IEnumerable<string> args, string workingDirectory,
        TimeSpan timeout, byte[]? input = null, Action? guard = null, bool parser = false)
    {
        check();
        if (timeout <= TimeSpan.Zero) throw new TimeoutException();
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDirectory, UseShellExecute = false,
            CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment["GOMAXPROCS"] = "1";
        if (parser) info.Environment["GOMEMLIMIT"] = "512MiB";
        foreach (string arg in args) info.ArgumentList.Add(arg);

        // A private, non-inheritable job keeps this worker at idle priority and
        // closes its lifetime over the child even if the parent is terminated.
        using var job = CreateJobObjectW(0, null);
        if (job.IsInvalid) throw new Win32Exception();
        const uint killOnClose = 0x2000, limitPriority = 0x20;
        const int extendedLimitInformation = 9;
        var limits = new JobLimits
        {
            Flags = killOnClose | limitPriority, Priority = (uint)ProcessPriorityClass.Idle
        };
        if (parser)
        {
            limits.Flags |= LimitJobMemory;
            limits.JobMemory = ParserBudget;
        }
        if (!SetInformationJobObject(job, extendedLimitInformation, ref limits, (uint)Marshal.SizeOf<JobLimits>()))
            throw new Win32Exception();

        check();
        var clock = Stopwatch.StartNew();
        using var child = Process.Start(info) ?? throw new InvalidDataException("Worker failed to start.");
        try
        {
            if (!AssignProcessToJobObject(job, child.SafeHandle))
            {
                var error = new Win32Exception();
                if (!child.HasExited) throw error;
            }
            guard?.Invoke();
            if (input != null) child.StandardInput.BaseStream.Write(input);
            child.StandardInput.Close();
            var stdout = child.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var stderr = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
            while (!child.HasExited)
            {
                check();
                guard?.Invoke();
                double remaining = (timeout - clock.Elapsed).TotalMilliseconds;
                if (remaining <= 0) throw new TimeoutException("History worker timed out.");
                child.WaitForExit((int)Math.Ceiling(Math.Min(350, remaining)));
            }
            if (child.ExitCode != 0) throw new InvalidDataException($"Worker exited with code {child.ExitCode}.");
            Task.WhenAll(stdout, stderr).GetAwaiter().GetResult();
            check();
        }
        finally
        {
            try { if (!child.HasExited) child.Kill(); }
            catch (InvalidOperationException) { } // Exited between the check and termination.
            child.WaitForExit();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte AcLineStatus, BatteryFlag, Percent, SystemStatus;
        public uint LifeTime, FullLifeTime;
    }

    private const uint LimitJobMemory = 0x200;
    internal const nuint ParserBudget = 1024 * 1024 * 1024;

    // A null job handle selects the calling process's immediate job.
    internal static bool InParserJob() =>
        QueryInformationJobObject(0, 9, out var limits, (uint)Marshal.SizeOf<JobLimits>(), 0)
        && (limits.Flags & LimitJobMemory) != 0 && limits.JobMemory is > 0 and <= ParserBudget;

    [DllImport("kernel32.dll")]
    private static extern bool QueryInformationJobObject(nint job, int kind, out JobLimits limits, uint size, nint returned);

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, including pointer-sized fields.
    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref JobLimits info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
