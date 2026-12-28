using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsHighlights.Shared;
using CsHighlights.Heat;

namespace CsHighlights.History;

internal static class PerfectOnline
{
    internal static bool Due(string? state, DateTimeOffset updated, DateTimeOffset now,
        DateTimeOffset? localHighlight = null) => state switch
    {
        "auth" or "disconnected" => false,
        "empty" or "complete" => now - updated >= TimeSpan.FromHours(6) ||
            (localHighlight > updated && localHighlight <= now),
        "error" or "partial" or "disk" => now - updated >= TimeSpan.FromMinutes(30),
        _ => true
    };

    // The interactive scheduled task only. Never attempt auth in inventory mode.
    public static void Run(string root, Idle idle, string player, DateTimeOffset now, string temp,
        DateTimeOffset? localHighlight = null)
    {
        string marker = Path.Combine(root, "pw-sync.request"), file = Path.Combine(root, "pw-sync.json");
        if (!File.Exists(marker)) return;
        string request = "";
        bool Current() => Guid.TryParseExact(request, "N", out _) && File.Exists(marker) &&
            File.ReadAllText(marker) == request;
        JsonObject Status()
        {
            try
            {
                if (new FileInfo(file).Length < 4096 && JsonNode.Parse(File.ReadAllBytes(file)) is JsonObject obj &&
                    obj["request"]?.GetValue<string>() == request) return obj;
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidOperationException) { }
            return new JsonObject { ["request"] = request };
        }
        void Mark(string state)
        {
            try
            {
                if (!Current()) return;
                var status = Status();
                status["state"] = state;
                status["updatedAt"] = DateTimeOffset.Now;
                Store.Save(file, status);
            }
            catch (Exception) { /* A failed sync must not block local edits. */ }
        }
        try
        {
            if (new FileInfo(marker).Length != 32) return;
            request = File.ReadAllText(marker);
            if (!Current()) return;
            var status = Status();
            if (DateTimeOffset.TryParse(status["updatedAt"]?.GetValue<string>(), out var updated) &&
                !Due(status["state"]?.GetValue<string>(), updated, now, localHighlight)) return;
            idle.Check();
            string? token = PerfectAccount.Read(true);
            if (token == null) { Mark("auth"); return; }
            var from = new DateTimeOffset(now.Date.AddMonths(-3), now.Offset);
            string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            byte[] input = JsonSerializer.SerializeToUtf8Bytes(new
            {
                token, steamId = player, request, temp,
                heatRoot = File.Exists(Path.Combine(root, "analyzer", "spatial.exe"))
                    ? HeatData.Folder(root, Store.Hash(player)) : null,
                momentRoot = Path.IsPathFullyQualified(videos) ? Path.Combine(videos, "CS2 Highlights", "完美时刻") : null,
                from = from.ToUnixTimeMilliseconds(), through = now.ToUnixTimeMilliseconds()
            });
            try
            {
                var runtime = Path.Combine(root, "pw-runtime");
                EditQueue.CheckDirectory(runtime);
                idle.Run(Path.Combine(runtime, "python.exe"),
                    ["-I", "-B", "-X", "utf8", Path.Combine(root, "perfect_sync.py")],
                    root, TimeSpan.FromMinutes(12), input, () =>
                    {
                        if (!Current()) throw new OperationCanceledException();
                    });
            }
            finally { CryptographicOperations.ZeroMemory(input); }
        }
        catch (OperationCanceledException) { Mark("paused"); throw; }
        catch { Mark("error"); }
    }
}
