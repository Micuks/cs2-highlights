using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using CsHighlights.Heat;

namespace CsHighlights.History;

internal sealed record ProEndpoint(int Version, string Endpoint, string CertSha256)
{
    // Provisioned locally. No authentication cookies, account IDs, history
    // files, or local media are transmitted. Redirects and proxies are off.
    internal HttpClient Connect()
    {
        if (Version != 1 || !HeatData.Digest(CertSha256) ||
            !Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.Port < 1 || uri.UserInfo.Length != 0 ||
            uri.PathAndQuery != "/v1/" || uri.Fragment.Length != 0 ||
            !IPAddress.TryParse(uri.Host, out var host) ||
            host.GetAddressBytes() is not [100, >=64 and <=127, _, _])
            throw new InvalidDataException("Pro feed endpoint");

        var handler = new HttpClientHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip,
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                cert != null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                cert.NotBefore.ToUniversalTime() <= DateTime.UtcNow && cert.NotAfter.ToUniversalTime() > DateTime.UtcNow &&
                cert.GetCertHashString(HashAlgorithmName.SHA256) == CertSha256
        };
        return new HttpClient(handler) { BaseAddress=uri };
    }
}

internal sealed record ProStatus(DateTimeOffset CheckedAt, DateTimeOffset? LastSuccess, DateTimeOffset? AuditedAt,
    DateTimeOffset Next, string Result, int Layers, long Bytes, long Sequence);

internal static class ProSync
{
    private sealed record Response(byte[] Data, string? ETag);

    private static async Task<Response?> ReadAsync(HttpClient client, string path, int cap, string? tag,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (tag != null) request.Headers.IfNoneMatch.Add(new("\"" + tag + "\""));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (tag != null && response.StatusCode == HttpStatusCode.NotModified)
        {
            if (response.Headers.ETag?.Tag != "\"" + tag + "\"")
                throw new InvalidDataException("Incorrect cache tag");
            return null;
        }
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > cap)
            throw new HttpRequestException("Pro feed response");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] block = new byte[32768];
        int read;
        while ((read = await input.ReadAsync(block, token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > cap) throw new InvalidDataException("Pro download size");
            output.Write(block, 0, read);
        }
        return new(output.ToArray(), response.Headers.ETag?.Tag);
    }

    private static Response? Fetch(HttpClient client, string path, int cap, Action check, string? tag = null)
    {
        check();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending = ReadAsync(client, path, cap, tag, stop.Token);
        try
        {
            // The idle monitor must stay on the worker thread. An in-flight
            // request should also yield promptly when CS2 starts.
            while (Task.WaitAny([pending], 250) < 0) check();
            check();
            try { return pending.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            { throw new TimeoutException("Pro feed timeout"); }
        }
        finally { stop.Cancel(); }
    }

    private static void CheckUpgrade(ProBook before, ProBook after)
    {
        if (after.Edition is not { } next || next.Published > DateTimeOffset.UtcNow.AddDays(1))
            throw new InvalidDataException("Missing edition");
        if (before.Edition is { } prev && (next.Sequence <= prev.Sequence || next.Year < prev.Year ||
            next.Published < prev.Published || next.Year == prev.Year && !prev.Top5.SequenceEqual(next.Top5)))
            throw new InvalidDataException("Stale pro feed");
        var samples = after.Players.SelectMany(p => p.Matches.Select(m => (p.Name, Match:m)))
            .ToDictionary(x => (x.Name, x.Match.Id), x => x.Match);
        foreach (var p in before.Players)
            foreach (var m in p.Matches)
                if (samples.GetValueOrDefault((p.Name, m.Id)) != m)
                    throw new InvalidDataException("Existing pro sample changed");
    }

    private static bool Intact(string folder, HeatEntry entry)
    {
        try { _ = HeatData.Read(folder, entry); return true; }
        catch (Exception e) when (e is InvalidDataException or IOException) { return false; }
    }

    internal static ProStatus Update(string folder, HttpClient client, Action check, ProStatus? prior,
        DateTimeOffset now, int maxLayers = 256)
    {
        check();
        HeatData.DirectoryCheck(folder);
        var path = Path.Combine(folder, ProBook.FileName);
        var data = File.Exists(path) ? HeatData.ReadSmall(path, ProBook.MaxBytes) : null;
        var book = data == null ? ProBook.Empty : ProBook.Parse(data);
        var tag = data == null ? null : Convert.ToHexString(SHA256.HashData(data));
        var reply = Fetch(client, ProBook.FileName, ProBook.MaxBytes, check, tag);
        var edition = book.Edition?.Sequence ?? 0;
        if (reply != null)
        {
            if (reply.ETag != "\"" + Convert.ToHexString(SHA256.HashData(reply.Data)) + "\"")
                throw new InvalidDataException("Pro catalog digest");
            var next = ProBook.Parse(reply.Data);
            CheckUpgrade(book, next);
            book = next;
        }
        if (book.Edition == null) throw new InvalidDataException("No pro edition");
        bool audit = reply != null || prior?.AuditedAt is not { } stamp || now - stamp >= TimeSpan.FromDays(7);
        var timer = Stopwatch.StartNew();
        long checkedAt = -250;
        int count = 0;
        long size = 0;
        string stage = Store.DirectoryAt(Path.Combine(folder, ".sync-" + Guid.NewGuid().ToString("N")));
        try
        {
            foreach (var entry in book.Players.SelectMany(p => p.Matches))
            {
                if (timer.ElapsedMilliseconds - checkedAt >= 250)
                {
                    check();
                    checkedAt = timer.ElapsedMilliseconds;
                }
                string name = entry.Blob + ".br";
                string target = Path.Combine(folder, name);
                if (File.Exists(target) && (!audit || Intact(folder, entry))) continue;
                // Store verified, immutable layers immediately for resumption.
                // The player sees the old complete catalog until the final move.
                if (count >= maxLayers || size >= (24L << 20) || timer.Elapsed > TimeSpan.FromSeconds(45))
                    return new(now, prior?.LastSuccess, prior?.AuditedAt, now.AddMinutes(3), "partial", count, size, edition);
                var layer = Fetch(client, name, HeatData.MaxBlob, check) ?? throw new InvalidDataException();
                string temp = Path.Combine(stage, name);
                File.WriteAllBytes(temp, layer.Data);
                _ = HeatData.Read(stage, entry);
                check();
                File.Move(temp, target, true);
                count++;
                size += layer.Data.Length;
            }
            if (reply != null)
            {
                string candidate = Path.Combine(stage, ProBook.FileName);
                File.WriteAllBytes(candidate, reply.Data);
                check();
                File.Move(candidate, path, true);
            }
            return new(now, now, audit ? now : prior?.AuditedAt, now.AddHours(6),
                reply != null ? "updated" : count == 0 ? "current" : "repaired", count, size, book.Edition!.Sequence);
        }
        finally { Directory.Delete(stage, true); }
    }

    internal static void TryRun(string history, Action check)
    {
        string config = Path.Combine(history, "pro-feed.json");
        if (!File.Exists(config)) return;
        string path = Path.Combine(history, "pro-status.json");
        var now = DateTimeOffset.UtcNow;
        ProStatus? previous = null;
        try
        {
            check();
            if (File.Exists(path))
            {
                try { previous = JsonSerializer.Deserialize<ProStatus>(HeatData.ReadSmall(path, 4096), HeatData.Json); }
                catch (Exception e) when (e is InvalidDataException or IOException or JsonException) { }
                if (previous != null && previous.Next > now && previous.Next <= now.AddHours(6)) return;
            }
            var settings = JsonSerializer.Deserialize<ProEndpoint>(HeatData.ReadSmall(config, 4096), HeatData.Json)
                ?? throw new InvalidDataException();
            using var client = settings.Connect();
            var folder = Store.DirectoryAt(Path.Combine(Directory.GetParent(history)!.FullName, ProBook.DirectoryName));
            var status = Update(folder, client, check, previous, now);
            Store.Save(path, status);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            try
            {
                Store.Save(path, new ProStatus(now, previous?.LastSuccess, previous?.AuditedAt, now.AddMinutes(30),
                    e is HttpRequestException or TimeoutException ? "offline" : "invalid", 0, 0, previous?.Sequence ?? 0));
            }
            catch (Exception) { /* The optional pro feed cannot fail personal history processing. */ }
        }
    }
}
