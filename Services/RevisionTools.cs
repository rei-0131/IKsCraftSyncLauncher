using IKsCraftSyncLauncher.Models;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace IKsCraftSyncLauncher.Services;

internal static class RevisionTools
{
    internal static ModpackManifest? Load(string folder,string name="manifest_host.json")
    {
        var path=SyncClient.GetSafePath(folder,name);
        return File.Exists(path)?JsonSerializer.Deserialize<ModpackManifest>(File.ReadAllText(path)):null;
    }
    internal static string Changes(ModpackManifest? old,ModpackManifest next)
    {
        var lines=new List<string>();
        if(old!=null && (old.Loader!=next.Loader || old.MinecraftVersion!=next.MinecraftVersion))
            lines.Add($"{old.MinecraftVersion} {old.Loader} → {next.MinecraftVersion} {next.Loader}");
        var before=(old?.Files??[]).ToDictionary(x=>x.Path,StringComparer.OrdinalIgnoreCase);
        var added=new List<FileEntry>();
        foreach(var f in next.Files)
            if(!before.Remove(f.Path,out var prior)) added.Add(f);
            else if(!f.Hash.Equals(prior.Hash,StringComparison.OrdinalIgnoreCase)) lines.Add("変更  "+f.Path);
        foreach(var f in added)
        {
            var prior=ModDistribution.Jar(f.Path)?before.Values.FirstOrDefault(x=>ModDistribution.Jar(x.Path) &&
                ModJarIdentity.GetStem(x.Path).Equals(ModJarIdentity.GetStem(f.Path),StringComparison.OrdinalIgnoreCase)):null;
            if(prior!=null){lines.Add($"更新  {prior.Path} → {f.Path}");before.Remove(prior.Path);}
            else lines.Add("追加  "+f.Path);
        }
        lines.AddRange(before.Keys.Select(p=>"削除  "+p));
        return lines.Count==0?"変更なし":$"v{next.PackVersion}   {lines.Count} 件\n"+string.Join("\n",lines);
    }

    internal static string Risk(string previous,string next,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(previous)|| !Directory.Exists(previous)) return "";
        var now=PackAudit.Read(next,ct).SelectMany(r=>r.Ids).ToHashSet();
        var lines=new List<string>();
        foreach(var r in PackAudit.Read(previous,ct).Where(r=>r.Ids.Any(id=>!now.Contains(id))))
        {
            using var zip=System.IO.Compression.ZipFile.OpenRead(r.Path);
            var kinds=zip.Entries.Select(e=>e.FullName.Split('/')).Where(p=>p.Length>3 && p[0] is "data" or "assets")
                .Select(p=>p[2]).Where(s=>s is "worldgen" or "dimension" or "dimension_type" or "blockstates" or "structures" or "loot_tables").Distinct();
            var tags=string.Join(", ",kinds);
            lines.Add("削除  "+r.Name+(tags.Length>0?"   ワールド影響候補  "+tags:"   影響不明"));
        }
        return string.Join("\n",lines);
    }

    internal const string VerifiedLabel="最終確認済み MOD";
    internal static void KeepVerified(BuildDraft draft,CancellationToken ct)
    {
        var dest=SyncClient.GetSafePath(draft.Directory,"VerifiedMods");
        var index=new Dictionary<string,string>();
        foreach(var side in new[]{"Client","Server"})
        {
            var source=Path.Combine(draft.Directory,side,"mods");
            foreach(string file in BuildFiles.Files(source).Where(ModDistribution.Jar))
            {
                ct.ThrowIfCancellationRequested();
                string name=Path.Combine(side,"mods",Path.GetRelativePath(source,file));
                string copy=SyncClient.GetSafePath(dest,name);
                BuildFiles.Copy(file,copy,ct);
                using var stream=File.OpenRead(copy);
                index[name]=Convert.ToHexString(SHA256.HashData(stream));
            }
        }
        File.WriteAllText(Path.Combine(draft.Directory,"verified-files.json"),JsonSerializer.Serialize(index));
    }

    internal static void RestoreVerified(BuildDraft draft,CancellationToken ct)
    {
        var live=draft.Recipe.Live;
        if(File.ReadAllText(Path.Combine(live,".revision"))!=draft.Recipe.Id) throw new IOException("別パックの構成です。");
        foreach(var side in new[]{"Client","Server"})
            BuildFiles.CopyTree(Path.Combine(live,side),Path.Combine(draft.Directory,side),ct,
                p=>!p.StartsWith("mods"+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) || !ModDistribution.Jar(p));
        var index=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(Path.Combine(live,"verified-files.json")))!;
        if(index.Count==0)throw new IOException("確認済み MOD がありません。");
        foreach(var (name,expected) in index)
        {
            var fields=name.Replace('\\','/').Split('/');
            if(fields.Length<3 || fields[0] is not ("Client" or "Server") || fields[1]!="mods" || fields.Contains("..") || !ModDistribution.Jar(name))
                throw new IOException("復元先が不正です。");
            var src=SyncClient.GetSafePath(live,"VerifiedMods/"+name);
            using var input=File.OpenRead(src);
            if(Convert.ToHexString(SHA256.HashData(input))!=expected) throw new IOException("確認済み構成が変更されています。"+name);
            BuildFiles.Copy(src,SyncClient.GetSafePath(draft.Directory,name),ct);
        }
    }

    internal static string Backup(string server,CancellationToken ct,string? destination=null)
    {
        if(string.IsNullOrWhiteSpace(server)||!Directory.Exists(server)) return "";
        string name=BuildRuntime.ReadProperties(server).GetValueOrDefault("level-name","world").Trim();
        if(!PackPathService.IsValidPackName(name) || name.Equals(".craftsync",StringComparison.OrdinalIgnoreCase)) throw new IOException("level-name を確認してください。");
        var worlds=new[]{name,name+"_nether",name+"_the_end"}.Where(n=>Directory.Exists(SyncClient.GetSafePath(server,n))).ToList();
        if(worlds.Count==0) return "";
        BuildFiles.EnsureStopped(server);
        var folder=SyncClient.GetSafePath(destination??server,".craftsync/world-backups");
        var stamp=string.Join("\n",worlds.Select(w=>BuildFiles.Inventory(Path.Combine(server,w))));
        string? latest=Directory.Exists(folder)?Directory.GetDirectories(folder,"world-*").OrderDescending().FirstOrDefault():null;
        if(latest!=null && File.Exists(SyncClient.GetSafePath(latest,".craftsync-world")) &&
            File.ReadAllText(Path.Combine(latest,".craftsync-world"))==stamp && stamp.Replace("\n","").Length>0 &&
            worlds.All(w=>Directory.Exists(SyncClient.GetSafePath(latest,w)))) return latest;
        string temp=Path.Combine(folder,"pending-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        foreach(string world in worlds) BuildFiles.CopyTree(Path.Combine(server,world),Path.Combine(temp,world),ct);
        BuildFiles.EnsureStopped(server);
        ct.ThrowIfCancellationRequested();
        var dest=Path.Combine(folder,"world-"+DateTime.Now.ToString("yyyyMMdd-HHmmssfff")+"-"+Guid.NewGuid().ToString("N")[..8]);
        if(string.Join("\n",worlds.Select(w=>BuildFiles.Inventory(Path.Combine(server,w))))!=stamp)
            throw new IOException("バックアップ中にワールドが変更されました。");
        File.WriteAllText(Path.Combine(temp,".craftsync-world"),stamp);
        Directory.Move(temp,dest);
        foreach(var old in Directory.GetDirectories(folder,"world-*").OrderDescending().Skip(2))
        {
            if(!File.Exists(Path.Combine(old,".craftsync-world"))) continue;
            _=BuildFiles.Files(old).Count();
            Directory.Delete(old,true);
        }
        return dest;
    }

    internal static async Task<string> Ready(string root,ModpackManifest remote,CancellationToken ct)
    {
        SyncClient.ValidateManifest(remote);
        var local=Load(root,"manifest_local.json");
        var issues=new List<string>();
        if(local==null || local.PackId!=remote.PackId || local.PackVersion!=remote.PackVersion ||
            local.Loader!=remote.Loader || local.MinecraftVersion!=remote.MinecraftVersion) issues.Add("パック・Minecraft・ローダーの版を同期してください。");
        var expected=remote.Files.Where(f=>ModDistribution.Jar(f.Path)).ToDictionary(f=>SyncClient.GetSafePath(root,f.Path),StringComparer.OrdinalIgnoreCase);
        foreach(var (path,item) in expected)
        {
            if(!File.Exists(path)){issues.Add("不足  "+item.Path);continue;}
            using var s=File.OpenRead(path);
            if(!Convert.ToHexString(await SHA256.HashDataAsync(s,ct)).Equals(item.Hash,StringComparison.OrdinalIgnoreCase))
                issues.Add("不一致  "+item.Path);
        }
        foreach(var path in BuildFiles.Files(Path.Combine(root,"mods")).Where(ModDistribution.Jar).Where(p=>!expected.ContainsKey(p)))
            issues.Add("追加あり  "+Path.GetFileName(path));
        return $"{remote.PackName} v{remote.PackVersion}  {remote.MinecraftVersion} / {remote.Loader}   {expected.Count} JAR\n"+
            (issues.Count==0?"配信構成と一致":string.Join("\n",issues));
    }

    static readonly object Gate=new();
    internal static string Remember(string data,string cause,string solution,bool save)
    {
        lock(Gate)
        {
            string path=Path.Combine(data,"solutions.json");
            var db=File.Exists(path)?JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(path))! : new();
            if(save)
            {
                Directory.CreateDirectory(data);
                db[BuildDiagnostics.Mask(cause)]=DateTime.Now.ToString("yyyy-MM-dd")+"  "+BuildDiagnostics.Mask(solution);
                File.WriteAllText(path+".tmp",JsonSerializer.Serialize(db));File.Move(path+".tmp",path,true);
            }
            return cause.Length==0 ? string.Join("\n\n",db.Reverse().Select(p=>p.Key+"\n"+p.Value)) : db.GetValueOrDefault(BuildDiagnostics.Mask(cause),"");
        }
    }
    internal static BuildDiagnostics Logs(string root)
    {
        static string Tail(string path)
        {
            using var s=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            s.Seek(Math.Max(0,s.Length-524288),SeekOrigin.Begin);
            using var r=new StreamReader(s);
            return r.ReadToEnd();
        }
        var crash=BuildFiles.Files(Path.Combine(root,"crash-reports")).Where(p=>p.EndsWith(".txt")).MaxBy(File.GetLastWriteTimeUtc);
        var latest=SyncClient.GetSafePath(root,"logs/latest.log");
        var debug=SyncClient.GetSafePath(root,"logs/debug.log");
        var files=new[]{latest,debug,crash}.OfType<string>().Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
        if(files.Length==0) throw new IOException("ログが見つかりません。ゲームまたはサーバーのフォルダを選択してください。");
        var log=string.Join("\n",files.Where(f=>File.GetLastWriteTimeUtc(f)>=File.GetLastWriteTimeUtc(files[0]).AddMinutes(-5))
            .Select(f=>f+"\n"+string.Join("\n",Tail(f).Split('\n').Where(l=>Regex.IsMatch(l,@"(?i)fatal|error|exception|caused by|mod id:|failure message|invalid dist|requires |failed|incompatible")).TakeLast(100))));
        return BuildDiagnostics.Create("ログ解析",root,new InvalidDataException("直近のログを確認してください。\n"+log),"");
    }
}
