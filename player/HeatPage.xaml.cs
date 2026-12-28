using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CsHighlights.Heat;

namespace CsHighlights.Player;

internal partial class HeatPage : UserControl
{
    private sealed record Choice(string Code, string Title, HeatEntry[] Entries, BitmapSource? Thumb)
    {
        public int Count => Entries.Length;
        public override string ToString() => $"{Title} {Count} 局";
    }
    private sealed record State(string Folder, long Stamp, HeatEntry[] Games, DateTimeOffset Updated,
        Dictionary<string,BitmapSource?> Thumbs, ReferenceIndex Pros);
    private State? index;
    private HeatReader reader=new();
    private bool enabled, binding, refreshing;
    private long lastCheck;
    private CancellationTokenSource? painting;
    private int session;
    private string? viewKey;
    private HeatPicture? current;
    private static Visibility Vis(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    public HeatPage()
    {
        InitializeComponent();
        foreach (var item in new[]{Metric,Sides,Phases,Floors,Origin,MeasureMode})
            item.SelectionChanged+=(_,_)=>RenderHeat();
        foreach (var item in new[]{Sources,RangeLimit}) item.SelectionChanged+=(_,_)=>BindMaps();
        Maps.SelectionChanged+=(_,_)=>SelectMap();
        var gradient=new LinearGradientBrush {StartPoint=new(0,0),EndPoint=new(1,0)};
        for (int i=0;i<=6;i++)
        {
            var c=HeatPicture.ColorAt(i/6d);
            gradient.GradientStops.Add(new(Color.FromRgb(c.R,c.G,c.B),i/6d));
        }
        gradient.Freeze();
        ScaleBar.Background=normalRamp=gradient;
        Plot.Inspect+=ShowArea;
        PeerPlot.Inspect+=ShowArea;
        ComparePicker.SelectionChanged+=(_,_)=>RenderHeat();
        PeerPool.SelectionChanged+=(_,_)=>{
            if (!enabled || binding) return;
            binding=true;
            try { BindPeers(); }
            finally { binding=false; }
            RenderHeat();
        };
        PeerModes.SelectionChanged+=(_,_)=>SwitchMode();
    }

    public void SetPage(bool on)
    {
        if (enabled==on) return;
        enabled=on;
        session++;
        refreshing=false;
        if (on) Refresh(true);
        else
        {
            painting?.Cancel();
            reader=new();
            ClearComparison(true);
            current=null;
            viewKey=null;
            Plot.Show(null,true);
        }
    }

    private static State? LoadIndex(State? previous)
    {
        string history=Path.Combine(Program.Home,"history");
        string file=Path.Combine(history,"options.json");
        if (!File.Exists(file)) return previous?.Folder=="" ? null : new("",0,[],default,[],ReferenceIndex.Empty);
        using var doc=JsonDocument.Parse(HeatData.ReadSmall(file,65536));
        var owner=doc.RootElement.GetProperty("playerHash").GetString();
        string root=HeatData.Folder(history,owner ?? "");
        string path=Path.Combine(root,"index.json");
        long stamp=File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;
        var pros=ReferenceIndex.Read(previous?.Pros);
        if (previous?.Folder==root && previous.Stamp==stamp)
            return ReferenceEquals(previous.Pros,pros)?null:previous with { Pros=pros };
        var manifest=HeatData.Load(root);
        var thumbs=new Dictionary<string,BitmapSource?>();
        foreach (var map in manifest.Matches.Select(m=>m.Map).Distinct().Take(100))
            thumbs.Add(map,previous?.Thumbs.GetValueOrDefault(map) ?? HeatRadar.Thumb(map));
        return new(root,stamp,manifest.Matches,manifest.Updated,thumbs,pros);
    }

    internal async void Refresh(bool force=false)
    {
        long now=Environment.TickCount64;
        if (!enabled || refreshing || !force && now-lastCheck<5000) return;
        refreshing=true;
        lastCheck=now;
        int epoch=session;
        try
        {
            var prior=index;
            var fresh=await Task.Run(()=>LoadIndex(prior));
            if (!enabled || session!=epoch) return;
            if (fresh==null && !force) return;
            if (fresh!=null)
            {
                if (!ReferenceEquals(index?.Pros,fresh.Pros)) peerReader=new();
                if (index?.Folder!=fresh.Folder) { index=null; reader=new(); }
                index=fresh;
            }
            BindMaps();
        }
        catch (Exception)
        {
            if (session==epoch)
            {
                painting?.Cancel();
                index=null;
                reader=new();
                BindMaps();
                Empty("暂时无法读取热力图，稍后自动重试");
            }
        }
        finally { if (epoch==session) refreshing=false; }
    }

    private void BindMaps()
    {
        if (!enabled) return;
        binding=true;
        string? selected=(Maps.SelectedItem as Choice)?.Code;
        string? source=Sources.SelectedIndex switch { 1=>"perfectworld",2=>"5eplay",3=>"valve",_=>null };
        int limit=RangeLimit.SelectedIndex switch {1=>30,2=>10,_=>int.MaxValue};
        var games=index?.Games ?? [];
        var options=games.Where(g=>source==null || string.Equals(g.Source,source,StringComparison.OrdinalIgnoreCase))
            .GroupBy(m=>m.Map)
            .Select(g=>new Choice(g.Key,PlayerWindow.MapName(g.Key),g.OrderByDescending(m=>m.Date).Take(limit).ToArray(),
                index!.Thumbs.GetValueOrDefault(g.Key)))
            .OrderByDescending(g=>g.Count).ThenByDescending(g=>g.Entries[0].Date).ToArray();
        Maps.ItemsSource=options;
        Maps.SelectedItem=options.FirstOrDefault(g=>g.Code==selected) ?? options.FirstOrDefault();
        if (Maps.SelectedItem is Choice chosen)
        {
            if (chosen.Code!=selected) Floors.SelectedIndex=chosen.Code=="de_train"?1:0;
            Maps.ScrollIntoView(chosen);
        }
        MatchCount.Text=$"{options.Sum(g=>g.Count)} 局";
        BindPeers();
        binding=false;
        RenderHeat();
    }

    private void SelectMap()
    {
        if (binding || !enabled) return;
        binding=true;
        Floors.SelectedIndex=(Maps.SelectedItem as Choice)?.Code=="de_train"?1:0;
        BindPeers();
        binding=false;
        RenderHeat();
    }

    private void Empty(string label)
    {
        NoDataText.Text=label;
        NoData.Visibility=Visibility.Visible;
    }

    private async void RenderHeat()
    {
        if (!enabled || binding) return;
        painting?.Cancel();
        bool kills=Metric.SelectedIndex==0, dwell=Metric.SelectedIndex==2;
        bool targets=kills && Origin.SelectedIndex==1;
        bool rate=!targets && !dwell && MeasureMode.SelectedIndex==1;
        var kind=targets ? HeatKind.Target : (HeatKind)Metric.SelectedIndex;
        Positions.Visibility=Vis(kills);
        Measures.Visibility=Vis(!dwell && !targets);
        MiddleRule.Visibility=Vis(!dwell);
        Dots.Visibility=Vis(!dwell);
        var chosen=Maps.SelectedItem as Choice;
        var peer=(ComparePicker.SelectedItem as PeerChoice)?.Profile;
        if (chosen==null || index==null || HeatMaps.Lookup(chosen.Code)==null) peer=null;
        bool compare=peer!=null;
        ShowSourceDate(peer);
        OriginLabel.Content=compare?"击杀站位":"我的站位";
        MeasureLabel.Content=compare?"分布占比":"总次数";
        bool split=chosen!=null && HeatMaps.Lookup(chosen.Code)?.Split!=null;
        bool lower=split && Floors.SelectedIndex==1;
        Floors.Visibility=Vis(split);
        if (index==null || chosen==null)
        {
            ClearComparison(true);
            viewKey=null;
            current=null;
            Plot.Show(null,true);
            Summary.Visibility=Visibility.Collapsed;
            Busy.Visibility=Visibility.Collapsed;
            Empty(index?.Games.Length>0 ? "这个来源还没有对局" : "等待空闲时解析首场 Demo");
            return;
        }
        var cts=new CancellationTokenSource();
        painting=cts;
        var ct=cts.Token;
        var query=new HeatQuery(index.Folder,chosen.Code,chosen.Entries,
            new(Sides.SelectedIndex switch {1=>2,2=>3,_=>0},Phases.SelectedIndex-1,lower,rate || compare && dwell),kind);
        string key=index.Folder+chosen.Code+(lower?"/lower":"");
        bool reset=viewKey!=key;
        if (reset)
        {
            ClearComparison(!compare);
            current=null;
            Plot.Show(null,true);
            Summary.Visibility=Visibility.Hidden;
        }
        Busy.Visibility=Visibility.Visible;
        NoData.Visibility=Visibility.Collapsed;
        try
        {
            var layer=await reader.ReadLayer(query,ct);
            ct.ThrowIfCancellationRequested();
            HeatPicture picture;
            HeatPair? result=null;
            if (peer!=null)
            {
                var pro=query with { Folder=ReferenceIndex.Folder,Entries=peer.ForMap(query.Map) };
                var other=await peerReader.ReadLayer(pro,ct,layer.Radar);
                ct.ThrowIfCancellationRequested();
                result=await Task.Run(()=>HeatPair.Create(layer,other,kind,rate,ct),ct);
                picture=result.Mine;
            }
            else picture=await Task.Run(()=>HeatPicture.Create(layer,kind,rate,ct),ct);
            if (ct.IsCancellationRequested || !enabled) return;
            if (!compare && pair!=null) ClearComparison(true);
            viewKey=key;
            current=picture;
            pair=result;
            peerName=peer?.Name;
            SoloStats.Visibility=SoloArea.Visibility=Vis(!compare);
            PairStats.Visibility=PairArea.Visibility=Vis(compare);
            var total=picture.Field.Total;
            if (split)
            {
                string Label(double value)=>dwell ? picture.Tracked==0?"—":Duration(value) : value.ToString("N0");
                double here=total.For(kind), other=picture.Field.OtherFloor(kind);
                Floors.Width=dwell?197:154;
                UpFloor.Content="上层 "+Label(lower?other:here);
                DownFloor.Content="下层 "+Label(lower?here:other);
                if (compare)
                {
                    Floors.Width=106;
                    UpFloor.Content="上层";
                    DownFloor.Content="下层";
                }
            }
            Summary.Visibility=Visibility.Visible;
            MapLabel.Text=chosen.Title;
            Coverage.Text=rate ? $"仅轨迹局 · {picture.Tracked} 局" : $"{picture.Games} 局  ·  有轨迹 {picture.Tracked} 局";
            KillsLabel.Text=NearLabel.Text=targets ? "敌人倒地" : "击杀";
            Kills.Text=(targets?total.Targets:total.Kills).ToString("N0");
            Deaths.Text=total.Deaths.ToString("N0");
            Dwell.Text=picture.Tracked==0?"—":Duration(total.Seconds);
            void Highlight(TextBlock block,bool selected) =>
                block.Foreground=(Brush)FindResource(selected?"Mint":"PrimaryText");
            Highlight(Kills,kills);
            Highlight(Deaths,kind==HeatKind.Death);
            Highlight(Dwell,dwell);
            Highlight(NearK,kills);
            Highlight(NearD,kind==HeatKind.Death);
            Highlight(NearT,dwell);
            var notes=new List<string>();
            if (picture.Bad>0) notes.Add($"{picture.Bad} 局校验失败");
            if (picture.Field.Outside>0) notes.Add($"图外点位 {picture.Field.Outside}");
            if (picture.Radar.Image==null) notes.Add(picture.Field.Frame.Calibrated?"未安装雷达图":"自定义地图 · 相对坐标");
            if (rate && picture.Tracked>0) notes.Add("按存活时间估计，低样本已校正");
            if (peer!=null && result!=null)
            {
                PresentPair(peer,chosen.Code,result,notes,reset);
                return;
            }
            ScaleBar.Background=normalRamp;
            SetPeaks(null);
            Floors.HorizontalAlignment=HorizontalAlignment.Left;
            Floors.Margin=new Thickness(11);
            Plot.ToggleDots(Dots.IsChecked==true);
            Notice.Text=string.Join(" · ",notes);
            Notice.Visibility=Vis(notes.Count>0);
            ScaleStart.Text=rate?"0":"低";
            ScaleEnd.Text=rate?$"{picture.Scale:0.0} 次/分":"高";
            ScaleBar.ToolTip=rate?"每分钟发生次数，颜色上限为第 99.5 百分位":"当前筛选内的相对热度";
            Plot.Show(picture,reset);
            if (picture.Scale<=0)
            {
                if ((dwell || rate) && picture.Tracked==0) Empty("此范围只有事件记录，暂无存活轨迹");
                else if (rate && total.For(kind)>0) Empty("停留时间不足，暂时无法估计频率");
                else Empty(split ? "本层暂无匹配点位" : "当前筛选没有匹配点位");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested)
            {
                ClearComparison(true);
                current=null;
                Plot.Show(null,true);
                Summary.Visibility=Visibility.Hidden;
                Empty(compare?"无法载入对比样本，可切回仅看自己":"无法绘制当前地图");
                Program.Log("Heat view "+e.GetType().Name);
            }
        }
        finally
        {
            if (painting==cts) { Busy.Visibility=Visibility.Collapsed; painting=null; }
            cts.Dispose();
        }
    }

    private static string Duration(double value)
    {
        int seconds=(int)Math.Round(value);
        if (value is >0 and <10) return $"{value:0.0} 秒";
        return seconds>=3600 ? $"{seconds/3600}:{seconds/60%60:00}:{seconds%60:00}" : $"{seconds/60:00}:{seconds%60:00}";
    }

    private void ShowArea(double zoom,HeatTotals? area,string mode)
    {
        ZoomLabel.Content=$"{zoom*100:0}%";
        RegionLabel.Text=mode;
        if (pair!=null) InspectPair(pair,Plot.Spot);
        NearK.Text=area?.For(current?.Kind==HeatKind.Target?HeatKind.Target:HeatKind.Kill).ToString("N0") ?? "—";
        NearD.Text=area?.Deaths.ToString("N0") ?? "—";
        NearT.Text=area.HasValue && current?.Tracked>0 ? Duration(area.Value.Seconds) : "—";
        HelpText.Text=mode=="已固定"?"右键取消 · 双击复位":"点击固定 · 滚轮缩放";
    }

    private void Fit(object sender,SizeChangedEventArgs e)
    {
        bool small=ActualWidth<1050;
        NavColumn.Width=new(small?179:ActualWidth<1350?196:212);
        DetailColumn.Width=new(small?194:ActualWidth<1350?205:221);
        ScaleBar.Width=small?78:116;
        Metric.Width=small?139:181;
        Phases.Width=small?217:250;
        Sides.Width=small?108:144;
        ComparePicker.Width=small?142:164;
        Status.Visibility=Vis(ActualWidth>1060);
        Summary.Margin=new Thickness(small?10:16,ActualHeight<580?9:17,small?10:16,8);
        HelpText.Visibility=Vis(ActualHeight>545);
    }
    private void Reset(object sender,RoutedEventArgs e)=>Plot.Reset();
    private void Minus(object sender,RoutedEventArgs e)=>Plot.Zoom(1/1.28);
    private void Plus(object sender,RoutedEventArgs e)=>Plot.Zoom(1.28);
    private void ShowDots(object sender,RoutedEventArgs e)
    {
        Plot.ToggleDots(Dots.IsChecked==true);
        PeerPlot.ToggleDots(Dots.IsChecked==true);
    }
}
