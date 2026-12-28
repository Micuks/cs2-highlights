using CsHighlights.Heat;
using CsHighlights.Player;

int count=0;
void Assert(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    count++;
}
var dust=HeatMaps.Lookup("de_dust2")!.Value;
var nuke=HeatMaps.Lookup("de_nuke")!.Value;
Assert(dust.U(-2476)==0 && dust.V(3239)==0 && Math.Abs(dust.U(-2476+512*4.4)-.5)<1e-10,"world to radar");
Assert(!dust.Lower(-5) && nuke.Lower(-496) && !nuke.Lower(-495),"floor boundary");
HeatPoint[] rows=[
    new(HeatKind.Kill,2,0,241,402,30,1),new(HeatKind.Kill,3,0,500,320,-510,1),
    new(HeatKind.Death,2,1,243,420,55,1),new(HeatKind.Target,2,0,971,1,10,1),
    new(HeatKind.Time,2,0,240,400,25,512),new(HeatKind.Time,3,1,576,200,-680,96),
    new(HeatKind.Death,3,1,65000,420,12,1)
];
var both=new HeatField(dust);
both.Add(rows,64,new(0,-1,false,false));
Assert(both.Total == new HeatTotals(2,1,9.5,1) && both.Outside == 1,"totals");
Assert(both.Near(dust.U(241),dust.V(402))==new HeatTotals(1,1,8,0),"128 unit neighbourhood");
var lower=new HeatField(nuke);
lower.Add(rows,64,new(3,-1,true,false));
Assert(lower.Total==new HeatTotals(1,0,1.5,0),"lower floor");
var upper=new HeatField(nuke);
upper.Add(rows,64,new(2,0,false,true));
Assert(upper.Total==new HeatTotals(1,0,8,1),"phase + side");
Assert(lower.OtherFloor(HeatKind.Death)==0 && lower.OtherFloor(HeatKind.Time)==0,"opposite floor and bounds");
var train=HeatMaps.Lookup("de_train")!.Value;
Assert(train.Lower(-51) && !train.Lower(-50) && !train.Lower(-20),"train elevation");
var sum=both.Fork();
sum.Add(rows,128,new(0,-1,false,false));
Assert(sum.Total==new HeatTotals(4,2,14.25,2) && both.Total==new HeatTotals(2,1,9.5,1),"independent incremental update");
Assert(sum.Near(dust.U(241),dust.V(402))==new HeatTotals(2,2,12,0),"exact local incremental sum");
Assert(sum.Events(HeatKind.Time).Count()==2 && sum.Events(HeatKind.Kill).Count()==4,"repeated-coordinate memory");
var unconstrained=HeatMaps.Fit(rows);
Assert(!unconstrained.Calibrated && rows.All(p=>unconstrained.U(p.X) is >0 and <1 && unconstrained.V(p.Y) is >0 and <1),"relative custom");
foreach(var kind in Enum.GetValues<HeatKind>())
{
    var density=both.Density(kind,null,false,default);
    Assert(density.All(x=>x>=0 && double.IsFinite(x)) && Math.Abs(density.Sum()-both.Total.For(kind))<1e-7,"mass");
}
var rate=both.Density(HeatKind.Kill,null,true,default);
Assert(rate.All(double.IsFinite) && rate.Max()>0 && lower.Density(HeatKind.Kill,null,true,default).Max()==0,"exposure");
const int n=HeatField.N;
var wall=Enumerable.Range(0,n*n).Select(i=>i%n!=125).ToArray();
var frame=new HeatMaps(0,1024,1);
var first=new HeatField(frame);
first.Add([new(HeatKind.Kill,2,1,499,540,0,1),new(HeatKind.Kill,2,1,0,1024,3,1)],64,new(0,-1,false,false));
var layer=first.Density(HeatKind.Kill,wall,false,default);
Assert(Math.Abs(layer.Sum()-2)<1e-7 && layer.Where((_,i)=>i%n>125).All(x=>x==0),"no flux");
using var stop = new CancellationTokenSource();
stop.Cancel();
try { both.Density(HeatKind.Kill,null,false,stop.Token); Assert(false,"cancellation"); }
catch(OperationCanceledException) { Assert(true,"cancelled"); }

var same=new HeatField(dust);
for(int i=0;i<10;i++) same.Add(rows,64,new(0,-1,false,false));
var mask=wall.ToArray();
foreach (var kind in Enum.GetValues<HeatKind>())
{
    var matched=both.Compare(same,kind,mask,false,default);
    Assert(matched.Comparable && matched.Overlap is >.999999999 && matched.DeltaScale==0 &&
           matched.Delta.All(d=>d==0),"sample size invariance "+kind);
    Assert(Math.Abs(matched.Mine.Sum()-1)<1e-10 && Math.Abs(matched.Peer.Sum()-1)<1e-10,"unit mass "+kind);
}
Assert(mask.SequenceEqual(wall),"read only mask");
var opposite=new HeatField(frame);
opposite.Add([new(HeatKind.Kill,2,1,532,532,0,1)],64,new(0,-1,false,false));
var ab=first.Compare(opposite,HeatKind.Kill,wall,false,default);
var ba=opposite.Compare(first,HeatKind.Kill,wall,false,default);
Assert(ab.Overlap==0 && ab.DeltaScale>0 && ab.SharedScale==ba.SharedScale,"shared scale and disjoint");
Assert(ab.Mine.SequenceEqual(ba.Peer) && ab.Delta.Zip(ba.Delta).All(v=>v.First==-v.Second),"symmetric signs");
Assert(ab.Delta.Any(x=>x>0) && ab.Delta.Any(x=>x<0),"both directions");
var far=new HeatField(dust);
far.Add([new(HeatKind.Kill,3,0,-1650,2000,37,1),new(HeatKind.Time,3,0,-1650,2000,37,2560)],64,new(0,-1,false,false));
var vs=both.Compare(far,HeatKind.Kill,null,false,default);
var mine=vs.Highlights(both,far,HeatKind.Kill,false,1,default);
var theirs=vs.Highlights(both,far,HeatKind.Kill,false,-1,default);
Assert(mine.Length>0 && theirs.Length>0 && mine.All(p=>both.Near(p.U,p.V).Kills>0) &&
       theirs.All(p=>far.Near(p.U,p.V).Kills>0),"jump to real differences");
var nonoverlap=both.Compare(far,HeatKind.Kill,null,true,default);
Assert(!nonoverlap.Comparable && nonoverlap.Overlap==null && nonoverlap.SharedScale==0,"no joint exposure");
var identical=both.Compare(both,HeatKind.Kill,null,true,default);
Assert(identical.Comparable && identical.SharedScale>0 && identical.Overlap==null && identical.DeltaScale==0,"rate identity");
var noSamples=both.Compare(new HeatField(dust),HeatKind.Death,null,false,default);
Assert(!noSamples.Comparable && noSamples.Overlap==null && noSamples.SharedScale>0 && noSamples.DeltaScale==0,
    "unobserved is not zero");
Assert(HeatComparison.Local(both.Total,both.Total,HeatKind.Kill,false)==1 &&
       HeatComparison.Local(default,both.Total,HeatKind.Kill,true)==null &&
       HeatComparison.Local(default,default,HeatKind.Time,false)==null,"local eligibility");
try { both.Compare(lower,HeatKind.Death,null,false,default); Assert(false,"maps"); }
catch(ArgumentException) { Assert(true,"different maps rejected"); }
try { both.Compare(same,HeatKind.Time,null,false,stop.Token); Assert(false,"cancel"); }
catch(OperationCanceledException) { Assert(true,"comparison cancelled"); }
var tmp=Directory.CreateTempSubdirectory();
try
{
    var e=new HeatEntry(new string('A',64),new string('B',64),"de_dust2","test",
        new DateTimeOffset(2025,6,1,0,0,0,TimeSpan.Zero),64,20,2,1,17);
    ProBook Book(params ProProfile[] profiles)
    {
        File.WriteAllBytes(Path.Combine(tmp.FullName,ProBook.FileName),System.Text.Json.JsonSerializer
            .SerializeToUtf8Bytes(new ProBook(1,profiles),HeatData.Json));
        return ProBook.Load(tmp.FullName);
    }
    Assert(ProBook.Load(tmp.FullName).Players.Length==0,"optional references");
    var valid=new ProProfile("player_1",[e]);
    Assert(Book(valid).Players[0].ForMap("de_dust2").Length==1,"valid catalog");
    var ladder=e with { Id=new string('C',64), Blob=new string('D',64), Source="FACEIT 5v5" };
    var mixed=Book(new ProProfile("player_1",[e,ladder])).Players[0];
    Assert(mixed.ForPool(true).Matches.SequenceEqual([ladder]) &&
           mixed.ForPool(false).Matches.SequenceEqual([e]) &&
           valid.ForPool(true).Matches.Length==0,"never mix ranked and tournament matches");
    var edition=new ProEdition(2025,["top","player_1","third","fourth","fifth"],
        new DateTimeOffset(2026,12,20,0,0,0,TimeSpan.Zero),1);
    var yearly=new ProBook(1,[valid with { Name="original" },valid],edition);
    ProBook Parse(ProBook value)=>ProBook.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value,HeatData.Json));
    Assert(Parse(yearly).Ordered().Select(p=>p.Name).SequenceEqual(
        ["top","player_1","third","fourth","fifth","original"]),"annual players and remaining profiles");
    Assert(Parse(yearly).Rank("PLAYER_1")==2 && Parse(yearly).Ordered().First().Matches.Length==0,
        "case insensitive rank and no invented maps");
    foreach(var invalid in new[] {edition with {Year=2027},edition with {Sequence=0},
        edition with {Top5=["top","second"]},edition with {Top5=["top","TOP","c","d","e"]}})
    {
        try { Parse(yearly with {Edition=invalid}); Assert(false,"invalid edition"); }
        catch(InvalidDataException){ Assert(true,"rejected invalid metadata"); }
    }
    void Reject(params ProProfile[] profiles)
    {
        try { Book(profiles); Assert(false,"invalid pro data"); }
        catch (InvalidDataException){ Assert(true,"rejected unsafe pro data"); }
    }
    Reject(valid,valid);
    Reject(valid with { Name="../owner" });
    Reject(valid with { Matches=[e,e] });
    Reject(valid with { Matches=[e with { Ticks=0 }] });
    Reject(valid with { Matches=[e with { Report=e.Blob }] });
    Reject(valid with { Matches=[e with { Blob="../../x" }] });
}
finally { tmp.Delete(true); }
Console.WriteLine($"OK: {count} map, rate, KDE, comparison, integrity and navigation checks");
