using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;

static class DistributionTests
{
    static void Check(bool ok,string reason) { if(!ok) throw new Exception(reason); }
    static readonly byte[] Data=Convert.FromHexString("504B0506"+new string('0',36));

    internal sealed class Fake : HttpMessageHandler
    {
        internal int Downloads;
        public bool? Allowed;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var uri=request.RequestUri!;
            Check(!request.Headers.Any(h=>h.Key.StartsWith("X-CraftSync",StringComparison.OrdinalIgnoreCase)),"クライアント名を外部に送信");
            Check(uri.Host=="api.curseforge.com" || !request.Headers.Contains("x-api-key"),"キーを外部に送信");
            Task<HttpResponseMessage> Json(object obj)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(obj)});
            if(uri.Host=="api.modrinth.com") return Json(new {});
            if(uri.Host=="api.curseforge.com")
            {
                if(uri.AbsolutePath.EndsWith("/mods/242818"))
                    return Json(new {data=new {id=242818,gameId=432}});
                if(uri.AbsolutePath.EndsWith("432"))
                    return Json(new {data=new {exactMatches=new[]{new {file=new {id=123,modId=12,isAvailable=true,
                        fileFingerprint=CurseFingerprint.Compute(new MemoryStream(Data)),downloadUrl="https://edge.forgecdn.net/files/0/123/example.jar",
                        hashes=new[]{new {algo=1,value=Convert.ToHexString(SHA1.HashData(Data))}}}}}}});
                return Json(new {data=new[]{new {id=12,gameId=432,classId=6,slug="example",allowModDistribution=Allowed,isAvailable=true,
                    links=new {websiteUrl="https://www.curseforge.com/minecraft/mc-mods/example"}}}});
            }
            Check(uri.Host=="edge.forgecdn.net","送信先");
            if(++Downloads==1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(Data)});
        }
    }

    public static async Task RunAsync()
    {
        var temp=Directory.CreateTempSubdirectory("Distribution-");
        try
        {
            var host=temp.CreateSubdirectory("host");
            await File.WriteAllBytesAsync(Path.Combine(host.CreateSubdirectory("mods").FullName,"demo.jar"),Data);
            var manifest=await new ManifestBuilder().BuildManifestAsync(host.FullName);
            var file=manifest.Files.Single();
            var handler=new Fake();
            using var http=new HttpClient(handler);
            string storage=Path.Combine(temp.FullName,"key.bin");
            var vault=new CurseForgeAccess(storage);
            Check(!await vault.VerifyAsync(new(http),"bad\nkey",true,default) && !vault.HasFile,"ヘッダー改行拒否");
            Check(await vault.VerifyAsync(new(http),"temporary-test-value",true,default) && vault.Read()=="temporary-test-value" &&
                !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(storage)).Contains("temporary-test-value"),"Windows 暗号化");
            vault.Remove();
            Check(!vault.HasFile,"保存済みキーを削除");
            var origin=new ModDistribution(new ModMetadataService(http));
            var root=temp.CreateSubdirectory("first").FullName;
            var client=new SyncClient(clientName:"private"){OfficialClient=http,ReuseInstalled=true};
            var progress=new Progress<SyncProgressInfo>();
            Task Sync(string path)=>client.SyncFilesAsync("http://localhost:1","test",manifest,path,progress,default);
            foreach(var allowed in new bool?[]{null,false})
            {
                handler.Allowed=allowed;
                await origin.ResolveAsync(manifest,host.FullName,"fake",default);
                Check(file.Origin is {Url:"",Page.Length:>0},"権限未確認時の拒否");
            }
            try { await Sync(root); throw new Exception("手動を無視"); }
            catch(ManualModsRequired ex) { Check(ex.Files.Count==1 && handler.Downloads==0,"手動時の自動転送"); }
            var dest=Path.Combine(root,".craftsync-staging","mods","demo.jar");
            var wrong=Path.Combine(temp.FullName,"bad.jar");
            await File.WriteAllBytesAsync(wrong,new byte[Data.Length]);
            Check(!await SyncClient.StageCopyAsync(file,wrong,dest,default),"同サイズの別JARを拒否");
            Check(await SyncClient.StageCopyAsync(file,Path.Combine(host.FullName,"mods","demo.jar"),dest,default),"手動取り込み");
            await Sync(root);
            await File.WriteAllTextAsync(Path.Combine(root,"manifest_local.json"),JsonSerializer.Serialize(manifest));
            await Sync(temp.CreateSubdirectory("reuse").FullName);
            Check(client.ReusedJars==1 && client.ReceivedBytes==0 && client.ReusedBytes==Data.Length,"再利用");
            handler.Allowed=true;
            await origin.ResolveAsync(manifest,host.FullName,"fake",default);
            Check(file.Origin?.Provider=="CurseForge","明示的に許可されたファイル");
            var online=new SyncClient(clientName:"private"){OfficialClient=http};
            await online.SyncFilesAsync("http://localhost:1","test",manifest,temp.CreateSubdirectory("online").FullName,progress,default);
            Check(handler.Downloads==2 && online.ReceivedBytes==Data.Length,"再試行");
            foreach(string s in new[]{"http://cdn.modrinth.com/data/file.jar","https://cdn.modrinth.com.evil.test/data/a.jar","https://localhost/a.jar","file:///C:/temp/a.jar"})
            {
                file.Origin=new(s,"","","");
                try { SyncClient.ValidateManifest(manifest); throw new Exception("許可外URL"); } catch(InvalidDataException) {}
            }
        }
        finally {temp.Delete(true);}
    }
}
