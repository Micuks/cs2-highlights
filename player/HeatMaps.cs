using CsHighlights.Heat;

namespace CsHighlights.Player;

// Match the CS2 overview in CS Demo Manager, in 1024-pixel image space.
// Thresholds are applied only on maps with distinct lower-floor radar images.
internal readonly record struct HeatMaps(double Left, double Top, double Scale, int? Split = null, bool Calibrated = true)
{
    public double Span => Scale * 1024;
    public double U(double x) => (x - Left) / Span;
    public double V(double y) => (Top - y) / Span;
    public bool Lower(int z) => Split is int cutoff && z < cutoff;

    internal static HeatMaps? Lookup(string key) => key switch
    {
        "cs_agency" => new(-2597,2079,4.1817436),
        "cs_assault" => new(4041,7838,4.6),
        "cs_italy" => new(-2647,2592,4.6),
        "cs_militia" => new(-1474,2296,4.5,25),
        "cs_office" => new(-1838,1858,4.1),
        "de_ancient" => new(-2953,2164,5),
        "de_anubis" => new(-2796,3328,5.22),
        "de_assembly" => new(1628,4512,2.84),
        "de_aztec" => new(-3200,2841,6),
        "de_basalt" => new(-2345,2391,4.37),
        "de_brewery" => new(-4122,4394,2.1820312),
        "de_cache" => new(-2000,3250,5.5),
        "de_canals" => new(-2496,1792,4),
        "de_cbble" => new(-3840,3072,6),
        "de_dogtown" => new(-1741,3295,2.0323243),
        "de_dust" => new(-2850,4073,6),
        "de_dust2" => new(-2476,3239,4.4),
        "de_edin" => new(-383,4420,4.803717),
        "de_golden" => new(-856,2399,4.506695),
        "de_grail" => new(-4395,4203,2.1756864),
        "de_inferno" => new(-2087,3870,4.9),
        "de_jura" => new(-2126,2389,2.504188),
        "de_memento" => new(-2111,2534,3.9720395),
        "de_mills" => new(-4810,-320,5.148437),
        "de_mirage" => new(-3230,1713,5),
        "de_nuke" => new(-3453,2887,7,-495),
        "de_overpass" => new(-4831,1781,5.2),
        "de_palacio" => new(-2443,1896,3.8676212),
        "de_palais" => new(-1353,2044,2.8003397,103),
        "de_rooftop" => new(-1847,2301,1.914732),
        "de_thera" => new(-85,2261,4.846961,-4),
        // The Train overview defines -50, although some older catalogs store 0.
        "de_train" => new(-2308,2078,4.082077,-50),
        "de_vertigo" => new(-3168,1762,4,11700),
        "de_whistle" => new(-1825,1104,2.8),
        _ => null
    };

    // Normalized bomb-site anchors from the CS2 overview files. Leave unknown
    // or overlapping floors unlabelled instead of placing an approximate site.
    internal static (string Label,double U,double V)[] Sites(string name, bool lower) => (name,lower) switch
    {
        ("de_dust2",false) => [("A",.80,.16),("B",.21,.12)],
        ("de_mirage",false) => [("A",.54,.76),("B",.23,.28)],
        ("de_ancient",false) => [("A",.31,.25),("B",.80,.40)],
        ("de_inferno",false) => [("A",.81,.69),("B",.49,.22)],
        ("de_overpass",false) => [("A",.55,.23),("B",.70,.31)],
        ("de_train",true) => [("A",.63,.49),("B",.52,.76)],
        ("de_nuke",false) => [("A",.58,.48)],
        ("de_nuke",true) => [("B",.58,.58)],
        ("de_vertigo",false) => [("A",.705,.585),("B",.222,.223)],
        ("de_cache",false) => [("A",.325,.26),("B",.345,.79)],
        _ => []
    };

    // Keep unknown/community maps useful without pretending a stock radar fits.
    internal static HeatMaps Fit(IEnumerable<HeatPoint> points)
    {
        int l = int.MaxValue, r = int.MinValue, t = int.MinValue, b = int.MaxValue;
        foreach (var p in points)
        {
            l = Math.Min(l, p.X);
            r = Math.Max(r, p.X);
            t = Math.Max(t, p.Y);
            b = Math.Min(b, p.Y);
        }
        double span = l > r ? 4096 : Math.Max(1400, Math.Max(r - l, t - b) * 1.09);
        return new((l + r - span) / 2, (t + b + span) / 2, span / 1024, null, false);
    }
}
