using CsHighlights.Heat;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CsHighlights.Player;

internal partial class HeatPage
{
    private sealed record ReferenceIndex(long Stamp, ProBook Book, bool Broken)
    {
        public static readonly ReferenceIndex Empty=new(0,ProBook.Empty,false);
        internal static string Folder => Path.Combine(Program.Home,ProBook.DirectoryName);
        internal static ReferenceIndex Read(ReferenceIndex? previous)
        {
            try
            {
                var path=Path.Combine(Folder,ProBook.FileName);
                if (!File.Exists(path)) return Empty;
                var file=new FileInfo(path);
                long stamp=file.LastWriteTimeUtc.Ticks ^ file.Length ^ (file.CreationTimeUtc.Ticks<<1);
                if (previous?.Stamp==stamp && !previous.Broken) return previous;
                return new(stamp,ProBook.Load(Folder),false);
            }
            catch (Exception)
            {
                // Keep personal history available if the optional pack fails.
                return previous is { Broken:true } ? previous : new(-1,ProBook.Empty,true);
            }
        }
    }

    private sealed record PeerChoice(ProProfile? Profile,int Games,string Label,int Rank=0,FaceitSummary? Recent=null)
    {
        public string Menu => Profile==null ? "仅看自己" : ToString();
        public override string ToString() => Profile==null ? Label :
            (Rank>0 ? $"#{Rank}  " : "")+$"{Profile.Name} · "+
            (Games>0 ? $"{Games} 局" : Recent!=null ? $"{Recent.Games} 场" : "暂无");
    }

    private readonly Brush normalRamp;
    private static readonly Brush differenceRamp=DifferenceBrush();
    private HeatReader peerReader=new();
    private HeatPair? pair;
    private string? peerName;
    private int mineNext,peerNext;
    private bool byRound;

    private void ShowSourceDate(ProProfile? peer)
    {
        string personal=index?.Updated is { Year: >2011 } stamp ? $"个人 · {stamp.LocalDateTime:MM-dd HH:mm}" : "";
        Status.Text=personal;
        Status.ToolTip=personal.Length>0 ? personal+" 更新" : null;
        if (peer==null || index?.Pros.Book.Edition is not { } ed) return;
        var published=ed.Published.LocalDateTime;
        string year=ed.Rank(peer.Name)>0 ? $"HLTV {ed.Year}" : "职业样本";
        Status.Text=$"{year} · {published:MM-dd} 发布";
        Status.ToolTip=$"职业样本包发布于 {published:yyyy.MM.dd HH:mm}\n"+personal+
            "\n右侧显示当前来源在本图的样本日期";
    }

    private static Brush DifferenceBrush()
    {
        var brush=new LinearGradientBrush{StartPoint=new(0,0),EndPoint=new(1,0)};
        brush.GradientStops.Add(new(HeatPicture.MyColor,0));
        brush.GradientStops.Add(new(Color.FromRgb(50,56,63),.5));
        brush.GradientStops.Add(new(HeatPicture.TheirColor,1));
        brush.Freeze();
        return brush;
    }

    private void BindPeers()
    {
        string? alias=(ComparePicker.SelectedItem as PeerChoice)?.Profile?.Name;
        var pack=index?.Pros ?? ReferenceIndex.Empty;
        string? map=(Maps.SelectedItem as Choice)?.Code;
        bool available=map!=null && HeatMaps.Lookup(map)!=null && pack.Book.Players.Length>0;
        var choices=pack.Book.Ordered().Select(p=>p.ForPool(PeerPool.SelectedIndex==1))
            .Select(p=>new PeerChoice(p,p.Matches.Count(m=>m.Map==map),p.Name,pack.Book.Rank(p.Name),
                PeerPool.SelectedIndex==1 ? pack.Book.Faceit?.FirstOrDefault(x=>x.Name==p.Name && x.Map==map) : null))
            .Prepend(new(null,0,pack.Broken?"对比包异常":pack.Book.Players.Length==0?"未安装职业样本":"职业选手对比")).ToArray();
        ComparePicker.ItemsSource=choices;
        ComparePicker.SelectedItem=choices.FirstOrDefault(i=>i.Profile?.Name==alias) ?? choices[0];
        ComparePicker.IsEnabled=available;
        ToolTipService.SetShowOnDisabled(ComparePicker,true);
        string ranking=pack.Book.Edition is { } ed
            ? $"HLTV {ed.Year} 年度前五 · 样本包发布于 {ed.Published.ToLocalTime():yyyy.MM.dd}\n" : "";
        ComparePicker.ToolTip=available
            ? ranking+"选择同地图的职业选手。来源和最近场数只筛选我的对局"
            : pack.Broken?"职业样本校验失败，个人热力图仍可使用"
            : pack.Book.Players.Length==0?"可安装离线职业比赛样本包":"该地图没有已校准的坐标";
    }

    private void ClearComparison(bool release)
    {
        pair=null;
        peerName=null;
        Plot.Link(null);
        PeerPlot.Link(null);
        PeerPlot.Show(null,true);
        PeerColumn.Width=new GridLength(0);
        PairBar.Visibility=PeerPlot.Visibility=FaceitCard.Visibility=Visibility.Collapsed;
        SetPeaks(null);
        if (release) peerReader=new();
    }

    private static int Sample(HeatPicture v) => v.Kind==HeatKind.Time || v.PerMinute ? v.Tracked : v.Games;
    private static string CountLabel(HeatPicture v,bool mine=false) =>
        Sample(v)==0 ? (mine && (v.Kind==HeatKind.Time || v.PerMinute) ? "无轨迹" : "暂无样本") :
        v.Field.Total.For(v.Kind)==0 ? $"{Sample(v)} 局 · 无点位" : $"{Sample(v)} 局";

    private void SwitchUnits(object sender,RoutedEventArgs e)
    {
        if (pair==null || painting!=null) return;
        byRound=!byRound;
        ShowAverages(pair);
    }

    private void ShowAverages(HeatPair result)
    {
        // Older event-only indices have whole-match round counts. Do not
        // divide filtered events by an imagined number of CT or late rounds.
        bool canSwitch=Sides.SelectedIndex==0 && Phases.SelectedIndex==0;
        bool rounds=canSwitch && byRound;
        UnitToggle.IsEnabled=canSwitch;
        UnitToggle.Content=rounds ? "每回合 ⇄" : canSwitch ? "每局 ⇄" : "每局";
        UnitToggle.ToolTip=canSwitch?"切换每局或每回合均值。分层图按整场回合数统计本层贡献":
            "选双方和全回合后可查看每回合均值";
        SampleUnit.Text=rounds?"回合数":PeerPool.SelectedIndex==1?"热图样本":"样本";
        bool target=result.Mine.Kind==HeatKind.Target;
        void SummaryValues(HeatPicture v,TextBlock n,TextBlock k,TextBlock d,TextBlock t)
        {
            var total=v.Field.Total;
            string Average(double val) => v.Games==0 ? "—" :
                rounds ? $"{val/v.Rounds:0.00}" : $"{val/v.Games:0.0}";
            n.Text=rounds ? v.Rounds.ToString("N0") : $"{Sample(v)} 局";
            k.Text=Average(target ? total.Targets : total.Kills);
            d.Text=Average(total.Deaths);
            t.Text=v.Tracked==0 ? "—" : rounds ? $"{total.Seconds/v.TrackedRounds:0.0} 秒" : Duration(total.Seconds/v.Tracked);
            n.ToolTip=$"本图有效 {v.Games} 局，共 {v.Rounds} 回合，其中有轨迹 {v.Tracked} 局、{v.TrackedRounds} 回合";
            t.ToolTip=v.Tracked==0 ? "无轨迹" : $"累计 {Duration(total.Seconds)} · {v.TrackedRounds} 回合";
        }
        PerGameLabel.Text=target?"敌人倒地":"击杀";
        SummaryValues(result.Mine,MeN,MeK,MeD,MeT);
        SummaryValues(result.Peer,PeerN,PeerK,PeerD,PeerT);
    }

    private void PresentPair(ProProfile profile,string map,HeatPair result,List<string> notes,bool reset)
    {
        var a=result.Mine;
        var b=result.Peer;
        RightLabel.Text=PeerName.Text=LocalName.Text=profile.Name;
        LeftCount.Text=CountLabel(a,true);
        RightCount.Text=CountLabel(b);
        ShowAverages(result);
        OverlapRow.Visibility=Vis(!a.PerMinute);
        OverlapMeter.Visibility=Vis(result.Overlap.HasValue);
        Overlap.Text=result.Overlap is double value ? $"{value*100:0.#}%" : "—";
        OverlapFill.Width=new(result.Overlap ?? 0,GridUnitType.Star);
        OverlapRest.Width=new(1-(result.Overlap ?? 0),GridUnitType.Star);
        var entries=profile.ForMap(map);
        if ((ComparePicker.SelectedItem as PeerChoice)?.Recent is { } stats)
        {
            LadderTitle.Text=$"FACEIT  ·  {stats.Games} 局";
            LadderRange.Text=stats.First.Year==stats.Last.Year ? $"{stats.First:yyyy.MM.dd} – {stats.Last:MM.dd}" :
                $"{stats.First:yyyy.MM.dd} – {stats.Last:yyyy.MM.dd}";
            LadderKD.Text=stats.Deaths>0 ? $"{(double)stats.Kills/stats.Deaths:F2}" : "—";
            LadderWins.Text=$"{100d*stats.Wins/stats.Games:0.#}%";
            LadderTotals.Text=$"{stats.Kills} 杀    {stats.Deaths} 死";
            if (entries.Length==0) RightCount.Text="仅战绩";
            FaceitCard.ToolTip="Faceit Analyser · 仅按地图统计整场。阵营、阶段、楼层不影响此处数据。";
        }
        if (entries.Length==0)
        {
            PeerSource.Text=PeerPool.SelectedIndex==1?"本图暂无 FACEIT 回放":
                profile.Matches.Length==0?"等待可核实的样本":"该选手暂无本图样本";
            PeerSource.ToolTip=null;
        }
        else
        {
            var from=entries.Min(x=>x.Date);
            var to=entries.Max(x=>x.Date);
            string period=from==to ? $"{from:yyyy.MM}" : from.Year==to.Year ?
                $"{from:yyyy.MM}–{to:MM}" : $"{from:yyyy.MM}–{to:yyyy.MM}";
            PeerSource.Text=(PeerPool.SelectedIndex==1?"FACEIT":"赛事")+" · "+period;
            int rank=index?.Pros.Book.Rank(profile.Name) ?? 0;
            string list=rank>0 ? $"HLTV {index!.Pros.Book.Edition!.Year} 年度第 {rank} 名\n" : "";
            string day=to.Day!=1 ? $"本图最新比赛 {to:yyyy.MM.dd}\n" : "";
            PeerSource.ToolTip=list+day+string.Join(Environment.NewLine,entries.GroupBy(x=>x.Source)
                .Select(g=>$"{g.Key} · {g.Count()} 局"))+
                $"\n我的对局 {a.Games} 局，有轨迹 {a.Tracked} 局\n来源和最近场数只筛选我的对局";
        }
        if (b.Bad>0) notes.Add($"职业样本 {b.Bad} 局校验失败");
        if (b.Field.Outside>0) notes.Add($"职业样本图外点位 {b.Field.Outside}");
        if ((a.Kind==HeatKind.Time || a.PerMinute) && a.Tracked==0) notes.Add("我在本图暂无轨迹");
        else if (a.Tracked>0 && a.Tracked<a.Games && a.Kind!=HeatKind.Time)
            notes.Add($"我的停留仅计 {a.Tracked} 局");
        if (Math.Min(Sample(a),Sample(b)) is >0 and <3) notes.Add("样本较少");
        Notice.Text=string.Join(" · ",notes);
        Notice.Visibility=Vis(notes.Count>0);
        DisplayPair(result,reset);
    }

    private void SwitchMode()
    {
        if (!enabled || binding || pair==null || painting!=null) return;
        DisplayPair(pair,false);
    }

    // Mode changes only switch frozen images. No re-read, KDE or network.
    private void DisplayPair(HeatPair result,bool reset)
    {
        bool split=PeerModes.SelectedIndex==0;
        var mine=result.Mine;
        var other=result.Peer;
        bool rate=mine.PerMinute;
        Plot.Link(null);
        PeerPlot.Link(null);
        PairBar.Visibility=PeerPlot.Visibility=Vis(split);
        bool summary=split && other.Games==0 && other.Bad==0 &&
            (ComparePicker.SelectedItem as PeerChoice)?.Recent!=null;
        FaceitCard.Visibility=Vis(summary);
        if (summary) PeerPlot.Visibility=Visibility.Collapsed;
        PeerColumn.Width=split ? new GridLength(1,GridUnitType.Star) : new GridLength(0);
        Floors.HorizontalAlignment=split?HorizontalAlignment.Center:HorizontalAlignment.Left;
        Floors.Margin=split?new Thickness(0,7,0,0):new Thickness(11);
        Dots.Visibility=Vis(split && mine.Kind!=HeatKind.Time);
        Plot.ToggleDots(split && Dots.IsChecked==true);
        PeerPlot.ToggleDots(split && Dots.IsChecked==true);
        ScaleBar.Background=split ? normalRamp : differenceRamp;
        ScaleStart.Text=rate?"0":"低";
        ScaleEnd.Text=rate?$"{mine.Scale:0.0} 次/分":"高";
        SetPeaks(split?null:result);
        ScaleBar.ToolTip=split ? rate?"仅比较两人都停留足够久的区域，共用每分钟发生次数色阶":
            "两人的筛选结果各自归一化为 100%，两图共用色阶" :
            rate?"青色为我的每分钟频率更高，橙色为对方更高。无共同停留的区域留空":
            "青色为我的占比更高，橙色为对方更高。无色表示占比相近或无数据";
        NoData.Visibility=Visibility.Collapsed;
        if (split)
        {
            PeerPlot.Show(other,reset);
            PeerPlot.Link(Plot);
            Plot.Link(PeerPlot);
            Plot.Show(mine,reset);
        }
        else Plot.Show(result.Difference,reset);
        if (summary) return;
        if (rate && !result.Comparable) Empty("共同停留或事件样本不足");
        else if (!split && other.Games==0) Empty(other.Bad>0 ? "职业样本校验失败" : "该选手暂无本图样本");
        else if (!split && !result.Comparable) Empty("双方都需要有匹配点位才能显示差异");
        else if (!split && result.Difference.Scale==0) Empty("当前分布一致");
        else if (split && mine.Scale==0) Empty("当前筛选没有可比较的点位");
    }

    private void SetPeaks(HeatPair? result)
    {
        mineNext=peerNext=0;
        ScaleStart.Visibility=ScaleEnd.Visibility=Vis(result==null);
        MyPeaks.Visibility=TheirPeaks.Visibility=Vis(result!=null);
        if (result==null) return;
        void Label(Button button,string name,int count)
        {
            button.Content=name+"更多"+(count>0?"  ›":"");
            button.IsEnabled=count>0;
            button.ToolTip=$"依次定位{name}在当前条件下更集中的 {count} 个区域";
        }
        Label(MyPeaks,"我",result.MyPeaks.Length);
        Label(TheirPeaks,peerName+" ",result.PeerPeaks.Length);
    }

    private void NextPeak(object sender,RoutedEventArgs args)
    {
        if (pair==null || painting!=null) return;
        bool own=sender==MyPeaks;
        var spots=own ? pair.MyPeaks : pair.PeerPeaks;
        if (spots.Length>0) Plot.Locate(spots[(own?mineNext++:peerNext++)%spots.Length]);
    }

    private void InspectPair(HeatPair result,Point? point)
    {
        var a=result.Mine;
        var kind=a.Kind;
        bool rate=a.PerMinute;
        LocalUnit.Text="区域";
        LocalKind.Text=kind switch { HeatKind.Kill=>"击杀",HeatKind.Death=>"死亡",HeatKind.Time=>"停留",_=>"敌人倒地" };
        LocalMeasure.Text=rate?"次/分":"占比";
        double? Fill(HeatPicture v,TextBlock raw,TextBlock share)
        {
            if (point==null || Sample(v)==0)
            {
                raw.Text=share.Text="—";
                raw.ToolTip=null;
                return null;
            }
            var near=v.Field.Near(point.Value.X,point.Value.Y);
            double count=near.For(kind);
            raw.Text=kind==HeatKind.Time?Duration(count):count.ToString("N0");
            var local=HeatComparison.Local(near,v.Field.Total,kind,rate);
            share.Text=local==null?"—":rate?$"{local:0.00}":$"{local*100:0.#}%";
            raw.ToolTip=$"击杀 {near.Kills} · 死亡 {near.Deaths} · 停留 "+(v.Tracked>0?Duration(near.Seconds):"—");
            return local;
        }
        var left=Fill(a,LocalMine,MyShare);
        var right=Fill(result.Peer,LocalPeer,PeerShare);
        LocalDelta.Visibility=Vis(left.HasValue && right.HasValue);
        if (left is double m && right is double p)
        {
            double delta=(m-p)*(rate?1:100);
            bool equal=Math.Abs(delta)<(rate?.005:.05);
            LocalDelta.Text=equal?"局部相近":(delta>0?"我多 ":"我少 ")+
                (rate?$"{Math.Abs(delta):0.00} 次/分":$"{Math.Abs(delta):0.#} 个百分点");
            LocalDelta.Foreground=equal?(Brush)FindResource("Muted"):delta>0?(Brush)FindResource("Mint"):PeerName.Foreground;
        }
    }
}
