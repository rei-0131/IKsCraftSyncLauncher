using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IKsCraftSyncLauncher.Services;
using IKsCraftSyncLauncher.Models;

internal static class OperationsTests
{
    static void Check(bool ok,string name){if(!ok)throw new Exception(name);}
    internal static byte[] Zip(string id)
    {
        using var bytes=new MemoryStream();
        using(var z=new ZipArchive(bytes,ZipArchiveMode.Create,true))
        {
            void Write(string path,string value){using var w=new StreamWriter(z.CreateEntry(path).Open());w.Write(value);}
            Write("fabric.mod.json",JsonSerializer.Serialize(new {id,name=id,version="1.0",depends=new {examplelib="*"}}));
            Write("assets/sample/lang/en_us.json","{\"present\":\"Skip\",\"new\":\"Apple\"}");
            Write("assets/sample/lang/ja_jp.json","{\"present\":\"既存\"}");
            Write("assets/sample/blockstates/apple.json","{}");
            if(id=="danger")Write("../invalid.txt","");
        }
        return bytes.ToArray();
    }
    internal static async Task Revisions()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            string root=dir.FullName;
            PackAudit.Learn(root,"Mod 'one' is incompatible with mod 'two' version 1");
            Check(PackAudit.Prior(root).Single().StartsWith("one two "),"observed conflicts");
            var mods=dir.CreateSubdirectory("mods");
            string bad=Path.Combine(mods.FullName,"bad.jar");
            File.WriteAllBytes(bad,Zip("danger"));
            try{PackAudit.Inspect(bad);throw new Exception("invalid zip path");}catch(InvalidDataException){}
            File.Delete(bad);
            foreach(var mod in new[]{"examplelib","embeddium","rubidium"})File.WriteAllBytes(Path.Combine(mods.FullName,mod+".jar"),Zip(mod));
            var rows=PackAudit.Read(root,default);
            Check(PackAudit.Tree(rows).Contains("競合候補") && PackAudit.Cascade(rows,rows.Where(x=>x.Id=="examplelib")).Count==3,"tree");
            Check(RevisionTools.Risk(root,dir.CreateSubdirectory("next").FullName,default).Contains("blockstates"),"block warning");
            var m=await new ManifestBuilder().BuildManifestAsync(root,true);
            File.WriteAllText(Path.Combine(root,"manifest_local.json"),JsonSerializer.Serialize(m));
            Check((await RevisionTools.Ready(root,m,default)).Contains("配信構成と一致"),"ready");
            File.Delete(Path.Combine(mods.FullName,"rubidium.jar"));
            Check((await RevisionTools.Ready(root,m,default)).Contains("不足"),"missing");
            Check(RevisionTools.Changes(m,await new ManifestBuilder().BuildManifestAsync(root,true)).Contains("削除"),"changes");
            var world=dir.CreateSubdirectory("world");
            File.WriteAllText(Path.Combine(world.FullName,"level.dat"),"fixture");
            var first=RevisionTools.Backup(root,default);
            Check(RevisionTools.Backup(root,default)==first,"backup reuse");
            await Task.Delay(20);
            File.WriteAllText(Path.Combine(world.FullName,"level.dat"),"changed");
            RevisionTools.Backup(root,default);
            File.WriteAllText(Path.Combine(world.FullName,"level.dat"),"fixture");
            await Task.Delay(20);
            var latest=RevisionTools.Backup(root,default);
            Check(!Directory.Exists(first)&&File.ReadAllText(Path.Combine(latest,"world","level.dat"))=="fixture","backup");
        }
        finally{dir.Delete(true);}
    }
    sealed class Sink:HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var content=await request.Content!.ReadAsStringAsync(ct);
            using var body=JsonDocument.Parse(content);
            Check(request.Method==HttpMethod.Post && !content.Contains("secret") &&
                body.RootElement.Field("allowed_mentions").Field("parse").GetArrayLength()==0,"webhook");
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
    internal static async Task Monitor()
    {
        using var e=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string pub=Convert.ToBase64String(e.ExportSubjectPublicKeyInfo()),hash=new string('A',64);
        var sig=Convert.ToBase64String(e.SignData(Encoding.UTF8.GetBytes("CraftSync/4.4.0/"+hash),HashAlgorithmName.SHA256));
        Check(ReleaseCheck.Verify("4.4.0",hash,sig,pub) && !ReleaseCheck.Verify("4.4.1",hash,sig,pub)
            && !ReleaseCheck.Verify("4.4.0",new string('B',64),sig,pub) && !ReleaseCheck.Verify("4.4.0",hash,sig),"signature");
        var watch=new ServerWatch("");
        DateTime now=DateTime.UtcNow;
        JsonElement State(string state)=>JsonSerializer.SerializeToElement(new{profiles=new[]{new{id="one",name="demo",state,players=new[]{"Alex"},tps=new{tps=20,mspt=13},java=new{rss_mb=800}}}});
        watch.Observe(State("stopped"),now);
        Check(watch.Observe(State("running"),now.AddSeconds(12)).Count==1,"notice");
        watch.Observe(State("running"),now.AddSeconds(24));
        Check(watch.Current.Players.Single().Seconds==12 && watch.Current.Points.Last().Mspt==13,"stats");
        Check(watch.Observe(State("stopped"),now.AddSeconds(36)).Count==1,"stop");
        Check(!BuildDiagnostics.Mask("https://discord.com/api/webhooks/123/sample").Contains("sample"),"mask");
        var crash=JsonSerializer.SerializeToElement(new {profiles=new[]{new {id="one",state="stopped",events=new[]{new {kind="error",at=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+1,text="Crash report saved"}}}}});
        Check(watch.Observe(crash,now).Count==1 && watch.Observe(crash,now).Count==0,"crash dedup");
        using var sink=new HttpClient(new Sink());
        using var result=await ServerWatch.Send(sink,"https://discord.com/api/webhooks/"+new string('0',18)+"/"+new string('x',64),"token=secret");
        Check(result.IsSuccessStatusCode,"send");
    }
    sealed class Fake:HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage msg,CancellationToken ct)
        {
            object response=msg.RequestUri!.Host switch
            {
                "api.modrinth.com"=>new {hits=new[]{new{title="Novel",slug="novel",project_id="abcd",categories=new[]{"magic"}},new{title="Known",slug="known",project_id="xyz",categories=new[]{"magic"}}}},
                "api.curseforge.com"=>new{data=Array.Empty<string>()},
                _=>new{responseStatus=200,responseData=new{translatedText="りんご"}}
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(response)});
        }
    }
    internal static async Task History()
    {
        using var client=new HttpClient(new Fake());
        var history=new ModHistory();
        history.Mods["known"]=new(){Name="Known",Categories=["魔法系"],Favorite=true};
        var found=await Discovery.Search(history,"","1.20.1","Forge",true,default,new(client));
        Check(found.Hits.Single().Score==5 && !Discovery.Valid("https://other.example/mod/test"),"rank");
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var root=dir.FullName;
            File.WriteAllBytes(Path.Combine(dir.CreateSubdirectory("mods").FullName,"sample.jar"),Zip("sample"));
            history.Import(ModHistoryScanner.Scan(root));
            Check(Discovery.Timeline(history,"sample").Contains("sample"),"timeline");
            Check(JapanesePack.Missing(root,default).Single().English=="Apple","lang");
            await JapanesePack.Generate(root,"1.20.1",new(root,client),new Progress<string>(),default);
            using var z=ZipFile.OpenRead(Path.Combine(root,"resourcepacks","CraftSync-ja_JP.zip"));
            using var stream=z.GetEntry("assets/sample/lang/ja_jp.json")!.Open();
            using var doc=JsonDocument.Parse(stream);
            Check(doc.RootElement.Text("new")=="りんご" && doc.RootElement.Text("present")=="","translation");
            File.WriteAllText(Path.Combine(dir.CreateSubdirectory("logs").FullName,"debug.log"),"java.lang.OutOfMemoryError");
            var cause=RevisionTools.Logs(root).Cause;
            RevisionTools.Remember(root,cause,"test-solution",true);
            Check(cause.Contains("メモリ") && RevisionTools.Remember(root,cause,"",false).Contains("test-solution"),"history");
        }
        finally{dir.Delete(true);}
    }
    internal static async Task Live()
    {
        var r=await Discovery.Search(new(),"magic","1.20.1","Forge",false,default);
        Check(r.Hits.Count>0,"search "+r.Note);
        Console.WriteLine("未プレイ候補 "+r.Hits.Count+" 件");
    }
}
