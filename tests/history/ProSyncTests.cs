using CsHighlights.Heat;
using CsHighlights.History;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

internal static class ProSyncTests
{
    private sealed class Feed : HttpMessageHandler
    {
        internal byte[] Catalog = [];
        internal readonly Dictionary<string,byte[]> Layers = [];
        internal int Downloads, Requests;
        internal bool Offline, WrongTag;
        internal string? Block;
        internal TaskCompletionSource TokenSeen = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Requests++;
            if (Offline) throw new HttpRequestException();
            if (req.Method != HttpMethod.Get || req.Content != null || req.RequestUri!.Query.Length != 0)
                throw new InvalidOperationException();
            var name = Path.GetFileName(req.RequestUri.AbsolutePath);
            if (name == Block)
            {
                TokenSeen.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            if (name == "catalog.json")
            {
                string tag = "\"" + Convert.ToHexString(SHA256.HashData(Catalog)) + "\"";
                bool same = req.Headers.IfNoneMatch.Any(x => x.Tag == tag);
                var res = new HttpResponseMessage(same ? HttpStatusCode.NotModified : HttpStatusCode.OK);
                if (!same) res.Content = new ByteArrayContent(Catalog);
                res.Headers.ETag = new(WrongTag ? "\"old\"" : tag);
                return res;
            }
            Downloads++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Layers[name]) };
        }
    }

    internal static void Run(Action<bool> check)
    {
        var temp = Directory.CreateTempSubdirectory();
        string folder = temp.FullName;
        string catalog = Path.Combine(folder, ProBook.FileName);
        var time = DateTimeOffset.UtcNow;
        try
        {
            var handler = new Feed();
            using var client = new HttpClient(handler) { BaseAddress = new Uri("https://localhost/v1/") };
            HeatEntry Make(int number)
            {
                var data = HeatData.Encode([new(HeatKind.Time, 2, 0, 1, number, 3, 64)]);
                string digest = Convert.ToHexString(SHA256.HashData(data));
                handler.Layers[digest + ".br"] = data;
                return new HeatEntry(Store.Hash(number.ToString()), digest, "de_dust2", "example", time, 64, 13, 0, 0, 64);
            }
            var a = Make(1); var b = Make(2); var c = Make(3); var d = Make(4);
            var ed = new ProEdition(2025, ["one","two","three","four","five"], time, 1);
            byte[] Bytes(ProEdition? version, params HeatEntry[] entries) =>
                JsonSerializer.SerializeToUtf8Bytes(new ProBook(1,[new("one", entries)],version),HeatData.Json);
            string Layer(HeatEntry entry) => Path.Combine(folder,entry.Blob+".br");
            byte[] previous = Bytes(null, a);
            File.WriteAllBytes(catalog, previous);
            File.WriteAllBytes(Layer(a),handler.Layers[a.Blob+".br"]);
            ProStatus Refresh(ProStatus? prior=null, int limit=256) => ProSync.Update(folder, client, ()=>{}, prior, time, limit);
            void Fail<T>(Action action) where T:Exception
            {
                try { action(); throw new Exception("Expected "+typeof(T)); }
                catch(T) { check(File.ReadAllBytes(catalog).SequenceEqual(previous)); }
            }
            handler.Catalog = Bytes(ed, c,b,a);
            handler.Offline = true;
            Fail<HttpRequestException>(()=>Refresh());
            handler.Offline = false;
            handler.WrongTag = true;
            Fail<InvalidDataException>(()=>Refresh());
            handler.WrongTag = false;
            var partial = Refresh(null,1);
            check(partial is { Result:"partial", Layers:1 } && File.Exists(Layer(c)) && !File.Exists(Layer(b)) &&
                  File.ReadAllBytes(catalog).SequenceEqual(previous));
            var done = Refresh(partial);
            check(done is { Result:"updated", Layers:1,Sequence:1 } && handler.Downloads == 2 &&
                  File.ReadAllBytes(catalog).SequenceEqual(handler.Catalog));
            previous = handler.Catalog;
            check(Refresh(done) is {Result:"current", Layers:0,Bytes:0} && handler.Downloads == 2);
            File.Delete(Layer(a));
            check(Refresh(done) is {Result:"repaired",Layers:1} && File.Exists(Layer(a)));
            File.WriteAllBytes(Layer(c), [1,2,3]);
            check(Refresh(done with {AuditedAt=time.AddDays(-8)}) is {Result:"repaired",Layers:1} &&
                  HeatData.Read(folder,c).Length == 1);
            var next = ed with { Sequence=2 };
            handler.Catalog = Bytes(next, b,c);
            Fail<InvalidDataException>(()=>Refresh());
            handler.Catalog = Bytes(next,a with { Rounds=99 },b,c);
            Fail<InvalidDataException>(()=>Refresh());
            handler.Catalog = Bytes(ed,a,b,c,d);
            Fail<InvalidDataException>(()=>Refresh());
            handler.Catalog = Bytes(next with { Year=2024 },a,b,c,d);
            Fail<InvalidDataException>(()=>Refresh());
            handler.Catalog = Bytes(next with { Top5=["one","two","three","four","six"] },a,b,c,d);
            Fail<InvalidDataException>(()=>Refresh());
            handler.Catalog = Bytes(next with { Top5=["one","two","three","four","../evil"] },a,b,c,d);
            Fail<InvalidDataException>(()=>Refresh());
            handler.Catalog = Bytes(next,a,b,c,d);
            string layer = d.Blob+".br";
            handler.Layers[layer] = [1,2,3];
            Fail<InvalidDataException>(()=>Refresh());
            check(!File.Exists(Layer(d)));
            handler.Block = layer;
            Fail<OperationCanceledException>(()=>ProSync.Update(folder,client,()=>
            {
                if (handler.TokenSeen.Task.IsCompleted) throw new OperationCanceledException();
            },done,time));
            check(!Directory.EnumerateDirectories(folder).Any());
            foreach (string url in new[]{"http://100.64.0.1/v1/","https://100.64.0.1/v1/?q","https://example.org/v1/",
                         "https://100.128.0.1/v1/","https://localhost/v1/","https://user@100.64.0.1/v1/"})
                Fail<InvalidDataException>(()=>new ProEndpoint(1,url,a.Blob).Connect().Dispose());
            using var endpoint = new ProEndpoint(1,"https://100.64.0.1:44000/v1/",a.Blob).Connect();
            check(endpoint.BaseAddress!.Port == 44000);
        }
        finally { temp.Delete(true); }
    }
}
