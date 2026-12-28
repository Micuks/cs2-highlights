using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;

namespace CsHighlights.History;

internal static class PerfectWorld
{
    private const long MaxSize = 1L << 30;

    public static IEnumerable<FileInfo> LocalFiles(string folder)
    {
        var root = new DirectoryInfo(folder);
        for (DirectoryInfo? dir = root; dir != null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) yield break;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 2,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var file in root.EnumerateFiles("*", options))
            if (IsDemo(file.Name) || file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                yield return file;
    }

    private static bool IsDemo(string name) => name.EndsWith(".dem", StringComparison.OrdinalIgnoreCase);

    public static string Prepare(FileInfo file, FileStream input, string work, Action check)
    {
        check();
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        if (IsDemo(file.Name)) return file.FullName;
        if (!file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) || input.Length is < 22 or > MaxSize)
            throw new InvalidDataException("Unsupported replay archive.");

        CheckDirectorySize(input);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        ZipArchiveEntry? demo = null;
        foreach (var entry in archive.Entries)
        {
            if (!IsDemo(entry.FullName)) continue;
            if (demo != null) throw new InvalidDataException("Multiple demos in archive.");
            demo = entry;
        }
        if (demo == null || demo.Length is <= 0 or > MaxSize || demo.CompressedLength is <= 0 or > MaxSize)
            throw new InvalidDataException("Missing or oversized demo.");

        check();
        if (File.GetAttributes(work).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        // Archive names never participate in constructing a filesystem path.
        string path = Path.Combine(work, "input.dem");
        using var source = demo.Open();
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        byte[] buffer = new byte[128 * 1024];
        uint crc = uint.MaxValue;
        long written = 0, checkedAt = 0, last = Stopwatch.GetTimestamp();
        int n;
        while ((n = source.Read(buffer)) != 0)
        {
            written += n;
            if (written > demo.Length) throw new InvalidDataException("Invalid demo size.");
            foreach (byte b in buffer.AsSpan(0, n)) crc = CrcTable[(crc ^ b) & 255] ^ (crc >> 8);
            output.Write(buffer, 0, n);
            if (written - checkedAt >= 8 * 1024 * 1024 || Stopwatch.GetElapsedTime(last).TotalMilliseconds >= 200)
            {
                check();
                checkedAt = written;
                last = Stopwatch.GetTimestamp();
            }
        }
        check();
        if (written != demo.Length || ~crc != demo.Crc32) throw new InvalidDataException("Corrupt demo.");
        return path;
    }

    // .NET 8 may silently stop inflating at an erroneously short declared length.
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(index =>
    {
        uint value = (uint)index;
        for (int bit = 0; bit < 8; bit++)
            value = (value >> 1) ^ ((value & 1) == 0 ? 0u : 0xedb88320u);
        return value;
    }).ToArray();

    // ZipArchive materializes the whole central directory before exposing Entries.
    // Bound that allocation too, even if a small payload has millions of dummy entries.
    private static void CheckDirectorySize(FileStream input)
    {
        byte[] tail = new byte[Math.Min(input.Length, 22 + ushort.MaxValue)];
        input.Position = input.Length - tail.Length;
        input.ReadExactly(tail);
        input.Position = 0;
        for (int i = tail.Length - 22; i >= 0; --i)
        {
            var end = tail.AsSpan(i);
            if (BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054b50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != end.Length - 22) continue;
            long directoryBytes = input.Length - tail.Length + i - BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
            if (BinaryPrimitives.ReadUInt16LittleEndian(end[10..]) <= 4096 &&
                directoryBytes is >= 0 and <= 4 * 1024 * 1024) return;
            break;
        }
        throw new InvalidDataException("Invalid or oversized ZIP directory.");
    }
}
