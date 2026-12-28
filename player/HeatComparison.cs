using CsHighlights.Heat;

namespace CsHighlights.Player;

internal readonly record struct HeatLocation(double U,double V);

// The two density grids have one scale. A signed difference has its own
// symmetric scale. Overlap is histogram intersection, in [0,1].
internal sealed record HeatComparison(double[] Mine, double[] Peer, double[] Delta,
    double SharedScale, double DeltaScale, double? Overlap, bool Comparable)
{
    internal static double Scale(double[] a, double[]? b=null)
    {
        double cutoff=Math.Max(a.Max(),b?.Max() ?? 0)*.002;
        var positive=(b==null ? a.AsEnumerable() : a.Concat(b)).Where(x=>x>cutoff).ToArray();
        if (positive.Length==0) return 0;
        Array.Sort(positive);
        return positive[(int)((positive.Length-1)*.995)];
    }

    // Use unsmoothed counts for inspection. The exposure prior is the same
    // 20 seconds of map-wide incidence used by the coloured frequency layer.
    internal static double? Local(HeatTotals near, HeatTotals total, HeatKind kind, bool perMinute)
    {
        if (perMinute)
            return near.Seconds<4 || total.Seconds<4 ? null :
                60 * (near.For(kind) + 20 * total.For(kind)/total.Seconds)/(near.Seconds + 20);
        return total.For(kind)>0 ? near.For(kind)/total.For(kind) : null;
    }

    // Pick separated local maxima, then check the direction against the
    // actual 128-unit disc. A smoothed peak can sit between two nearby rooms.
    internal HeatLocation[] Highlights(HeatField mine,HeatField other,HeatKind kind,bool rate,
        int direction,CancellationToken ct)
    {
        if (!Comparable || DeltaScale<=0) return [];
        const int n=HeatField.N;
        var peaks=new List<(double Strength,int Index)>();
        for (int i=0;i<Delta.Length;i++)
        {
            double s=direction*Delta[i];
            if (s<DeltaScale*.01 ||
                i%n!=0 && s<direction*Delta[i-1] || i%n!=n-1 && s<direction*Delta[i+1] ||
                i>=n && s<direction*Delta[i-n] || i<n*(n-1) && s<direction*Delta[i+n]) continue;
            peaks.Add((s,i));
        }
        double separation=2*HeatField.Radius/mine.Frame.Span;
        var selected=new List<HeatLocation>(3);
        foreach (var (_,i) in peaks.OrderByDescending(p=>p.Strength).Take(128))
        {
            ct.ThrowIfCancellationRequested();
            double u=(i%n+.5)/n,v=(i/n+.5)/n;
            if (selected.Any(p=>(p.U-u)*(p.U-u)+(p.V-v)*(p.V-v)<separation*separation)) continue;
            var a=Local(mine.Near(u,v),mine.Total,kind,rate);
            var b=Local(other.Near(u,v),other.Total,kind,rate);
            if (a.HasValue && b.HasValue && (a.Value-b.Value)*direction>=(rate?.005:.0005))
                selected.Add(new(u,v));
            if (selected.Count==3) break;
        }
        return selected.ToArray();
    }
}

internal sealed partial class HeatField
{
    // Hold bandwidth, radar domain and the grid fixed for both players to
    // avoid introducing "differences" by independently fitting two kernels.
    internal HeatComparison Compare(HeatField peer, HeatKind kind, bool[]? mask, bool rate, CancellationToken ct)
    {
        if (Frame!=peer.Frame || !Frame.Calibrated) throw new ArgumentException(nameof(peer));
        if (mask!=null && mask.Length!=N*N) throw new ArgumentException(nameof(mask));
        if (rate && kind is not (HeatKind.Kill or HeatKind.Death)) throw new ArgumentException(nameof(kind));
        ct.ThrowIfCancellationRequested();
        var domain=mask?.ToArray() ?? Enumerable.Repeat(true,N*N).ToArray();
        // If the radar hides a real sample, admit its centre before either
        // player is deposited. Swapping the two must give the same mesh.
        if (mask!=null)
        {
            foreach (var field in new[]{this,peer})
            foreach (var bin in field.bins)
            {
                ct.ThrowIfCancellationRequested();
                if (bin==null) continue;
                foreach (var p in bin)
                    if (p.Kind==kind || rate && p.Kind==HeatKind.Time)
                        domain[(int)(p.V*N)*N+(int)(p.U*N)]=true;
            }
        }
        var mesh=Mesh(domain);
        double sigma=Math.Clamp((kind==HeatKind.Time ? 56 : 92)*N/Frame.Span,1.15,9);
        int steps=(int)Math.Round(sigma*sigma/(2*Flux));
        double[] Smooth(HeatField field, HeatKind layer)
        {
            double total=field.Total.For(layer);
            if (total<=0) return new double[N*N];
            var g=field.Deposit(layer,domain,ct);
            if (!rate) foreach(var c in mesh) g[c.I]/=total;
            return Diffuse(g,mesh,steps,ct);
        }

        var mine=Smooth(this,kind);
        var other=Smooth(peer,kind);
        var delta=new double[N*N];
        bool valid=Total.For(kind)>0 && peer.Total.For(kind)>0;
        double? overlap=null;
        if (rate)
        {
            // Compare rates only on common exposure. A blank area outside
            // the other player's route cannot be scored as a zero rate.
            var t1=Smooth(this,HeatKind.Time);
            var t2=Smooth(peer,HeatKind.Time);
            double area=2*Math.PI*sigma*sigma;
            double prior1=20*Total.For(kind)/Math.Max(1,Total.Seconds);
            double prior2=20*peer.Total.For(kind)/Math.Max(1,peer.Total.Seconds);
            valid=false;
            foreach (var c in mesh)
            {
                int i=c.I;
                double a=t1[i]*area,b=t2[i]*area;
                if (a<4 || b<4 || Math.Max(mine[i],other[i])*area<.045)
                {
                    mine[i]=other[i]=0;
                    continue;
                }
                valid=true;
                mine[i]=60*(mine[i]*area+prior1)/(a+20);
                other[i]=60*(other[i]*area+prior2)/(b+20);
            }
        }
        if (valid)
        {
            double intersection=0;
            foreach (var c in mesh)
            {
                int i=c.I;
                double difference=mine[i]-other[i];
                delta[i]=Math.Abs(difference)<1e-14 ? 0 : difference;
                intersection+=Math.Min(mine[i],other[i]);
            }
            if (!rate) overlap=Math.Clamp(intersection,0,1);
        }
        ct.ThrowIfCancellationRequested();
        return new(mine,other,delta,HeatComparison.Scale(mine,other),
            HeatComparison.Scale(Array.ConvertAll(delta,Math.Abs)),overlap,valid);
    }
}
