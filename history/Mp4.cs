using System.Buffers.Binary;
using System.Text;

namespace CsHighlights.History;

internal static class Mp4
{
    private const int MaxFrames = 2_000_000;
    private sealed record Box(string Name, long Start, long Size);
    private static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);

    // Walk only the requested container. Skip mdat and other payloads by size.
    private static List<Box> Children(Stream file, Box parent)
    {
        var boxes = new List<Box>();
        Span<byte> header = stackalloc byte[8];
        long end = parent.Start + parent.Size;
        for (long pos = parent.Start; pos < end;)
        {
            if (end - pos < 8 || boxes.Count >= 4096) throw new InvalidDataException("Invalid MP4 container");
            file.Position = pos;
            file.ReadExactly(header);
            long size = U32(header, 0);
            string name = Encoding.ASCII.GetString(header[4..]);
            if (size == 0) size = end - pos;
            else if (size == 1)
            {
                if (end - pos < 16) throw new InvalidDataException("Truncated MP4 extended size");
                file.ReadExactly(header);
                size = BinaryPrimitives.ReadInt64BigEndian(header);
            }
            if (size < file.Position - pos || size > end - pos) throw new InvalidDataException("Invalid MP4 box size");
            pos += size;
            boxes.Add(new Box(name, file.Position, pos - file.Position));
        }
        return boxes;
    }

    private static Box Need(List<Box> boxes, string name) =>
        boxes.Find(b => b.Name == name) ?? throw new InvalidDataException($"Missing MP4 {name}");

    private static byte[] Read(Stream file, Box box, int bytes)
    {
        if (bytes > box.Size) throw new InvalidDataException($"Truncated MP4 {box.Name}");
        file.Position = box.Start;
        var result = new byte[bytes];
        file.ReadExactly(result);
        return result;
    }

    private static byte[] Table(Stream file, Box box)
    {
        var header = Read(file, box, 8);
        uint count = U32(header, 4);
        if (header[0] > (box.Name == "ctts" ? 1 : 0) || count is 0 or > MaxFrames ||
            box.Size != 8 + count * (box.Name == "stss" ? 4 : 8))
            throw new InvalidDataException($"Invalid MP4 {box.Name} table");
        return Read(file, box, (int)box.Size);
    }

    private static IEnumerable<long> Runs(byte[] table)
    {
        int remaining = MaxFrames;
        for (int i = 8; i < table.Length; i += 8)
        {
            uint count = U32(table, i), value = U32(table, i + 4);
            if (count == 0 || count > remaining) throw new InvalidDataException("Invalid MP4 sample count");
            remaining -= (int)count;
            long ticks = table[0] == 1 ? unchecked((int)value) : value; // signed ctts v1
            for (int j = 0; j < count; j++) yield return ticks;
        }
    }

    internal static bool HasAudio(string path)
    {
        using var file = File.OpenRead(path);
        var root = Children(file, new Box("", 0, file.Length));
        foreach (var track in Children(file, Need(root, "moov")).Where(b => b.Name == "trak"))
        {
            var media = Children(file, Need(Children(file, track), "mdia"));
            if (!Read(file, Need(media, "hdlr"), 12).AsSpan(8).SequenceEqual("soun"u8)) continue;
            var tables = Children(file, Need(Children(file, Need(media, "minf")), "stbl"));
            return U32(Read(file, Need(tables, "stsz"), 12), 8) > 0;
        }
        return false;
    }

    internal static (int Width, int Height) Resolution(string path)
    {
        using var file = File.OpenRead(path);
        var root = Children(file, new Box("", 0, file.Length));
        foreach (var track in Children(file, Need(root, "moov")).Where(b => b.Name == "trak"))
        {
            var media = Children(file, Need(Children(file, track), "mdia"));
            if (!Read(file, Need(media, "hdlr"), 12).AsSpan(8).SequenceEqual("vide"u8)) continue;
            var tables = Children(file, Need(Children(file, Need(media, "minf")), "stbl"));
            var stsd = Need(tables,"stsd");
            if (U32(Read(file, stsd, 8),4) != 1 ||
                Children(file,new Box("",stsd.Start+8,stsd.Size-8)) is not [{ Size: >= 78 } entry])
                throw new InvalidDataException("Video description");
            uint size = U32(Read(file, entry, 28), 24);
            return ((int)(size >> 16), (int)(size & 0xffff));
        }
        throw new InvalidDataException("Missing video track");
    }

    // The local encoder writes one AVC sample description, one frame duration
    // and no composition offsets. Require identical decoder settings at joins.
    internal static byte[]? NativeAvc(Stream file)
    {
        var root = Children(file, new Box("", 0, file.Length));
        foreach (var track in Children(file, Need(root, "moov")).Where(b => b.Name == "trak"))
        {
            var media = Children(file, Need(Children(file, track), "mdia"));
            if (!Read(file, Need(media, "hdlr"), 12).AsSpan(8).SequenceEqual("vide"u8)) continue;
            var tables = Children(file, Need(Children(file, Need(media, "minf")), "stbl"));
            if (tables.Exists(b => b.Name == "ctts") || Need(tables, "stts").Size != 16) return null;
            var stsd = Need(tables, "stsd");
            if (U32(Read(file, stsd, 8), 4) != 1 ||
                Children(file, new Box("", stsd.Start + 8, stsd.Size - 8)) is not [{ Name: "avc1", Size: >= 78 } entry]) return null;
            uint size = U32(Read(file, entry, 28), 24);
            if (size != ((1280u << 16) | 720u) && size != ((1920u << 16) | 1080u)) return null;
            // VisualSampleEntry has a 78-byte fixed header before child boxes.
            var children = Children(file, new Box("", entry.Start + 78, entry.Size - 78));
            var config = Need(children, "avcC");
            return config.Size is >= 7 and <= 4096 ? Read(file, config, (int)config.Size) : null;
        }
        return null;
    }

    public static (double Duration, double[] Keys, int Frames) Video(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
        var root = Children(file, new Box("", 0, file.Length));
        if (root.Exists(b => b.Name == "moof")) throw new InvalidDataException("Fragmented MP4");
        foreach (var track in Children(file, Need(root, "moov")).Where(b => b.Name == "trak"))
        {
            var media = Children(file, Need(Children(file, track), "mdia"));
            if (!Read(file, Need(media, "hdlr"), 12).AsSpan(8).SequenceEqual("vide"u8)) continue;
            var mdhd = Need(media, "mdhd");
            var header = Read(file, mdhd, (int)Math.Min(36, mdhd.Size));
            if (header.Length < 24 || header[0] > 1 || (header[0] == 1 && header.Length < 36))
                throw new InvalidDataException("Invalid MP4 mdhd");
            uint scale = U32(header, header[0] == 0 ? 12 : 20);
            if (scale == 0) throw new InvalidDataException("Zero MP4 timescale");
            var tables = Children(file, Need(Children(file, Need(media, "minf")), "stbl"));
            var pts = new List<long>();
            long duration = 0;
            foreach (long delta in Runs(Table(file, Need(tables, "stts"))))
            {
                if (delta <= 0) throw new InvalidDataException("Invalid MP4 frame duration");
                pts.Add(duration);
                duration += delta;
            }
            if (duration > 86_400L * scale) throw new InvalidDataException("MP4 timeline exceeds 24 hours");
            if (tables.Find(b => b.Name is "stsz" or "stz2") is { } sizes && U32(Read(file, sizes, 12), 8) != pts.Count)
                throw new InvalidDataException("Inconsistent MP4 frame count");
            if (tables.Find(b => b.Name == "ctts") is { } ctts)
            {
                int i = 0;
                foreach (long offset in Runs(Table(file, ctts)))
                {
                    if (i >= pts.Count) throw new InvalidDataException("Too many MP4 composition offsets");
                    pts[i++] += offset;
                }
                if (i != pts.Count) throw new InvalidDataException("Missing MP4 composition offsets");
            }

            // stss numbers are one-based decode indices. Without stss every sample is a sync sample.
            var sync = tables.Find(b => b.Name == "stss") is { } stss ? Table(file, stss) : null;
            var keys = new double[sync == null ? pts.Count : (sync.Length - 8) / 4];
            long origin = pts.Min();
            if (pts.Max() - origin >= duration) throw new InvalidDataException("Inconsistent MP4 presentation times");
            uint previous = 0;
            for (int i = 0; i < keys.Length; i++)
            {
                uint sample = sync == null ? (uint)i + 1 : U32(sync, 8 + i * 4);
                if (sample <= previous || sample > pts.Count) throw new InvalidDataException("Invalid MP4 sync sample");
                keys[i] = (pts[(int)sample - 1] - origin) / (double)scale;
                previous = sample;
            }
            Array.Sort(keys);
            return (duration / (double)scale, keys, pts.Count);
        }
        throw new InvalidDataException("Missing MP4 video track");
    }
}
