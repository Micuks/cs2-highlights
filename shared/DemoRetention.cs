using System.Text.Json;
using System.Text.Json.Serialization;

namespace CsHighlights.Shared;

internal sealed record RetentionPolicy([property: JsonRequired] int Months, [property: JsonRequired] bool KeepUnfinished);

internal static class DemoRetention
{
    private static string Folder => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "history"));
    private const string Name = "pw-retention-settings.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static int Months
    {
        get => Read(Folder).Months;
        set => Write(Folder, Read(Folder) with { Months = value });
    }

    public static bool KeepUnfinished
    {
        get => Read(Folder).KeepUnfinished;
        set => Write(Folder, Read(Folder) with { KeepUnfinished = value });
    }

    private static string PathIn(string root)
    {
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        return Path.Combine(root, Name);
    }

    private static RetentionPolicy Validate(RetentionPolicy? value) =>
        value is { Months: 0 or 3 or 6 or 12 } ? value : throw new InvalidDataException();

    internal static RetentionPolicy Read(string root)
    {
        string path = PathIn(root);
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 1024) throw new InvalidDataException();
            return Validate(JsonSerializer.Deserialize<RetentionPolicy>(stream, Json));
        }
        catch (FileNotFoundException) { return new(3, true); }
    }

    internal static void Write(string root, RetentionPolicy value)
    {
        string path = PathIn(root);
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, Validate(value), Json);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
