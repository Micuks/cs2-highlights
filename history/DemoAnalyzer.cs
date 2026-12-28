using System.Diagnostics;

namespace CsHighlights.History;

internal static class DemoAnalyzer
{
    internal static string Executable(string root)
    {
        string local = Path.Combine(root, "analyzer", "csda.exe");
        return File.Exists(local) ? local :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "cs-demo-manager", "resources", "static", "csda.exe");
    }

    // The pipe opens only after the parent applies the Windows job limits.
    // The parser inherits the job at creation, before it can read a single frame.
    internal static int Start(string root, string demo)
    {
        if (!Path.IsPathFullyQualified(demo) || !demo.EndsWith(".dem", StringComparison.OrdinalIgnoreCase) ||
            Console.OpenStandardInput().ReadByte() != 1 || !Idle.InParserJob()) return 2;
        var info = new ProcessStartInfo(Executable(root))
        {
            WorkingDirectory = Environment.CurrentDirectory,
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "-demo-path", demo, "-format", "json", "-minify", "-output", Environment.CurrentDirectory }
        };
        using var parser = Process.Start(info) ?? throw new InvalidDataException();
        parser.WaitForExit();
        return parser.ExitCode;
    }
}
