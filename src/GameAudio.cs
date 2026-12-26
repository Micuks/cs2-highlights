using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace CsHighlights;

/// <summary>
/// WASAPI render loopback for one process tree. There is no default-device fallback.
/// Timestamps are absolute Stopwatch seconds. Copy the PCM before returning.
/// </summary>
public sealed partial class GameAudio : IDisposable
{
    private const int Rate = 48000, BytesPerFrame = 4;
    private readonly Thread _worker;
    private volatile bool _stopping;

    public GameAudio(int pid, Action<double, ReadOnlyMemory<byte>> onSamples, Action<string> log)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        ArgumentNullException.ThrowIfNull(onSamples);
        ArgumentNullException.ThrowIfNull(log);
        _worker = new Thread(() =>
        {
            try
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
                    throw new PlatformNotSupportedException("WASAPI process loopback requires Windows build 20348+");
                Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0)); // MTA
                try { Capture(pid, onSamples, log); }
                finally { CoUninitialize(); }
            }
            catch (Exception ex)
            {
                if (!_stopping) log($"Game audio unavailable (0x{ex.HResult:X8}): {ex.Message}");
            }
        }) { IsBackground = true, Name = "CS2 process loopback" };
        _worker.Start();
    }

    public void Dispose()
    {
        _stopping = true;
        if (Thread.CurrentThread != _worker) _worker.Join(2000);
    }

    // The activation parameters stay on the worker stack through completion.
    // See Microsoft's Windows-classic-samples/Samples/ApplicationLoopback.
    private unsafe void Capture(int pid, Action<double, ReadOnlyMemory<byte>> onSamples, Action<string> log)
    {
        var parameters = new ActivationParams
        {
            ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            TargetProcessId = (uint)pid,
            ProcessLoopbackMode = 0 // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
        };
        var blob = new PropVariant { Type = 65, Length = sizeof(ActivationParams), Data = (nint)(&parameters) };
        var handler = new ActivationHandler();
        Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(
            @"VAD\Process_Loopback", typeof(IAudioClient).GUID, in blob, handler, out var operation));
        try
        {
            if (!handler.Ready.Task.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("WASAPI process loopback activation timed out");
            if (_stopping) return;
            operation.GetActivateResult(out int result, out var client);
            Marshal.ThrowExceptionForHR(result);
            try { Stream(client, onSamples, log); }
            finally { Release(client); }
        }
        finally { Release(operation); }
    }

    private void Stream(IAudioClient client, Action<double, ReadOnlyMemory<byte>> onSamples, Action<string> log)
    {
        const uint Loopback = 0x20000, EventCallback = 0x40000, AutoConvertPcm = 0x80000000;
        var pcm = new WaveFormat
        {
            FormatTag = 1, Channels = 2, SamplesPerSecond = Rate, AverageBytesPerSecond = Rate * BytesPerFrame,
            BlockAlign = BytesPerFrame, BitsPerSample = 16
        };
        client.Initialize(0, Loopback | EventCallback | AutoConvertPcm, 0, 0, in pcm, 0);
        client.GetBufferSize(out uint maxFrames);
        byte[] buffer = new byte[checked((int)maxFrames * BytesPerFrame)];
        using var ready = new AutoResetEvent(false);
        client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
        client.GetService(typeof(IAudioCaptureClient).GUID, out var capture);
        try
        {
            client.Start();
            try
            {
                log("WASAPI process loopback ready (48 kHz stereo s16le)");
                double next = 0, measureFrom = Clock.Now;
                long samples = 0;
                bool signal = false, measured = false;
                while (!_stopping)
                {
                    if (!ready.WaitOne(100)) continue;
                    // Process loopback may return the last packet again if GetBuffer
                    // is polled without checking the packet size. Drain bounded bursts.
                    for (int i = 0; i < 8 && !_stopping; i++)
                    {
                        capture.GetNextPacketSize(out uint available);
                        if (available == 0) break;
                        int hr = capture.GetBuffer(out var data, out uint frames, out uint flags, out _, out ulong qpc);
                        Marshal.ThrowExceptionForHR(hr);
                        if (hr != 0 || frames == 0) break; // AUDCLNT_S_BUFFER_EMPTY
                        int length;
                        try
                        {
                            length = checked((int)frames * BytesPerFrame);
                            if ((flags & 2) != 0) buffer.AsSpan(0, length).Clear(); // SILENT
                            else Marshal.Copy(data, buffer, 0, length);
                        }
                        finally { capture.ReleaseBuffer(frames); }

                        double time = PacketTime(qpc, flags, frames, next);
                        next = time + frames / (double)Rate;
                        if (!measured)
                        {
                            samples += frames;
                            signal |= buffer.AsSpan(0, length).ContainsAnyExcept((byte)0);
                            if (Clock.Now - measureFrom >= 10)
                            {
                                log($"Audio check: {samples} frames in {Clock.Now - measureFrom:F2}s, signal={signal}");
                                measured = true;
                            }
                        }
                        onSamples(time, buffer.AsMemory(0, length));
                    }
                }
            }
            finally { client.Stop(); }
        }
        finally { Release(capture); }
    }

    // Every returned interface was marshalled as a unique wrapper, owned by this worker.
    private static void Release(object wrapper)
    {
        // .NET 8's ComObject.FinalRelease does not suppress the second Release in its finalizer.
        GC.SuppressFinalize(wrapper);
        ((ComObject)wrapper).FinalRelease();
    }

    private static double PacketTime(ulong qpc, uint flags, uint frames, double next)
    {
        // GetBuffer reports the first frame's QPC in 100 ns units, regardless of Stopwatch.Frequency.
        const uint Discontinuity = 1, TimestampError = 4;
        double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        double time = qpc / 10_000_000d;
        bool invalid = (flags & TimestampError) != 0 || time <= 0 || time > now + .1 || time < now - 2;
        if (invalid) time = now - frames / (double)Rate;
        // Keep adjacent packets sample-contiguous despite sub-millisecond QPC jitter. Re-anchor
        // on real gaps and clock drift so the ring remains aligned with video over long matches.
        bool contiguous = (flags & Discontinuity) == 0 && next > 0 && Math.Abs(next - time) < (invalid ? .1 : .003);
        return contiguous ? next : time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams
    {
        public uint ActivationType, TargetProcessId, ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public int Length;
        public nint Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormat
    {
        public ushort FormatTag, Channels;
        public uint SamplesPerSecond, AverageBytesPerSecond;
        public ushort BlockAlign, BitsPerSample, ExtraSize;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("Mmdevapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ActivateAudioInterfaceAsync(string path, in Guid iid, in PropVariant parameters,
        IActivateAudioInterfaceCompletionHandler handler,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IActivateAudioInterfaceAsyncOperation>))]
        out IActivateAudioInterfaceAsyncOperation operation);
}

// The completion callback runs in the MTA. Signal only, leaving all WASAPI operations on the worker.
[GeneratedComClass]
internal sealed partial class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
{
    internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void ActivateCompleted(nint operation) => Ready.TrySetResult();
}

[GeneratedComInterface, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
internal partial interface IAgileObject { }

[GeneratedComInterface, Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
internal partial interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(nint operation);
}

[GeneratedComInterface, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
internal partial interface IActivateAudioInterfaceAsyncOperation
{
    void GetActivateResult(out int result,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IAudioClient>))] out IAudioClient client);
}

// COM slot order follows audioclient.h. The generator translates failing HRESULTs into exceptions.
[GeneratedComInterface, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
internal partial interface IAudioClient
{
    void Initialize(int mode, uint flags, long duration, long periodicity, in GameAudio.WaveFormat format, nint session);
    void GetBufferSize(out uint frames);
    void GetStreamLatency(out long latency);
    void GetCurrentPadding(out uint padding);
    void IsFormatSupported(int mode, nint format, out nint closest);
    void GetMixFormat(out nint format);
    void GetDevicePeriod(out long normal, out long minimum);
    void Start();
    void Stop();
    void Reset();
    void SetEventHandle(nint handle);
    void GetService(in Guid iid, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IAudioCaptureClient>))]
        out IAudioCaptureClient capture);
}

[GeneratedComInterface, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
internal partial interface IAudioCaptureClient
{
    [PreserveSig]
    int GetBuffer(out nint data, out uint frames, out uint flags, out ulong position, out ulong qpc);
    void ReleaseBuffer(uint frames);
    void GetNextPacketSize(out uint frames);
}
