using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CsHighlights.Heat;

namespace CsHighlights.Player;

internal sealed record HeatLayer(HeatRadar Radar, HeatField Field, int Games, int Tracked, int Bad,
    int Rounds, int TrackedRounds);

internal sealed record HeatPicture(HeatRadar Radar, HeatField Field, HeatKind Kind, BitmapSource Colors,
    Point Peak, double Scale, int Games, int Tracked, int Bad, bool PerMinute, Rect Bounds, int Rounds, int TrackedRounds)
{
    // Blue / cyan / yellow / orange / vermilion. Low density fades into
    // the original radar. A robust upper limit keeps single outliers legible.
    private static readonly (int R,int G,int B,int A)[] Ramp =
        [(39,77,222,0),(36,106,243,137),(10,206,245,186),(67,235,177,205),
         (251,227,90,225),(255,142,42,234),(255,62,63,246)];
    internal static Color ColorAt(double t)
    {
        double a=Math.Clamp(t,0,1)*(Ramp.Length-1);
        int index=Math.Min(Ramp.Length-2,(int)a);
        var l=Ramp[index];
        var r=Ramp[index+1];
        byte Blend(int x,int y) => (byte)Math.Round(x+(y-x)*(a-index));
        return Color.FromArgb(Blend(l.A,r.A),Blend(l.R,r.R),Blend(l.G,r.G),Blend(l.B,r.B));
    }

    internal static HeatPicture Create(HeatLayer layer, HeatKind kind, bool rate, CancellationToken ct)
    {
        var density=layer.Field.Density(kind,layer.Radar.Mask,rate,ct);
        return Paint(layer,kind,rate,density,HeatComparison.Scale(density),false,ct);
    }

    internal static readonly Color MyColor=Color.FromRgb(53,235,208), TheirColor=Color.FromRgb(255,177,69);
    internal static HeatPicture Paint(HeatLayer layer, HeatKind kind, bool rate, double[] density,
        double scale,bool signed,CancellationToken ct)
    {
        const int n=HeatField.N;
        int peak=0;
        var data=new byte[n*n*4];
        Rect bounds=layer.Radar.Bounds;
        if (scale>0)
        {
            ct.ThrowIfCancellationRequested();
            for (int i=0;i<density.Length;i++)
            {
                if (density[i]==0) continue;
                if (Math.Abs(density[i])>Math.Abs(density[peak])) peak=i;
                double q=Math.Min(1,Math.Abs(density[i])/scale);
                double t=rate ? q : Math.Log(1+q*14)/Math.Log(15);
                var color=signed ? (density[i]>0 ? MyColor : TheirColor) : ColorAt(t);
                if (signed) color.A=(byte)Math.Round(255*Math.Pow(t,.75));
                data[4*i]=color.B;
                data[4*i+1]=color.G;
                data[4*i+2]=color.R;
                data[4*i+3]=color.A;
                if (color.A>16) bounds.Union(new Point((i%n+.5)/n,(i/n+.5)/n));
            }
        }
        return new(layer.Radar,layer.Field,kind,HeatRadar.Pixels(n,data),
            new((peak%n+.5)/n,(peak/n+.5)/n),scale,layer.Games,layer.Tracked,layer.Bad,rate,bounds,
            layer.Rounds,layer.TrackedRounds);
    }
}

internal sealed record HeatPair(HeatPicture Mine, HeatPicture Peer, HeatPicture Difference,
    double? Overlap, bool Comparable,HeatLocation[] MyPeaks,HeatLocation[] PeerPeaks)
{
    internal static HeatPair Create(HeatLayer mine,HeatLayer peer,HeatKind kind,bool rate,CancellationToken ct)
    {
        var result=mine.Field.Compare(peer.Field,kind,mine.Radar.Mask,rate,ct);
        var a=HeatPicture.Paint(mine,kind,rate,result.Mine,result.SharedScale,false,ct);
        var b=HeatPicture.Paint(peer,kind,rate,result.Peer,result.SharedScale,false,ct);
        var d=HeatPicture.Paint(mine,kind,rate,result.Delta,result.DeltaScale,true,ct);
        var bounds=Rect.Union(Rect.Union(a.Bounds,b.Bounds),d.Bounds);
        // Inspect the same neighbourhood, even before the first pointer move.
        var p=result.Mine.Max()>=result.Peer.Max()?a.Peak:b.Peak;
        var myPeaks=result.Highlights(mine.Field,peer.Field,kind,rate,1,ct);
        var peerPeaks=result.Highlights(mine.Field,peer.Field,kind,rate,-1,ct);
        return new(a with { Bounds=bounds, Peak=p },b with { Bounds=bounds, Peak=p },
            d with { Bounds=bounds },result.Overlap,result.Comparable,myPeaks,peerPeaks);
    }
}

internal sealed record HeatQuery(string Folder, string Map, HeatEntry[] Entries, HeatFilter Filter, HeatKind Kind);

// Single background reader per open heat page. Cache a bounded number of
// decoded points, and reuse the filtered buckets across metric changes.
internal sealed class HeatReader
{
    private readonly SemaphoreSlim gate = new(1,1);
    private HeatQuery? last;
    private HeatLayer? previous;
    private readonly Dictionary<HeatEntry,HeatPoint[]> data = [];
    private readonly Queue<HeatEntry> order = [];
    private int pointCount;
    private (string Map, bool Lower, HeatRadar? Radar) cachedRadar;

    private HeatPoint[] Read(string folder,HeatEntry item)
    {
        if (data.TryGetValue(item,out var rows)) return rows;
        var points=HeatData.Read(folder,item);
        while (pointCount+points.Length>640000 && order.TryDequeue(out var old))
        {
            pointCount-=data[old].Length;
            data.Remove(old);
        }
        data.Add(item,points);
        order.Enqueue(item);
        pointCount+=points.Length;
        return points;
    }

    internal async Task<HeatLayer> ReadLayer(HeatQuery q,CancellationToken ct,HeatRadar? shared=null)
    {
        await gate.WaitAsync(ct);
        try { return await Task.Run(()=>Compute(q,ct,shared),ct); }
        finally { gate.Release(); }
    }

    private HeatLayer Compute(HeatQuery q,CancellationToken ct,HeatRadar? shared)
    {
        bool lower=q.Filter.Lower;
        if (shared!=null) cachedRadar=(q.Map,lower,shared);
        else if (cachedRadar.Map!=q.Map || cachedRadar.Lower!=lower || cachedRadar.Radar==null)
            cachedRadar=(q.Map,lower,HeatRadar.Read(q.Map,lower));
        var radar=cachedRadar.Radar!;
        bool rate=q.Filter.TrackedOnly;
        if (last!=null && previous is {Bad:0} && q.Folder==last.Folder && last.Map==q.Map &&
            q.Filter==last.Filter && q.Entries.SequenceEqual(last.Entries))
            return previous;
        if (q.Folder != last?.Folder)
        {
            order.Clear();
            data.Clear();
            pointCount=0;
        }
        int ok=0,tracked=0,bad=0,rounds=0,trackedRounds=0;
        var frame=HeatMaps.Lookup(q.Map);
        HeatField? incremental=null;
        var additions=q.Entries;
        if (frame!=null && last!=null && previous is { Bad:0 } && q.Folder==last.Folder && last.Map==q.Map &&
            q.Filter==last.Filter && q.Entries.Length>last.Entries.Length)
        {
            var old=last.Entries.ToHashSet();
            // Changes to older games, replacements, or games falling out of a
            // recent window need a fresh sum. A strict superset is additive.
            if (old.IsSubsetOf(q.Entries))
            {
                additions=q.Entries.Where(m=>!old.Contains(m)).ToArray();
                incremental=previous.Field.Fork();
                ok=previous.Games;
                tracked=previous.Tracked;
                rounds=previous.Rounds;
                trackedRounds=previous.TrackedRounds;
            }
        }
        IEnumerable<(HeatEntry Entry, HeatPoint[] Points)> ReadAll(bool count)
        {
            foreach (var entry in additions)
            {
                ct.ThrowIfCancellationRequested();
                if (rate && !entry.Tracked) continue;
                HeatPoint[] points;
                try { points=Read(q.Folder,entry); }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                { if (count) bad++; continue; }
                yield return (entry,points);
            }
        }
        var field=incremental ?? new HeatField(frame ?? HeatMaps.Fit(ReadAll(false).SelectMany(x=>x.Points)));
        foreach (var (entry,points) in ReadAll(true))
        {
            field.Add(points,entry.Rate,q.Filter);
            ok++;
            rounds+=entry.Rounds;
            if (entry.Tracked) { tracked++; trackedRounds+=entry.Rounds; }
        }
        var value=new HeatLayer(radar,field,ok,tracked,bad,rounds,trackedRounds);
        last=q;
        return previous=value;
    }
}
