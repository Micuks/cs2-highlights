using CsHighlights.History;
using System.Diagnostics;
using System.Text.Json;

internal static class FullHdTests
{
    internal static void Run(Action<bool> check)
    {
        string scratch = Directory.CreateTempSubdirectory("hd-recover-").FullName;
        try
        {
            string keep = Directory.CreateDirectory(Path.Combine(scratch,"backup")).FullName;
            string cuts = Directory.CreateDirectory(Path.Combine(scratch,"集锦")).FullName;
            string rhythm = Directory.CreateDirectory(Path.Combine(cuts,"节奏版")).FullName;
            const string name = "original.mp4";
            var pairs = new[] { scratch,cuts,rhythm }.SelectMany((folder,i) =>
                new[] { ".mp4",".json" }.Select(ext =>
                    (Path:Path.Combine(folder,Path.ChangeExtension(name,ext)), Old:Path.Combine(keep,i+ext)))).ToArray();

            // Simulate a crash at each possible boundary in the 3-video swap.
            foreach (var (path,old) in pairs) File.WriteAllText(path,Path.GetFileName(old));
            for (int n=0;n<=pairs.Length;n++)
            {
                foreach (var (path,old) in pairs.Take(n))
                {
                    string fresh=Path.Combine(scratch,"temp");
                    File.WriteAllText(fresh,"replacement");
                    File.Replace(fresh,path,old);
                }
                FullHd.RestorePartial(scratch,name,keep);
                FullHd.RestorePartial(scratch,name,keep);
                check(pairs.All(p=>File.ReadAllText(p.Path)==Path.GetFileName(p.Old) && !File.Exists(p.Old)));
            }

            // A replacement can fail with the old name already moved into the
            // backup directory. Recovery must not discard that last copy.
            File.Move(pairs[0].Path,pairs[0].Old);
            FullHd.RestorePartial(scratch,name,keep);
            check(File.ReadAllText(pairs[0].Path)=="0.mp4" && !File.Exists(pairs[0].Old));

            File.WriteAllText(pairs[0].Old,"backup");
            File.WriteAllText(Path.Combine(keep,"done.json"),"{}");
            FullHd.RestorePartial(scratch,name,keep);
            check(File.ReadAllText(pairs[0].Path)=="0.mp4" && File.ReadAllText(pairs[0].Old)=="backup");

            const string player = "player";
            string request = Path.Combine(scratch,"hd-request.json");
            void Refresh() => FullHd.Refresh(scratch, scratch, player, [], [], () => {},
                (_,_) => throw new Exception("Unexpected encoder"));
            EditQueue.AtomicJson(request,new FullHd.Request(1,Store.Hash("other"),[name]));
            try { Refresh(); check(false); } catch (InvalidDataException) { }
            check(!File.Exists(Path.Combine(scratch,"hd-playback.json")));
            EditQueue.AtomicJson(request,new FullHd.Request(1,Store.Hash(player),[name,name]));
            Refresh();
            using var status = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(scratch,"hd-status.json")));
            check(status.RootElement.GetProperty("total").GetInt32()==1 &&
                  status.RootElement.GetProperty("failed").GetInt32()==1 &&
                  status.RootElement.GetProperty("pending").GetInt32()==0);
            Upgrade(scratch,check);
        }
        finally { Directory.Delete(scratch,true); }
    }

    private static void Upgrade(string parent,Action<bool> check)
    {
        var root=Directory.CreateDirectory(Path.Combine(parent,"worker")).FullName;
        var output=Directory.CreateDirectory(Path.Combine(parent,"videos")).FullName;
        string[] folders=[output,Path.Combine(output,"集锦"),Path.Combine(output,"集锦","节奏版")];
        Directory.CreateDirectory(folders[2]);
        Directory.CreateDirectory(Path.Combine(root,"Audio"));
        File.Copy(Path.Combine(AppContext.BaseDirectory,"Audio","Pulse.wav"), Path.Combine(root,"Audio","Pulse.wav"));
        const string name="2025-01-01 12-34-56-000_de_dust2_3K_1R.mp4";
        string work=Path.Combine(output,".work","fullhd");
        var game=new Game("demo",Store.Hash("file")+".zip",DateTimeOffset.UtcNow,"de_dust2","perfectworld",64,8200,
            [new(4,2000,true),new(4,2064,true),new(4,2128,true)]);
        var match=PerfectPlayback.Match(game);
        var folder=Path.Combine(work,"incoming",Guid.ParseExact(match.Key[..32],"N").ToString("D"));
        var segment=match.Rounds.Single().Sequences.Single();
        var input=Path.Combine(folder,segment.FileName);
        var saved=new Dictionary<string,Receipt> { [game.Id]=new(name,[4],true) };
        EditQueue.AtomicJson(Path.Combine(root,"hd-request.json"),new FullHd.Request(1,Store.Hash("owner"),[name]));

        int jobs=0;
        void Encode(string[] args,string dir)
        {
            jobs++;
            var info=new ProcessStartInfo("ffmpeg") { UseShellExecute=false,WorkingDirectory=dir };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var p=Process.Start(info)!;
            p.WaitForExit();
            if (p.ExitCode!=0) throw new InvalidOperationException("fixture encoding failed");
        }
        void Sample(string path,string dimensions) =>
            Encode(["-nostdin","-v","error","-f","lavfi","-i","color=s="+dimensions+":r=60",
                "-f","lavfi","-i","sine=sample_rate=48000","-t","9","-c:v","libx264","-threads","2",
                "-pix_fmt","yuv420p","-preset","veryfast","-g","60","-bf","0","-c:a","aac","-ac","2",path],root);
        void Status(string field)
        {
            FullHd.Refresh(root,output,"owner",[game],saved,()=>{},Encode);
            using var s=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,"hd-status.json")));
            check(s.RootElement.GetProperty(field).GetInt32()==1 && s.RootElement.GetProperty("total").GetInt32()==1);
        }
        string movie=Path.Combine(output,name);
        Sample(movie,"1280x720");
        foreach (var dir in folders)
        {
            string path=Path.Combine(dir,name);
            if (dir!=output) File.Copy(movie,path);
            EditQueue.AtomicJson(Path.ChangeExtension(path,".json"),new {version=1,game.Map,fps=60,totalFrames=540,
                rounds=new[] {new {round=4,kills=3,startFrame=0,frames=540,killFrames=new[]{300,360,420}}}});
        }
        Status("pending");
        Directory.CreateDirectory(folder);
        Status("waiting");
        File.Copy(movie,input);
        Status("failed");
        check(folders.All(d=>Mp4.Resolution(Path.Combine(d,name))==(1280,720)));
        File.Delete(input);
        Sample(input,"1920x1080");
        Status("ready");
        var backup=Path.Combine(work,"previous",match.Key);
        check(File.Exists(Path.Combine(backup,"done.json")));
        for (int i=0;i<folders.Length;i++)
        {
            var path=Path.Combine(folders[i],name);
            var side=new CsHighlights.Player.Library(folders[i],"").Find(name);
            check(side is {Fps:60,Rounds:[{Round:4,Kills:3,KillFrames.Length:3}]} &&
                side.TotalFrames==Mp4.Video(path).Frames && Mp4.Resolution(path)==(1920,1080) && Mp4.HasAudio(path));
            check(Mp4.Resolution(Path.Combine(backup,i+".mp4"))==(1280,720));
        }
        int previousJobs=jobs;
        Status("ready");
        check(previousJobs==jobs);
        string[] stamps=folders.Select(d=>EditQueue.Fingerprint(Path.Combine(d,name))).ToArray();
        void Remux(string[] fingerprints)=>EditQueue.AtomicJson(Path.Combine(root,"hd-request.json"),
            new FullHd.Request(2,Store.Hash("owner"),[name],new() { [name]=fingerprints }));
        Remux([stamps[0],stamps[1],Store.Hash("modified")]);
        Status("failed");
        check(jobs==previousJobs);
        Remux(stamps);
        File.Move(input,input+".hold");
        Directory.Move(folder,folder+".hold");
        Status("failed");
        using (var list=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,"hd-playback.json"))))
            check(list.RootElement.GetProperty("pending").GetInt32()==0);
        Directory.Move(folder+".hold",folder);
        File.Move(input+".hold",input);
        Status("ready");
        check(jobs>previousJobs);
        check(File.Exists(Path.Combine(work,"before-remux",match.Key,"done.json")) &&
            Mp4.Resolution(Path.Combine(work,"before-remux",match.Key,"0.mp4"))==(1920,1080) &&
            Mp4.Resolution(Path.Combine(backup,"0.mp4"))==(1280,720));
        previousJobs=jobs;
        Status("ready");
        check(jobs==previousJobs);
    }
}
