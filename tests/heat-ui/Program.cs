using CsHighlights.Heat;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

// Run in a non-interactive Windows session. No Show(), player IPC, video
// decoder, system capture or live profile. The test owns its temporary index.
internal static class Program
{
    [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);
    private const BindingFlags All=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }
    private static void Pump()
    {
        var frame=new DispatcherFrame();
        var timer=new DispatcherTimer(DispatcherPriority.Background) {Interval=TimeSpan.FromMilliseconds(35)};
        timer.Tick+=(_,_)=>{timer.Stop();frame.Continue=false;};
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [STAThread] static int Main()
    {
        SetErrorMode(0x8003);
        using var self=Process.GetCurrentProcess();
        if (self.SessionId!=0 || Process.GetProcessesByName("cs2").Length!=0) return 3;
        self.PriorityClass=ProcessPriorityClass.Idle;
        string home=Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!.FullName;
        string history=Path.Combine(home,"history");
        string pro=Path.Combine(home,ProBook.DirectoryName);
        if (!Path.GetFileName(home).StartsWith("heat-smoke-",StringComparison.Ordinal) ||
            Path.Exists(history) || Path.Exists(pro)) return 4;
        string owner=new('A',64);
        string root=HeatData.Folder(history,owner);
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllBytes(Path.Combine(history,"options.json"),JsonSerializer.SerializeToUtf8Bytes(new {playerHash=owner}));
            HeatEntry Match(int n,string map,int repeat,int seconds,int z)
            {
                var events=Enumerable.Repeat(new HeatPoint(HeatKind.Kill,2,0,-601,701,z,1),repeat).ToList();
                events.Add(new(HeatKind.Death,3,1,151,270,z,1));
                if (seconds>0) events.Add(new(HeatKind.Time,2,0,-601,701,z,seconds*64));
                var bytes=HeatData.Encode(events.ToArray());
                string hash=Convert.ToHexString(SHA256.HashData(bytes));
                File.WriteAllBytes(Path.Combine(root,hash+".br"),bytes);
                return new(n.ToString("X64"),hash,map,"perfectworld",DateTimeOffset.UtcNow.AddMinutes(n),64,1,repeat,1,seconds*64);
            }
            void Publish(params HeatEntry[] games)
            {
                var temp=Path.Combine(root,"next.tmp");
                File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(new HeatIndex(1,DateTimeOffset.UtcNow,games),HeatData.Json));
                File.Move(temp,Path.Combine(root,"index.json"),true);
            }
            _=new Application();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var asm=Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory,"HighlightsPlayer.dll"));
            var type=asm.GetType("CsHighlights.Player.PlayerWindow",true)!;
            using var a=new ManualResetEvent(false);
            using var b=new AutoResetEvent(false);
            using var c=new AutoResetEvent(false);
            var w=(Window)Activator.CreateInstance(type,new object[]{false,true,false,a,b,c})!;
            T W<T>(string name)=>(T)type.GetField(name,All)!.GetValue(w)!;
            var page=W<FrameworkElement>("HeatView");
            var layout=(FrameworkElement)w.Content;
            var area=new Size(850,490);
            T H<T>(string name)=>(T)page.GetType().GetField(name,All)!.GetValue(page)!;
            ListBox Pick(string name)=>H<ListBox>(name);
            string Text(string name)=>H<TextBlock>(name).Text;
            void Update(bool force=true)=>page.GetType().GetMethod("Refresh",All)!.Invoke(page,[force]);
            void Wait()
            {
                var clock=Stopwatch.StartNew();
                do
                {
                    Pump();
                    layout.Measure(area);
                    layout.Arrange(new Rect(area));
                    layout.UpdateLayout();
                    if (clock.ElapsedMilliseconds>8000) throw new TimeoutException();
                }
                while(H<bool>("refreshing") || H<object?>("painting")!=null);
                Check(!w.IsVisible,"visible desktop");
            }
            var tabs=W<TabControl>("Pages");
            tabs.SelectedItem=W<TabItem>("HeatTab");
            Wait();
            Check(Pick("Maps").Items.Count==0,"initial state");
            var first=Match(1,"de_dust2",2,0,20);
            Publish(first);
            Update();
            Wait();
            Check(Text("Kills")=="2" && Text("Dwell")=="—","event only");
            var second=Match(2,"de_dust2",3,123,30);
            Publish(second,first);
            // Exercise the real five-second throttle without forcing a read.
            var watch=Stopwatch.StartNew();
            while (Text("Kills")!="5" && watch.Elapsed.TotalSeconds<8) { Update(false); Wait(); }
            Check(Text("Kills")=="5" && Text("Deaths")=="2" && Text("Dwell")=="02:03","incremental index");
            Console.WriteLine($"Visible update after {watch.ElapsedMilliseconds} ms");
            Publish(second,first);
            Update();
            Wait();
            Check(Text("Kills")=="5","same games");
            var upgraded=Match(1,"de_dust2",2,81,30);
            Publish(second,upgraded);
            Update();
            Wait();
            Check(Text("Kills")=="5" && Text("Dwell")=="03:24","replacement");
            var menu=H<ComboBox>("ComparePicker");
            Check(!menu.IsEnabled,"personal history without a reference pack");
            Directory.CreateDirectory(pro);
            byte[] points=HeatData.Encode([
                new(HeatKind.Kill,2,0,750,502,20,1),new(HeatKind.Time,2,0,750,502,20,512)]);
            string digest=Convert.ToHexString(SHA256.HashData(points));
            File.WriteAllBytes(Path.Combine(pro,digest+".br"),points);
            var sample=new HeatEntry(new string('D',64),digest,"de_dust2","Sample",DateTimeOffset.UtcNow,64,1,1,0,512);
            string catalog=Path.Combine(pro,ProBook.FileName);
            byte[] ranked=HeatData.Encode([new(HeatKind.Time,3,0,120,102,20,128)]);
            string rankedHash=Convert.ToHexString(SHA256.HashData(ranked));
            File.WriteAllBytes(Path.Combine(pro,rankedHash+".br"),ranked);
            var ladder=sample with { Id=new string('E',64), Blob=rankedHash, Source="FACEIT 5v5", Kills=0,Ticks=128 };
            File.WriteAllBytes(catalog,JsonSerializer.SerializeToUtf8Bytes(new ProBook(1,[
                new("test_one",[sample,ladder]),new("test_two",[sample with { Map="de_nuke" }])],
                Faceit:[new("test_two","de_dust2",new(2026,12,1),new(2026,12,2),4,3,60,48)]),HeatData.Json));
            Update();
            Wait();
            Check(menu.IsEnabled && menu.Items.Count==3,"reference hot load");
            menu.SelectedIndex=1;
            Wait();
            Check(Text("PeerName")=="test_one" && Text("MeN")=="2 局" && Text("PeerN")=="1 局" &&
                Text("Overlap")=="0%" && H<FrameworkElement>("PeerPlot").Visibility==Visibility.Visible,"pair view");
            Pick("PeerPool").SelectedIndex=1;
            Wait();
            Check(menu.SelectedIndex==1 && Text("PeerSource").StartsWith("FACEIT") && Text("PeerN")=="1 局" &&
                Text("Overlap")=="—" && Text("MeN")=="2 局","FACEIT isolated from events");
            menu.SelectedIndex=2;Wait();
            Check(Text("PeerN")=="0 局" && Text("PeerSource").Contains("暂无 FACEIT"),"no tournament fallback");
            Check(H<Border>("FaceitCard").Visibility==Visibility.Visible && Text("LadderWins")=="75%" &&
                  Text("LadderTotals").Contains("60 杀") && Text("Overlap")=="—","results without invented positions");
            menu.SelectedIndex=1;
            Pick("PeerPool").SelectedIndex=0;Wait();
            Check(Text("PeerSource").StartsWith("赛事") && Text("Overlap")=="0%","return to events");
            var primary=H<object>("Plot");
            var secondary=H<object>("PeerPlot");
            secondary.GetType().GetMethod("Zoom",All)!.Invoke(secondary,[1.7,null]);
            Check((double)primary.GetType().GetField("zoom",All)!.GetValue(primary)! == 1.7,"linked cameras");
            Pick("PeerModes").SelectedIndex=1;
            Wait();
            Check(H<FrameworkElement>("PeerPlot").Visibility==Visibility.Collapsed,"delta view");
            void Jump(string button) => H<Button>(button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Jump("UnitToggle");
            Check(Text("SampleUnit")=="回合数" && Text("MeN")=="2" && Text("PeerN")=="1","round comparison");
            Pick("Sides").SelectedIndex=1;Wait();
            Check(!H<Button>("UnitToggle").IsEnabled && Text("SampleUnit")=="样本","no speculative CT denominator");
            Pick("Sides").SelectedIndex=0;Wait();
            Jump("UnitToggle");
            Jump("MyPeaks");
            Check(Text("LocalMine")=="5" && Text("LocalPeer")=="0","jump to my cluster");
            Jump("TheirPeaks");
            Check(Text("LocalPeer")=="1" && Text("LocalMine")=="0","jump to peer cluster");
            Publish(upgraded,second,Match(38,"de_dust2",1,0,30));
            Update();Wait();
            Check(Text("MeN")=="3 局" && Text("PeerN")=="1 局","single-owner increment");
            Pick("Metric").SelectedIndex=2;Wait();
            Check(Text("MeN")=="2 局" && Text("PeerN")=="1 局","dwell excludes event only");
            Pick("Metric").SelectedIndex=0;
            Pick("MeasureMode").SelectedIndex=1;Wait();
            Check(Text("NoDataText").Contains("共同停留"),"unknown rate");
            Pick("MeasureMode").SelectedIndex=0;
            menu.SelectedIndex=2;
            Wait();
            Check(Text("PeerN")=="0 局" && Text("Overlap")=="—" && Text("NoDataText").Contains("本图样本"),"no map data");
            Pick("PeerModes").SelectedIndex=0;
            menu.SelectedIndex=1;
            File.WriteAllText(catalog,"{}");
            File.SetLastWriteTimeUtc(catalog,DateTime.UtcNow.AddSeconds(2));
            Publish(upgraded,second);
            Update();Wait();
            Check(!menu.IsEnabled && Text("Kills")=="5" && H<object?>("pair")==null,"malformed pack is isolated");
            Pick("Sides").SelectedIndex=2;
            Wait();
            Check(Text("Kills")=="0" && Text("Deaths")=="2","side");
            Pick("Sides").SelectedIndex=0;
            Pick("Phases").SelectedIndex=1;
            Wait();
            Check(Text("Kills")=="5" && Text("Deaths")=="0","phase");
            Pick("Phases").SelectedIndex=0;
            Publish(Match(3,"de_nuke",4,70,-440),Match(4,"de_nuke",7,20,-645));
            Update();
            Wait();
            Check(Text("Kills")=="4","upper floor");
            Pick("Floors").SelectedIndex=1;
            Wait();
            Check(Text("Kills")=="7","lower floor");
            Pick("Metric").SelectedIndex=2;
            Pick("Metric").SelectedIndex=1;
            Pick("Metric").SelectedIndex=0;
            Wait();
            Check(Text("Kills")=="7","latest selection wins");
            Publish(Match(5,"de_example",5,90,1));
            Update();
            Wait();
            Check(Text("Kills")=="5" && H<TextBlock>("Notice").Visibility==Visibility.Visible,"custom map");
            var bad=Match(6,"de_example",7,20,20);
            File.WriteAllBytes(Path.Combine(root,bad.Blob+".br"),[1,2,3]);
            Publish(bad,Match(5,"de_example",5,90,1));
            Update();
            Wait();
            Check(Text("Kills")=="5" && Text("Notice").Contains("校验失败"),"bad digest isolated");
            tabs.SelectedIndex=0;
            Wait();
            Check(H<object?>("current")==null,"closed");
            Console.WriteLine("OK: native incremental heat maps, paired and difference views, linked zoom, local peaks, isolation and recovery");
            return 0;
        }
        catch(Exception e) { Console.WriteLine(e.GetBaseException().ToString()); return 1; }
        finally
        {
            Directory.Delete(history,true);
            if (Directory.Exists(pro)) Directory.Delete(pro,true);
        }
    }
}
