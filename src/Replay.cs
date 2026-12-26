using System.Diagnostics;

namespace CsHighlights;

public static class Clock
{
    public static double Now => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
}

// The encoder emits one Annex B access unit per frame with an AUD at its start.
// Split on the delimiter even if it straddles two pipe reads.
public sealed class AnnexB
{
    private byte[] buffer = new byte[256 * 1024];
    private int used, scan;
    private bool seenAud, idr, sps, pps, picture;
    private byte[]? headers;
    public void Push(ReadOnlySpan<byte> bytes, Action<byte[], bool> emit)
    {
        if (used + bytes.Length > 8 * 1024 * 1024) throw new InvalidDataException("Missing H264 delimiters");
        if (used + bytes.Length > buffer.Length) Array.Resize(ref buffer, Math.Max(used + bytes.Length, buffer.Length * 2));
        bytes.CopyTo(buffer.AsSpan(used));
        used += bytes.Length;
        while (scan + 4 <= used)
        {
            int pos = buffer.AsSpan(scan, used - scan).IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
            if (pos < 0) { scan = used - 3; return; }
            pos += scan;
            if (pos + 3 >= used) { scan = pos; return; }
            int start = pos > 0 && buffer[pos - 1] == 0 ? pos - 1 : pos;
            int kind = buffer[pos + 3] & 31;
            if (kind == 9 && seenAud && picture)
            {
                Emit(start, emit);
                Buffer.BlockCopy(buffer, start, buffer, 0, used - start);
                used -= start;
                pos -= start;
            }
            if (kind is 1 or 5) picture = true;
            if (kind == 9) seenAud = true;
            if (kind == 7) sps = true;
            if (kind == 8) pps = true;
            if (kind == 5 && !idr)
            {
                idr = true;
                if (sps && pps) headers = buffer[..start];
            }
            scan = pos + 4;
        }
    }

    private void Emit(int length, Action<byte[], bool> emit)
    {
        if (idr && (!sps || !pps))
        {
            if (headers == null) throw new InvalidDataException("IDR lacks parameter sets");
            // Replace the AUD with the last complete AUD/SPS/PPS prefix.
            int next = buffer.AsSpan(5, length - 5).IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
            if (next < 0) throw new InvalidDataException("Empty IDR");
            emit([.. headers, .. buffer.AsSpan(next + 5, length - next - 5)], true);
        }
        else emit(buffer[..length], idr);
        idr = seenAud = sps = pps = picture = false;
    }

    public void Finish(Action<byte[], bool> emit)
    {
        if (seenAud && picture) Emit(used, emit);
        used = scan = 0;
    }
}

public sealed class Replay
{
    public const int Fps = 60;
    private const int Seconds = 180, Rate = 48000;
    private const long Budget = 340L * 1024 * 1024;
    private sealed record Frame(double At, bool Key, byte[] Data, int StreamId);
    private int streamId;
    public void BreakStream() { lock (gate) streamId++; }
    private readonly Queue<Frame> video = new();
    private readonly Queue<(double At, byte[] Pcm)> audio = new();
    private long bytes;
    private double lastWritten = double.NegativeInfinity;
    private readonly object gate = new();

    public void Clear()
    {
        lock (gate)
        {
            video.Clear();
            audio.Clear();
            bytes = 0;
        }
    }

    public void Video(double at, bool key, byte[] data)
    {
        lock (gate)
        {
            video.Enqueue(new(at, key, data, streamId));
            bytes += data.Length;
            while (video.Count > Seconds * Fps || bytes > Budget)
                bytes -= video.Dequeue().Data.Length;
        }
    }

    public void Audio(double at, ReadOnlyMemory<byte> pcm)
    {
        lock (gate)
        {
            audio.Enqueue((at, pcm.ToArray()));
            while (audio.Count > 0 && (audio.Peek().At < at - Seconds - 2 || audio.Count > 50000))
                audio.Dequeue();
        }
    }

    // Pre-roll starts on the preceding keyframe. Join overlapping windows once.
    public int Append(double[] kills, Stream h264, Stream stereo) =>
        Append(kills, h264, stereo, out _);

    // Report zero-based frame numbers within this append. Only mark kills whose
    // actual source frames survive trimming, stream changes and buffer expiry.
    public int Append(double[] kills, Stream h264, Stream stereo, out int[] killFrames)
    {
        Frame[] frames;
        (double At, byte[] Pcm)[] blocks;
        lock (gate)
        {
            frames = video.ToArray();
            blocks = audio.ToArray();
        }
        int written = 0;
        var markers = new List<int>(kills.Length);
        int start = -1, end = -1;
        void Flush()
        {
            if (start < 0 || end < start) return;
            int n = end - start + 1;
            byte[] samples = new byte[n * (Rate / Fps) * 4];
            foreach (var block in blocks)
            {
                long offset = (long)Math.Round((block.At - frames[start].At) * Rate) * 4;
                if (offset >= samples.Length || offset + block.Pcm.Length <= 0) continue;
                int src = (int)Math.Max(0, -offset), dst = (int)Math.Max(0, offset);
                block.Pcm.AsSpan(src, Math.Min(samples.Length - dst, block.Pcm.Length - src)).CopyTo(samples.AsSpan(dst));
            }
            for (int i = start; i <= end; i++) h264.Write(frames[i].Data);
            stereo.Write(samples);
            lastWritten = frames[end].At;
            written += n;
        }

        foreach (var kill in kills)
        {
            int hit = Array.FindLastIndex(frames, f => f.At <= kill);
            if (hit < 0 || frames[hit].At < kill - 0.5) continue;
            int id = frames[hit].StreamId;
            bool Key(Frame f) => f.Key && f.StreamId == id && f.At > lastWritten;
            int k = Array.FindLastIndex(frames, f => Key(f) && f.At <= kill - 5);
            if (k < 0) k = Array.FindIndex(frames, f => Key(f) && f.At <= kill);
            int j = Array.FindLastIndex(frames, f => f.StreamId == id && f.At <= kill + 3);
            if (k < 0 || j < k) continue;
            if (start < 0 || k > end + 1 || frames[start].StreamId != id)
            {
                Flush();
                start = k;
            }
            end = j;
            markers.Add(written + hit - start);
        }
        Flush();
        killFrames = markers.ToArray();
        return written;
    }
}
