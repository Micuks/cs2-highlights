using System.Diagnostics;

namespace CsHighlights.History;

internal static class HistoryLease
{
    // Keep the zero-byte file. Closing the handle, even after a crash, releases
    // the lease without a delete/recreate race with the next scheduled scan.
    public static FileStream Acquire(string root, Action? check = null)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(Path.Combine(root, "worker.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1);
            }
            catch (IOException e) when ((e.HResult & 65535) is 32 or 33)
            {
                if (check == null || clock.Elapsed >= TimeSpan.FromMinutes(5))
                    throw new OperationCanceledException("History is busy.");
                check();
                Thread.Sleep(300);
            }
        }
    }
}
