using CsHighlights;

TrackerTests.Run();
IndexTests.Run();
GateTests.Run();
LaunchTests.Run();
SwitchTests.Run();
Console.WriteLine("Tracker tests passed");
var video = File.ReadAllBytes(args[0]);
var parts = new List<(byte[] data, bool key)>();
foreach (int size in new[] { 7, 1024, 65536 })
{
    var parser = new AnnexB();
    parts.Clear();
    for (int at = 0; at < video.Length; at += size)
        parser.Push(video.AsSpan(at, Math.Min(video.Length - at, size)), (data, key) => parts.Add((data, key)));
    parser.Finish((data, key) => parts.Add((data, key)));
    if (parts.Count != 60 * 28 || parts.Count(x => x.key) != 28 || !parts[0].key)
        throw new Exception($"Unexpected Annex B packets {parts.Count} IDR {parts.Count(x => x.key)}");
}
var replay = new Replay();
for (int i = 0; i < parts.Count; i++)
{
    replay.Video(i / 60d, parts[i].key, parts[i].data);
    replay.Audio(i / 60d, Enumerable.Repeat((byte)(1 + i / 60), 3200).ToArray());
}
using var raw = File.Create(args[1]);
using var pcm = new MemoryStream();
int count = replay.Append([6.2, 8.2, 23.25], raw, pcm);
if (count != 613 + 496 || pcm.Length != count * 3200 || pcm.GetBuffer()[0] != 2 || pcm.GetBuffer()[613 * 3200] != 19)
    throw new Exception($"Unexpected number of frames or audio samples {count}, {pcm.Length}");
if (replay.Append([6.2, 8.2, 23.25], raw, pcm) != 0) throw new Exception("Saved twice");
if (replay.Append([31, 32, 33], raw, pcm) != 0) throw new Exception("Saved stale frames");
Console.WriteLine($"Replay tests passed: 3 kills, 2 windows, {count} frames.");
raw.Close();
string staging = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(args[1])!, "round")).FullName;
File.Copy(args[1], Path.Combine(staging, "video.h264"));
File.WriteAllBytes(Path.Combine(staging, "audio.pcm"), pcm.ToArray());
string movie = args[1] + ".mp4";
await MatchRecording.Mux(staging, movie, Console.WriteLine);
if (!File.Exists(movie) || Directory.Exists(staging)) throw new Exception("Mux failed or left temporary media");
var gap = new Replay();
for (int i = 0; i < 600; i++)
{
    if (i == 300) gap.BreakStream();
    gap.Video(i / 60d + (i >= 300 ? 30 : 0), parts[i].key, parts[i].data);
}
var after = new MemoryStream();
int used = gap.Append([35.2, 35.3, 35.7], after, Stream.Null);
if (used != 223 || !after.GetBuffer().AsSpan(0, parts[300].data.Length).SequenceEqual(parts[300].data))
    throw new Exception($"Old frames leaked across capture restart, {used} frames");
var limited = new Replay();
for (int i = 0; i <= 181 * 60; i++) limited.Video(i / 60d, i % 60 == 0, [0x55]);
if (limited.Append([0.25, 0.5, 0.75], Stream.Null, Stream.Null) != 0)
    throw new Exception("Expired frames still visible");
Console.WriteLine("Mux, window recovery, expiration tests passed");

limited.Clear();
if (limited.Append([179, 180, 181], Stream.Null, Stream.Null) != 0) throw new Exception("Replay buffer retained after end");
GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
Console.WriteLine("End-of-match buffer release passed");
