using System.Text;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;

internal static class ServerListTests
{
    private static void Check(bool ok,string reason)
    {
        if (!ok) throw new Exception(reason);
    }

    public static async Task RunAsync()
    {
        var temp=Directory.CreateTempSubdirectory("CraftSyncServers-");
        try
        {
            string root=temp.FullName;
            string file=Path.Combine(root,"servers.dat");
            const string url="http://192.0.2.10:9123";
            Check(MinecraftServerList.Address("localhost:9123")=="localhost","Porthole");
            Check(MinecraftServerList.Address("https://games.example.org:9123/packs/")=="games.example.org","DNS");
            Check(MinecraftServerList.Address("http://[2001:db8::1]:9123")=="[2001:db8::1]","IPv6");

            await MinecraftServerList.UpdateAsync(root,url);
            var expected=Convert.FromHexString("0A0000090007736572766572730A00000001"+
                "0800046E616D650003494B73"+"0800026970000A3139322E302E322E3130"+"01000668696464656E000000");
            Check(File.ReadAllBytes(file).SequenceEqual(expected),"新規作成と配信ポートの除外");

            // Two entries. Include non-ASCII text, an extra nested tag and an icon on the old entry.
            byte[] other=Convert.FromHexString("0800046E616D650006E697A5E69CAC0800026970000161"+
                "0A00017809000179030000000200000001000000020000");
            byte[] icon=Convert.FromHexString("08000469636F6E000461626364");
            byte[] prefix=Convert.FromHexString("0A0000090007736572766572730A00000002");
            byte[] before=[..prefix,..other,..icon,..Convert.FromHexString("0800046E616D650003696B730800026970000361626301000668696464656E010000")];
            File.WriteAllBytes(file,before);
            await MinecraftServerList.UpdateAsync(root,url);
            byte[] wanted=[..prefix,..other,..icon,..expected[18..]];
            Check(File.ReadAllBytes(file).SequenceEqual(wanted),"旧 iks を更新し他サーバーや追加タグを維持");
            Check(File.ReadAllBytes(file+".craftsync.bak").SequenceEqual(before),"変更前の退避");
            await MinecraftServerList.UpdateAsync(root,url);
            Check(File.ReadAllBytes(file+".craftsync.bak").SequenceEqual(before),"同一接続先の再登録を省略");
            await MinecraftServerList.UpdateAsync(root,"http://127.0.0.1:9123");
            var current=File.ReadAllBytes(file);
            Check(current[17]==2 && Encoding.ASCII.GetString(current).Contains("127.0.0.1") &&
                !Encoding.ASCII.GetString(current).Contains("192.0.2.10"),"別ホストに変更");

            var old=new ModpackManifest{Files=[new(){Path="servers.dat",Hash=new string('a',64),Size=20}]};
            SyncClient.ValidateManifest(old);
            Check(!PackSyncPolicy.GetFilesForSync(old,true).Any() && !PackSyncPolicy.GetFilesForSync(old,false).Any(),"旧ホストを無視");
            var published=await new ManifestBuilder().BuildManifestAsync(root);
            Check(!published.Files.Any(),"サーバー一覧を配信しない");
            new SyncClient().CleanupObsoleteFiles(root,published);
            Check(current.SequenceEqual(File.ReadAllBytes(file)),"同期後も一覧を維持");

            byte[] empty=Convert.FromHexString("0A000009000773657276657273000000000000");
            File.WriteAllBytes(file,empty);
            await MinecraftServerList.UpdateAsync(root,url);
            Check(File.ReadAllBytes(file).SequenceEqual(expected),"空リストに追加");

            var broken=before[..^2];
            File.WriteAllBytes(file,broken);
            try { await MinecraftServerList.UpdateAsync(root,url); throw new Exception("破損を受理"); }
            catch(InvalidDataException) { }
            Check(File.ReadAllBytes(file).SequenceEqual(broken),"破損時に上書きしない");

            if(Environment.GetEnvironmentVariable("CRAFTSYNC_TEST_SERVER_LIST") is string source)
            {
                var original=File.ReadAllBytes(source);
                File.WriteAllBytes(file,original);
                string sample=Environment.GetEnvironmentVariable("CRAFTSYNC_TEST_HOST")??url;
                string address=await MinecraftServerList.UpdateAsync(root,sample);
                var actual=File.ReadAllBytes(file);
                Check(Encoding.ASCII.GetString(actual).Contains(address),"実ファイルのコピーを更新");
                await MinecraftServerList.UpdateAsync(root,sample);
                Check(actual.SequenceEqual(File.ReadAllBytes(file)) && original.SequenceEqual(File.ReadAllBytes(source)),"再実行と原本保護");
                Console.WriteLine("servers.dat 実ファイルのコピーを検査しました。");
            }
        }
        finally {temp.Delete(true);}
    }
}
