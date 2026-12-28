using CsHighlights.Heat;

namespace CsHighlights.Player;

internal readonly record struct HeatFilter(int Side, int Phase, bool Lower, bool TrackedOnly);
internal readonly record struct HeatSpot(double U, double V, double Weight, HeatKind Kind);
internal readonly record struct HeatTotals(int Kills, int Deaths, double Seconds, int Targets)
{
    public double For(HeatKind k) => k switch
    {
        HeatKind.Kill => Kills, HeatKind.Death => Deaths, HeatKind.Time => Seconds, _ => Targets
    };
}

// Raw counts and elapsed times stay separate from the smoothed display layer.
// Buckets make pointer queries proportional to nearby events, even at high DPI.
internal sealed partial class HeatField(HeatMaps frame)
{
    internal const int N = 256;
    internal const double Radius = 128;
    private const int Buckets = 32;
    private readonly List<HeatSpot>?[] bins = new List<HeatSpot>?[Buckets * Buckets];
    private readonly Dictionary<(int X, int Y),int> visited=[];
    private readonly double[] totals = new double[4];
    private readonly double[] otherFloor = new double[4];
    internal readonly HeatMaps Frame = frame;
    public int Outside { get; private set; }
    public HeatTotals Total => new((int)totals[0], (int)totals[1], totals[2], (int)totals[3]);
    public double OtherFloor(HeatKind kind) => otherFloor[(int)kind];
    private static int Bin(double x) => Math.Clamp((int)(x * Buckets), 0, Buckets - 1);

    // Copy an immutable front buffer before adding just the newly indexed
    // matches. Mouse inspection can continue on the old view in the meantime.
    public HeatField Fork()
    {
        var copy = new HeatField(Frame) { Outside=Outside };
        totals.CopyTo(copy.totals,0);
        otherFloor.CopyTo(copy.otherFloor,0);
        for (int i=0;i<bins.Length;i++)
            if (bins[i] is { } rows) copy.bins[i]=new(rows);
        foreach (var pair in visited) copy.visited.Add(pair.Key,pair.Value);
        return copy;
    }

    internal void Add(ReadOnlySpan<HeatPoint> points, int rate, HeatFilter filter)
    {
        foreach (var p in points)
        {
            if ((filter.Side != 0 && p.Side != filter.Side) || (filter.Phase != -1 && p.Phase != filter.Phase)) continue;
            double u = Frame.U(p.X), v = Frame.V(p.Y);
            if (u < 0 || v < 0 || u >= 1 || v >= 1) { Outside++; continue; }
            double weight = p.Kind == HeatKind.Time ? p.Weight / (double)rate : p.Weight;
            if (Frame.Lower(p.Z) != filter.Lower) { otherFloor[(int)p.Kind]+=weight; continue; }
            totals[(int)p.Kind] += weight;
            var bin = bins[Bin(v) * Buckets + Bin(u)] ??= [];
            // Repeated visits at the same coordinates need a single entry,
            // independent of the number of games. Preserve each distinct shot.
            if (p.Kind == HeatKind.Time)
            {
                if (visited.TryGetValue((p.X,p.Y),out int index))
                {
                    bin[index]=bin[index] with { Weight=bin[index].Weight+weight };
                    continue;
                }
                visited.Add((p.X,p.Y),bin.Count);
            }
            bin.Add(new(u, v, weight, p.Kind));
        }
    }

    internal HeatTotals Near(double u, double v)
    {
        double d = Radius / Frame.Span;
        Span<double> amounts = stackalloc double[4];
        amounts.Clear();
        for (int y = Bin(v-d); y <= Bin(v+d); y++)
        for (int x = Bin(u-d); x <= Bin(u+d); x++)
        {
            var b = bins[y*Buckets+x];
            if (b == null) continue;
            foreach (var p in b)
                if ((p.U-u)*(p.U-u)+(p.V-v)*(p.V-v) <= d*d) amounts[(int)p.Kind] += p.Weight;
        }
        return new((int)amounts[0],(int)amounts[1],amounts[2],(int)amounts[3]);
    }

    public IEnumerable<HeatSpot> Events(HeatKind kind)
    {
        foreach (var b in bins)
            if (b != null) foreach (var p in b) if (p.Kind == kind) yield return p;
    }

    // Bilinear splatting keeps a moving sample continuous across cell edges.
    // Re-normalize at a boundary. Allow a real sample hidden by radar artwork
    // to occupy its own cell without opening a gap through an entire wall.
    private double[] Deposit(HeatKind kind, bool[] domain, CancellationToken token)
    {
        var grid = new double[N * N];
        Span<int> indices = stackalloc int[4];
        Span<double> weights = stackalloc double[4];
        foreach (var b in bins)
        {
            token.ThrowIfCancellationRequested();
            if (b == null) continue;
            foreach (var p in b)
            {
                if (p.Kind != kind) continue;
                double x = p.U * N - .5, y = p.V * N - .5;
                int i = (int)Math.Floor(x), j = (int)Math.Floor(y);
                double dx = x-i, dy = y-j, sum = 0;
                int count = 0;
                for (int k = 0; k < 4; k++)
                {
                    int a = i + (k&1), c = j + (k>>1);
                    if ((uint)a >= N || (uint)c >= N || !domain[c*N+a]) continue;
                    double w = ((k&1) == 0 ? 1-dx : dx) * (k < 2 ? 1-dy : dy);
                    indices[count] = c*N+a;
                    weights[count++] = w;
                    sum += w;
                }
                if (sum <= 1e-9)
                {
                    int idx = (int)(p.V*N)*N + (int)(p.U*N);
                    domain[idx] = true;
                    grid[idx] += p.Weight;
                }
                else for (int k = 0; k < count; k++) grid[indices[k]] += weights[k] / sum * p.Weight;
            }
        }
        return grid;
    }

    // A reflected discrete heat equation on the radar silhouette. A blocked
    // neighbour points back to the centre (zero normal flux). Symmetric
    // stencil, positive coefficients and no leaking across disconnected rooms.
    private readonly record struct Cell(int I, int L, int R, int U, int D);
    private static Cell[] Mesh(bool[] mask)
    {
        var cells = new Cell[mask.Count(x => x)];
        int n = 0;
        for (int i = 0; i < N*N; i++)
        {
            if (!mask[i]) continue;
            cells[n++] = new(i,
                i%N != 0 && mask[i-1] ? i-1 : i, i%N != N-1 && mask[i+1] ? i+1 : i,
                i >= N && mask[i-N] ? i-N : i, i < N*(N-1) && mask[i+N] ? i+N : i);
        }
        return cells;
    }

    private const double Flux = .22;
    private static double[] Diffuse(double[] input, Cell[] mesh, int iterations, CancellationToken ct)
    {
        var other = new double[N*N];
        for (int pass = 0; pass < iterations; pass++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (ref readonly var c in mesh.AsSpan())
                other[c.I] = (1 - 4*Flux)*input[c.I] + Flux*(input[c.L]+input[c.R]+input[c.U]+input[c.D]);
            (input, other) = (other, input);
        }
        return input;
    }

    internal double[] Density(HeatKind kind, bool[]? mask, bool perMinute, CancellationToken ct)
    {
        if (mask != null && mask.Length != N*N) throw new ArgumentException(nameof(mask));
        if (perMinute && kind is not (HeatKind.Kill or HeatKind.Death)) throw new ArgumentException(nameof(kind));
        ct.ThrowIfCancellationRequested();
        if (Total.For(kind) == 0) return new double[N*N];
        var domain = mask?.ToArray() ?? Enumerable.Repeat(true, N*N).ToArray();
        var raw = Deposit(kind, domain, ct);
        double Pxs(double units) => Math.Clamp(units*N/Frame.Span, 1.15, 9);
        int Steps(double width) => (int)Math.Round(width*width/(2*Flux));
        if (perMinute)
        {
            // Same kernel for numerator and exposure. Use 20 seconds at the
            // map-wide rate as a stabilizing prior for low-exposure positions.
            var dwell = Deposit(HeatKind.Time, domain, ct);
            var joint = Mesh(domain);
            double width = Pxs(92), area = 2 * Math.PI * width * width;
            var count = Diffuse(raw, joint, Steps(width), ct);
            var seconds = Diffuse(dwell, joint, Steps(width), ct);
            double prior = 20 * Total.For(kind) / Math.Max(1, Total.Seconds);
            foreach (var c in joint)
            {
                double t = seconds[c.I]*area;
                count[c.I] = t < 4 || count[c.I]*area < .045 ? 0 : 60 * (count[c.I]*area + prior)/(t + 20);
            }
            return count;
        }

        // Sample-point adaptive KDE. Compute the geometric mean of the pilot
        // density weighted by events (or elapsed seconds), then apply the
        // square-root bandwidth rule. Split between adjacent variance levels
        // continuously. The heat semigroup lets all bands share the same passes.
        var mesh = Mesh(domain);
        double h = Pxs(kind == HeatKind.Time ? 47 : 76);
        var pilot = Diffuse((double[])raw.Clone(), mesh, Steps(h), ct);
        double logs = 0;
        foreach (var c in mesh)
            if (raw[c.I] > 0) logs += raw[c.I] * Math.Log(Math.Max(pilot[c.I],1e-20));
        double mean = Math.Exp(logs / Total.For(kind));
        double[] bands = [.6, 1, 1.52];
        var mass = bands.Select(_ => new double[N*N]).ToArray();
        foreach (var c in mesh)
        {
            int i = c.I;
            if (raw[i] <= 0) continue;
            double ratio = mean / Math.Max(pilot[i],1e-20);
            int a = ratio < 1 ? 0 : 1;
            double low = bands[a]*bands[a], high = bands[a+1]*bands[a+1];
            double f = Math.Clamp((ratio - low) / (high - low), 0, 1);
            mass[a][i] = raw[i]*(1-f);
            mass[a+1][i] = raw[i]*f;
        }
        var layer = mass[2];
        for (int b = 2; b >= 0; b--)
        {
            if (b < 2) foreach (var c in mesh) layer[c.I] += mass[b][c.I];
            int delta = Steps(h*bands[b]) - (b == 0 ? 0 : Steps(h*bands[b-1]));
            layer = Diffuse(layer, mesh, delta, ct);
        }
        return layer;
    }
}
