using System.Runtime.InteropServices;

namespace CsHighlights.History;

// Percentages, not fractions. Let short desktop bursts and our own low-priority
// two-thread encode fit between the admission and cancellation thresholds.
internal sealed class LoadPolicy
{
    private bool started, busy;

    public bool Allow(double cpu, double gpu)
    {
        if (cpu is not (>= 0 and <= 100) || gpu is not (>= 0 and <= 100)) return false;
        if (!started) return started = cpu < 35 && gpu < 30;
        bool high = cpu >= 60 || gpu >= 50;
        bool stop = cpu >= 85 || gpu >= 85 || (high && busy);
        busy = high;
        return !stop;
    }
}

internal sealed class SystemLoad : IDisposable
{
    private nint query, engines;
    private long idle, total;

    public void Begin()
    {
        // PDH rate counters need two collections on the same query. Do not
        // spawn WMI or a vendor CLI, or leave a sampler running between jobs.
        if (PdhOpenQueryW(0, 0, out query) != 0 ||
            PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", 0, out engines) != 0 ||
            PdhCollectQueryData(query) != 0)
            throw new InvalidOperationException("GPU counters unavailable");
        (idle, total) = Times();
    }

    private static (long, long) Times()
    {
        if (!GetSystemTimes(out long rest, out long kernel, out long user))
            throw new InvalidOperationException("CPU counters unavailable");
        return (rest, checked(kernel + user)); // kernel includes idle time
    }

    internal static double CpuPercent(long rest, long elapsed)
    {
        if (elapsed <= 0 || rest < 0 || rest > elapsed) throw new InvalidDataException();
        return 100d * (elapsed - rest) / elapsed;
    }

    public (double Cpu, double Gpu) Sample(int exceptPid = 0)
    {
        if (PdhCollectQueryData(query) != 0) throw new InvalidOperationException("GPU collection failed");
        var (nowIdle, nowTotal) = Times();
        var cpu = CpuPercent(nowIdle - idle, nowTotal - total);
        (idle, total) = (nowIdle, nowTotal);
        var engines = Values();
        if (exceptPid != 0)
        {
            string owner = $"pid_{exceptPid}_";
            engines = engines.Where(e => !e.Item1.StartsWith(owner, StringComparison.OrdinalIgnoreCase));
        }
        return (cpu, GpuPercent(engines));
    }

    internal static double GpuPercent(IEnumerable<(string Name, double Value)> instances)
    {
        // Instances are per process. Sum clients on the SAME device/engine
        // and take the busiest 3D/compute engine across integrated and discrete GPUs.
        var totals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in instances)
        {
            int start = name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            int type = name.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
            if (start < 0 || type <= start || !double.IsFinite(value) || value < 0) continue;
            var kind = name.AsSpan(type + "_engtype_".Length);
            if (!kind.Contains("3D", StringComparison.OrdinalIgnoreCase) &&
                !kind.Contains("Compute", StringComparison.OrdinalIgnoreCase)) continue;
            string id = name[start..type];
            totals[id] = totals.GetValueOrDefault(id) + value;
        }
        if (totals.Count == 0) throw new InvalidOperationException("No GPU engine data");
        return Math.Min(100, totals.Values.Max());
    }

    private IEnumerable<(string, double)> Values()
    {
        const uint moreData = 0x800007D2, asDouble = 0x200;
        const uint limit = 16 * 1024 * 1024;
        int stride = Marshal.SizeOf<CounterItem>();
        // GPU engine instances can change between the size and data calls.
        // On PDH_MORE_DATA the returned size can be unreliable. Requery it.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint bytes = 0;
            if (PdhGetFormattedCounterArrayW(engines, asDouble, ref bytes, out _, 0) != moreData ||
                bytes is 0 or > limit) throw new InvalidDataException();
            uint capacity = Math.Min(limit, bytes + 65536);
            nint buffer = Marshal.AllocHGlobal((int)capacity);
            try
            {
                bytes = capacity;
                uint status = PdhGetFormattedCounterArrayW(engines, asDouble, ref bytes, out uint count, buffer);
                if (status == moreData) continue;
                if (status != 0 || bytes > capacity || count > capacity / stride)
                    throw new InvalidDataException($"GPU sample {status:X8}");
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<CounterItem>(buffer + i * stride);
                    if (item.Status is 0 or 1 && Marshal.PtrToStringUni(item.Name) is string name)
                        yield return (name, item.Value);
                }
                yield break;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new InvalidDataException("GPU engine list changed during sample");
    }

    public void Dispose()
    {
        if (query != 0) PdhCloseQuery(query);
        query = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem { public nint Name; public uint Status; public double Value; }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("pdh.dll", ExactSpelling = true)] private static extern uint PdhOpenQueryW(nint source, nuint data, out nint query);
    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nuint data, out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bytes, out uint count, nint items);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint query);
}
