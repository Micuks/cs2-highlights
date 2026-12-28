using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CsHighlights.Heat;

internal enum HeatKind : byte { Kill, Death, Time, Target }
internal readonly record struct HeatPoint(HeatKind Kind, byte Side, byte Phase, int X, int Y, int Z, int Weight);
internal sealed record HeatEntry(string Id, string Blob, string Map, string Source, DateTimeOffset Date, int Rate,
    int Rounds, int Kills, int Deaths, int Ticks, string? Report = null)
{
    public bool Tracked => Ticks > 0;
    public double Seconds => (double)Ticks / Rate;
}
internal sealed record HeatIndex(int Version, DateTimeOffset Updated, HeatEntry[] Matches);
internal static class HeatData
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public const int MaxPoints = 200_000, MaxBlob = 5 << 20;
    public static bool Digest(string? id) => id is { Length: 64 } && id.All(c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'F');
    public static bool SafeMap(string? map) => map != null && Regex.IsMatch(map, @"\A[a-z0-9_-]{1,56}\z");
    public static string Folder(string history, string owner) => Digest(owner)
        ? Path.Combine(history, "heat-v1", owner) : throw new InvalidDataException();

    public static void DirectoryCheck(string path)
    {
        for (DirectoryInfo? dir = new(path); dir != null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
    }

    public static byte[] ReadSmall(string path, int cap)
    {
        DirectoryCheck(Path.GetDirectoryName(path)!);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        using var f = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (f.Length < 1 || f.Length > cap) throw new InvalidDataException();
        var data = new byte[(int)f.Length];
        f.ReadExactly(data);
        return data;
    }

    public static HeatIndex Load(string folder)
    {
        var path = Path.Combine(folder, "index.json");
        if (!File.Exists(path)) return new(1, default, []);
        var index = JsonSerializer.Deserialize<HeatIndex>(ReadSmall(path, 32 << 20), Json);
        if (index is not { Version: 1, Matches.Length: <= 50000 } || index.Matches.Any(m =>
            m is not { Rate: >= 1 and <= 256, Rounds: >= 1 and <= 1000, Kills: >= 0, Deaths: >= 0, Ticks: >= 0,
                Source.Length: > 0 and <= 64 } || !Digest(m.Id) || !Digest(m.Blob) || !SafeMap(m.Map) ||
                m.Report != null && !Digest(m.Report)) ||
            index.Matches.Select(m => m.Id).Distinct().Count() != index.Matches.Length)
            throw new InvalidDataException("Heat index");
        return index;
    }

    // Stamp each sample with its side and live-round interval. No Steam IDs,
    // chat, player names, image frames, demo paths or opponent trajectories.
    public static byte[] Encode(HeatPoint[] points, CompressionLevel level = CompressionLevel.Fastest)
    {
        if (points.Length > MaxPoints) throw new InvalidDataException();
        using var buffer = new MemoryStream();
        using (var zip = new BrotliStream(buffer, level, leaveOpen: true))
        using (var w = new BinaryWriter(zip))
        {
            w.Write(1);
            w.Write(points.Length);
            foreach (var p in points)
            {
                w.Write((byte)p.Kind);
                w.Write(p.Side);
                w.Write(p.Phase);
                w.Write(p.X);
                w.Write(p.Y);
                w.Write(p.Z);
                w.Write(p.Weight);
            }
        }
        return buffer.ToArray();
    }

    public static HeatPoint[] Read(string folder, HeatEntry entry)
    {
        if (!Digest(entry.Blob)) throw new InvalidDataException();
        byte[] bytes = ReadSmall(Path.Combine(folder, entry.Blob + ".br"), MaxBlob);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != entry.Blob) throw new InvalidDataException();
        using var stream = new BrotliStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var r = new BinaryReader(stream);
        if (r.ReadInt32() != 1) throw new InvalidDataException();
        int n = r.ReadInt32();
        if (n is < 0 or > MaxPoints) throw new InvalidDataException();
        var rows = new HeatPoint[n];
        int kills = 0, deaths = 0, ticks = 0;
        for (int i = 0; i < n; i++)
        {
            var p = new HeatPoint((HeatKind)r.ReadByte(), r.ReadByte(), r.ReadByte(),
                r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            if ((byte)p.Kind > 3 || p.Side is not (2 or 3) || p.Phase > 3 || p.Weight <= 0 ||
                !Position(p.X, p.Y, p.Z) || p.Kind != HeatKind.Time && p.Weight != 1)
                throw new InvalidDataException();
            if (p.Kind == HeatKind.Kill) kills++;
            if (p.Kind == HeatKind.Death) deaths++;
            if (p.Kind == HeatKind.Time) ticks = checked(ticks + p.Weight);
            rows[i] = p;
        }
        if (stream.ReadByte() != -1 || kills != entry.Kills || deaths != entry.Deaths || ticks != entry.Ticks)
            throw new InvalidDataException();
        return rows;
    }

    public static bool Position(int x, int y, int z) => x is >= -65536 and <= 65536 &&
        y is >= -65536 and <= 65536 && z is >= -65536 and <= 65536 && (x != 0 || y != 0 || z != 0);
}
