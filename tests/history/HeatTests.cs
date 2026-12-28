using CsHighlights.Heat;
using CsHighlights.History;

internal static class HeatTests
{
    static void Noop() { }
    internal static void Run(Action<bool> check)
    {
        var replay = new SpatialReplay("gameid","de_dust2","perfectworld",64,12500,true,[],
            [[1,100,300],[2,400,5100],[3,-1,8000]],
            [[1,130,2,0,223,420,2],[1,130,2,3,450,80,33],[1,119,2,1,460,89,33],
             [2,4250,3,0,100,200,30],[3,6800,3,1,12,34,56],[4,6900,3,1,12,34,56]],
            [[1,92,2,11,11,1],[1,100,2,20,20,1],[1,108,2,10,20,1],[1,116,2,22,22,1],
             [1,124,2,22,22,1],[2,2316,3,13,14,42],[2,4236,3,6,7,18],
             [2,5098,3,108,210,33],[3,6780,3,123,412,44]]);
        var rows = replay.Points(Noop);
        check(rows.Count(p => p.Kind == HeatKind.Kill) == 2);
        check(rows.Single(p => p.Kind == HeatKind.Target).X == 450);
        check(rows.Count(p => p.Kind == HeatKind.Death && p.Phase == 3) == 1);
        int Ticks(byte side, int phase = -1) => rows.Where(p => p.Kind == HeatKind.Time &&
            p.Side == side && (phase == -1 || p.Phase == phase)).Sum(p => p.Weight);
        check(Ticks(2) == 19 && Ticks(3) == 18);
        check(Ticks(3,0) == 4 && Ticks(3,1) == 8 && Ticks(3,2) == 6);
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string owner = Store.Hash("user"), report = Store.Hash("match");
            var ledger = new HeatLedger(root, owner);
            var time = DateTimeOffset.UtcNow;
            var archive = replay with { Samples = [], Date = time };
            string path = Path.Combine(ledger.Folder,"csdm-history.json");
            EditQueue.AtomicJson(path, new HeatLedger.Archive(owner, [archive, archive]));
            ledger.AddArchive(Noop);
            check(ledger.Count == 1 && ledger.Known(replay.Id,false) && !ledger.Known(replay.Id,true));
            var row = ledger.Record(replay, time, report, Noop)!;
            ledger.Publish();
            var index = HeatData.Load(ledger.Folder);
            check(index.Matches.Single() == row && row.Kills == 2 && row.Deaths == 2 && row.Ticks == 37);
            check(HeatData.Read(ledger.Folder,row).SequenceEqual(rows));
            var repeat = new HeatLedger(root, owner);
            check(repeat.Record(archive, time, null, Noop) == row && repeat.Record(replay, time, report, Noop) == row);
            repeat.Publish();
            check(HeatData.Load(ledger.Folder).Updated == index.Updated);
            check(!new HeatLedger(root,Store.Hash("other")).Known(replay.Id,false));
            try { repeat.Record(replay,time,Store.Hash("different"),Noop); check(false); }
            catch (InvalidDataException) { check(true); }
            try { repeat.Record(replay with { Id = "somethingelse" },time,report,Noop); check(false); }
            catch (InvalidDataException) { check(true); }
            check(repeat.Count==1);
            var blob = Path.Combine(ledger.Folder,row.Blob+".br");
            File.WriteAllBytes(blob,[1,2,3]);
            try { HeatData.Read(ledger.Folder,row); check(false); } catch (InvalidDataException) { check(true); }
            check(!repeat.Known(replay.Id,true));
            check(repeat.Record(replay, time, null, Noop) == row);
            repeat.Publish();
            check(HeatData.Read(ledger.Folder,row).SequenceEqual(rows) &&
                Directory.EnumerateFiles(ledger.Folder,"*.damaged").Count()==1);
            var bytes=File.ReadAllBytes(blob);
            bytes[0]^=1;
            File.WriteAllBytes(blob,bytes);
            File.SetLastWriteTimeUtc(blob,DateTime.UtcNow.AddHours(-1));
            check(!new HeatLedger(root,owner).Known(replay.Id,true));
            check(repeat.Record(replay,time,report,Noop)==row);
            repeat.Publish();
            File.Delete(blob);
            check(!repeat.Known(replay.Id,true));
            check(repeat.Record(replay, time, report, Noop) == row && repeat.Known(replay.Id,true));
            var fromArchive = new HeatLedger(root,Store.Hash("archived"));
            EditQueue.AtomicJson(Path.Combine(fromArchive.Folder,"csdm-history.json"),
                new HeatLedger.Archive(Store.Hash("archived"),[archive]));
            fromArchive.AddArchive(Noop);
            File.Delete(Directory.EnumerateFiles(fromArchive.Folder,"*.br").Single());
            fromArchive.AddArchive(Noop);
            check(fromArchive.Known(replay.Id,false) && fromArchive.Count==1);
        }
        finally { Directory.Delete(root, true); }
    }
}
