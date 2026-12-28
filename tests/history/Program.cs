using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using CsHighlights.History;
using CsHighlights.Player;

int checks = 0;
void Check(bool ok) { if (!ok) throw new Exception("Failed #" + checks); checks++; }
void Ffmpeg(params string[] args)
{
    var info = new ProcessStartInfo("ffmpeg") { UseShellExecute = false };
    foreach (string arg in args) info.ArgumentList.Add(arg);
    using var p = Process.Start(info)!;
    p.WaitForExit();
    Check(p.ExitCode == 0);
}
string root = Directory.CreateTempSubdirectory().FullName;
try
{
    HeatTests.Run(Check);
    ProSyncTests.Run(Check);
    FullHdTests.Run(Check);
    Check(Idle.ParserBudget == (1u << 30));
    Check(DemoAnalyzer.Executable(root).EndsWith(Path.Combine("static", "csda.exe")));
    string dedicated = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "analyzer")).FullName, "csda.exe");
    File.WriteAllBytes(dedicated, []);
    Check(DemoAnalyzer.Executable(root) == dedicated);
    Check(DemoAnalyzer.Start(root, "relative.dem") != 0);
    var now = DateTimeOffset.Now;
    var game = new Game("synthetic", "", now, "de_test", "perfectworld", 64, 78000,
        [new(2, 10000,true),new(2,10640,true),new(2,11281,true),new(2,11300,false),
         new(4,20000,true),new(4,20200,true),new(4,20230,false),new(5,31000,true)]);
    Check(game.Rounds().Length == 1 && game.Rounds()[0].Count()==3);
    var seq = Sequence.Build(game);
    Check(seq.Length == 4 && seq[0].Start == 9680 && seq[0].End == 10768 && seq[1].Start == 10961);
    var src = new Source(seq.Select(s => new Footage("local.mp4", 0, (s.End-s.Start)/64d, s.Start, s.End)).ToArray(), true);
    var catalog = new Catalog();
    catalog.Games[game.Id] = game;
    var plan = catalog.Match([src]).Single();
    Check(plan.Reels.Single().Cuts.Length == 3 && plan.Reels[0].Cuts.All(c=>c.Marks.SequenceEqual([5d])));
    Check(catalog.Match([src with { Parts = [src.Parts[0]] }]).Length == 0);
    src.Parts[3] = src.Parts[3] with { Duration = 18 };
    Check(catalog.Match([src]).Length == 1);
    catalog.Games["identical"] = game with { Id = "identical" };
    Check(catalog.Match([src]).Length == 0);
    catalog.Games.Remove("identical");
    Check(catalog.Match([src with { Exact=false }]).Length == 0);
    src.Parts[0] = src.Parts[0] with { Duration = 1 };
    Check(catalog.Match([src]).Length == 0);
    Kill[] chain = Enumerable.Range(0,6).SelectMany(i=>new[]{
        new Kill(1+i,10000+i*5000,true),new Kill(1+i,10010+i*5000+i*42,true),
        new Kill(1+i,10150+i*5000+i*42,true)}).ToArray();
    var timeline = game with { Kills = chain };
    var combined = new Source(Sequence.Build(timeline).Select(s=>new Footage("test",0,(s.End-s.Start)/64d+.025,null,null)).ToArray(),false);
    Check(combined.Matches(timeline,Sequence.Build(timeline)));
    combined.Parts[^1]=combined.Parts[^1] with {Duration=8};
    Check(!combined.Matches(timeline,Sequence.Build(timeline)));
    var json = Path.Combine(root,"csda.json");
    object Hit(int i, int team=3, bool bot=false, long who=22) => new
        { roundNumber=1, tick=2000+i, killerSteamId=who, victimSteamId=11, killerSide=2, victimSide=team, isKillerControllingBot=bot };
    File.WriteAllText(json, JsonSerializer.Serialize(new {
        game="CS2", players=new Dictionary<string,object>{{"22",new {}}}, kills=new[]{Hit(0),Hit(1),Hit(2),Hit(3,2),Hit(4,3,true),Hit(5,who:11)},
        checksum="demoa", mapName="de_test", source="perfectworld", tickrate=64, tickCount=3000, chatMessages=new[]{"private"}
    }));
    var sample = Game.FromDemo(json,"22","test.dem",now);
    Check(sample.Rounds().Single().Count()==3 && sample.Kills!.Length==5 && !JsonSerializer.Serialize(sample).Contains("private"));
    Check(Game.FromDemo(json,"33","test.dem",now).Rounds().Length==0);
    string pw = Directory.CreateDirectory(Path.Combine(root,"pw","child")).FullName;
    string zip = Path.Combine(pw,"archive.zip");
    using(var z=ZipFile.Open(zip,ZipArchiveMode.Create))
    {
        using var stream=z.CreateEntry("../escape.dem").Open();
        stream.Write([4,5,6]);
    }
    var source=PerfectWorld.LocalFiles(Path.GetDirectoryName(pw)!).Single();
    using(var input=source.OpenRead())
    {
        string path=PerfectWorld.Prepare(source,input,pw,()=>{});
        Check(Path.GetFileName(path)=="input.dem" && File.ReadAllBytes(path).Length==3 && !File.Exists(Path.Combine(root,"pw","escape.dem")));
        File.Delete(path);
    }
    var replays=Directory.CreateDirectory(Path.Combine(root,"game")).FullName;
    string demo=Path.Combine(replays,"older.dem");
    File.WriteAllText(demo,"old");
    File.SetLastWriteTimeUtc(demo,DateTime.UtcNow.AddDays(-3));
    File.SetLastWriteTimeUtc(zip,DateTime.UtcNow.AddDays(-1));
    File.WriteAllText(Path.Combine(replays,"unstable.dem"),"running");
    var index=new Catalog();
    index.Discover([],replays,pw,root,()=>{});
    Check(index.Pending.Count==2 && index.Pending[0].File.FullName==zip);
    Store.Save(index.Pending[0].Cache,sample);
    var resumed=new Catalog();
    resumed.Discover([],replays,pw,root,()=>{});
    Check(resumed.Pending.Single().File.FullName==demo && resumed.Games.Count==1);
    LoadTests.Run();
    if (!OperatingSystem.IsWindows()) { using var idle = new Idle(root); Check(!idle.Available()); }
    string inputMovie=Path.Combine(root,"media.mp4");
    Ffmpeg("-v","error","-f","lavfi","-i","testsrc2=size=320x180:rate=30","-f","lavfi","-i","anullsrc=r=44100:cl=stereo",
        "-t","4","-c:v","libx264","-threads","1","-c:a","libmp3lame", inputMovie);
    string output=Path.Combine(root,"2025-01-01 01-02-03-000_de_test_4K_2R.mp4");
    var chapters=Render.Encode([new(2,[new(inputMovie,.1,1.5,[.1,.7,1])]),
        new(5,[new(inputMovie,1,1,[.2]),new(inputMovie,1.7,1.5,[.1,.1,.9])])], output, Ffmpeg);
    Check(chapters[1].StartFrame==90 && chapters[1].KillFrames.SequenceEqual([102,156,156,204]));
    Store.Save(Path.ChangeExtension(output,".json"),new{version=1,map="de_test",fps=60,totalFrames=240,rounds=chapters});
    var library=new Library(root,"ffmpeg");
    var film=library.List().Single();
    Check(film.Rounds.Length==2);
    Check(Mp4.Video(await library.ExportAsync(film.Name,5)).Frames==150);
    PerfectSequenceTests.Run();
    NativeRenderTests.Run();
    PerfectBackfillTests.Run();
    PerfectPlaybackTests.Run();
    ReplayCsdmTests.Run();
    ReplayExchangeTests.Run();
    PerfectAccountTests.Run();
    DemoCleanupTests.Run(root, film);
    LegacyEditionTests.Run();
    await QuickTests.Run();
    MotionTests.Run();
    BeatTests.Run();
    await RhythmTests.Run();
    Console.WriteLine($"OK: {checks} history checks");
}
finally { Directory.Delete(root, true); }
