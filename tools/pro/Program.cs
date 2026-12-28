using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CsHighlights.Heat;
using CsHighlights.History;

if (args is ["--verify", var directory])
{
    var catalog=ProBook.Load(directory);
    if (catalog.Players.Length==0) throw new InvalidDataException("Missing catalog");
    foreach (var entry in catalog.Players.SelectMany(p=>p.Matches)) _=HeatData.Read(directory,entry);
    Console.WriteLine($"Verified {catalog.Players.Length} players and {catalog.Players.Sum(p=>p.Matches.Length)} layers");
    return 0;
}
if (args.Length!=3)
{
    Console.Error.WriteLine("Usage: BuildReferences <sources.json> <validated-parses> <new-pack-directory>");
    return 2;
}
string root=Path.GetFullPath(args[1]), dest=Path.GetFullPath(args[2]);
T Load<T>(string path,int limit) where T:class => JsonSerializer.Deserialize<T>(
    HeatData.ReadSmall(Path.GetFullPath(path),limit),HeatData.Json) ?? throw new InvalidDataException(path);
void Check(bool condition,string why)
{
    if (!condition) throw new InvalidDataException(why);
}
var sources=Load<Sources>(args[0],4<<20);
Check(sources.Version==1 && sources.Players.Length>0 && sources.Maps.Length>0,"Empty input");
var allowed=sources.Players.ToDictionary(x=>x.Name,x=>x.Teams.ToHashSet(StringComparer.OrdinalIgnoreCase));
var entries=allowed.Keys.ToDictionary(k=>k,_=>new List<HeatEntry>());
var maps=new HashSet<string>();
var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var hashes=new HashSet<string>();
Check(!Path.Exists(dest),"Choose a new directory");
var parent=Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
HeatData.DirectoryCheck(parent.FullName);
// Keep staging on the destination volume for the final atomic rename.
string stage=Directory.CreateDirectory(dest+"-"+Guid.NewGuid().ToString("N")).FullName;
try
{
    foreach (var map in sources.Maps)
    {
        string key=map.Id+"-"+map.Map;
        bool ladder=map.Event==ProProfile.Ladder;
        string identity=ladder ? @"\A1-[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}\z" : @"\A[0-9]{7}\z";
        Check(Regex.IsMatch(map.Id,identity) && HeatData.SafeMap(map.Map) && maps.Add(key) &&
              HeatData.Digest(map.Sha256.ToUpperInvariant()) && hashes.Add(map.Sha256.ToUpperInvariant()),"source "+key);
        var date=DateTimeOffset.ParseExact(map.Date ?? map.Month+"-01","yyyy-MM-dd",CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal);
        Check(date.ToString("yyyy-MM",CultureInfo.InvariantCulture)==map.Month,"date "+key);
        var data=Load<Match>(Path.Combine(root,key+".json"),32<<20);
        Check(data.Score.Length==2 && data.Roster==10 && data.Players.Length is >0 and <=10 &&
              data.Players.Select(p=>p.Key).ToHashSet().SetEquals(map.Players) &&
              data.Players.Length==map.Players.Length && map.Players.Distinct().Count()==map.Players.Length,
              "roster "+key);
        int hi=data.Score.Max(),lo=data.Score.Min();
        Check(map.Score.SequenceEqual([lo,hi]) &&
              (hi==13 && lo is >=0 and <=11 || hi>=16 && (hi-13)%3==0 && hi-lo is >=2 and <=4),"score "+key);
        var checksum=data.Players[0].Replay.Id;
        Check(!string.IsNullOrWhiteSpace(checksum) && seen.Add(checksum),"duplicate "+key);
        foreach (var player in data.Players)
        {
            string who=player.Key;
            Check(allowed[who].Contains(player.Team.Trim()),"team "+who+" "+key);
            var r=player.Replay;
            Check(!ladder || r.Source=="faceit","platform "+key);
            int rounds=hi+lo;
            Check(r.Map==map.Map && r.Found && r.Rate==64 && r.Id==checksum && rounds==r.Rounds.Length &&
                  r.Samples.Select(p=>p[0]).Distinct().Count()>=rounds-1 &&
                  r.Events.All(e=>e[0]>=1 && e[0]<=rounds && e[2] is 2 or 3 && e[3] is 0 or 1 or 3) &&
                  r.Samples.All(e=>e[0]>=1 && e[0]<=rounds && e[2] is 2 or 3),"alignment "+who+" "+key);
            int prev=0;
            for (int i=0;i<rounds;i++)
            {
                int[] w=r.Rounds[i];
                Check(w.Length==3 && w[0]==i+1 && w[1]>prev && w[2]>w[1] && w[2]<=r.End,"timeline "+key);
                prev=w[2];
            }
            // The index on the capture PC calls this very same integration.
            // Only change ordering for deterministic compression.
            var points=r.Points(()=>{}).OrderBy(p=>p.Kind).ThenBy(p=>p.Side).ThenBy(p=>p.Phase)
                .ThenBy(p=>p.X).ThenBy(p=>p.Y).ThenBy(p=>p.Z).ToArray();
            int kills=points.Count(p=>p.Kind==HeatKind.Kill);
            int deaths=points.Count(p=>p.Kind==HeatKind.Death);
            int ticks=points.Where(p=>p.Kind==HeatKind.Time).Sum(p=>p.Weight);
            Check(kills==r.Kills.Count(k=>k.Valid) && kills==points.Count(p=>p.Kind==HeatKind.Target) &&
                  deaths==r.Events.Count(e=>e[3]==1) && ticks>0,"events "+who+" "+key);
            byte[] bytes=HeatData.Encode(points,CompressionLevel.Optimal);
            string blob=Convert.ToHexString(SHA256.HashData(bytes));
            string id=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("pro-v1/"+key)));
            var item=new HeatEntry(id,blob,map.Map,map.Event,date,r.Rate,rounds,kills,deaths,ticks);
            File.WriteAllBytes(Path.Combine(stage,blob+".br"),bytes);
            entries[who].Add(item);
        }
    }
    var book=new ProBook(1,sources.Players.Select(p=>new ProProfile(p.Name,entries[p.Name]
        .OrderByDescending(m=>m.Date).ThenBy(m=>m.Id,StringComparer.Ordinal).ToArray())).ToArray());
    File.WriteAllBytes(Path.Combine(stage,ProBook.FileName),JsonSerializer.SerializeToUtf8Bytes(book,HeatData.Json));
    var verified=ProBook.Load(stage);
    foreach (var player in verified.Players)
    {
        foreach (var item in player.Matches) _=HeatData.Read(stage,item);
        Console.WriteLine($"{player.Name,-12} {player.Matches.Length,3} maps    "+
            $"{player.Matches.Sum(e=>e.Kills)} K  {player.Matches.Sum(e=>e.Deaths)} D   "+
            $"{player.Matches.Sum(e=>e.Seconds)/3600:0.00} h");
    }
    File.Copy(args[0],Path.Combine(stage,"sources.json"));
    Console.WriteLine($"Verified {maps.Count} unique competition maps and {entries.Values.Sum(x=>x.Count)} player maps");
    Directory.Move(stage,dest);
    return 0;
}
finally
{
    if (Directory.Exists(stage)) Directory.Delete(stage,true);
}

internal sealed record Sources(int Version,Profile[] Players,Sample[] Maps);
internal sealed record Profile(string Name,string[] Teams);
internal sealed record Sample(string Id,string Map,string Month,string Event,string Sha256,int[] Score,string[] Players,
    string? Date=null);
internal sealed record Match(int[] Score,int Roster,Selection[] Players);
internal sealed record Selection(string Key,string Team,SpatialReplay Replay);
