using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

internal static class PackAudit
{
    internal static string Home=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"IKsCraftSyncLauncher");
    internal static string Rules=>Path.Combine(Home,"mod-rules.txt");
    internal static string[] Custom()=>File.Exists(Rules)?File.ReadAllLines(Rules).Where(x=>!x.StartsWith('#')).ToArray():[];
    static readonly object RuleGate=new();
    internal static string[] Prior(string data)
    {
        var file=Path.Combine(data,"observed-conflicts.txt");
        return File.Exists(file)?File.ReadAllLines(file):[];
    }
    internal static void Learn(string data,string text)
    {
        // Store only explicit ID pairs, never full log lines or inferred causes.
        var pairs=Regex.Matches(text,@"(?im)\bmod\s+['""]?([a-z][\w-]{1,62})['""]?\s+(?:is\s+)?(?:incompatible with|conflicts with)\s+(?:mod\s+)?['""]?([a-z][\w-]{1,62})\b")
            .Select(m=>$"{m.Groups[1].Value.ToLowerInvariant()} {m.Groups[2].Value.ToLowerInvariant()} 過去の失敗ログ・該当版を確認").Distinct().Take(15).ToList();
        if(pairs.Count==0) return;
        lock(RuleGate)
        {
            Directory.CreateDirectory(data);
            string path=Path.Combine(data,"observed-conflicts.txt");
            File.WriteAllLines(path+".tmp",pairs.Concat(Prior(data)).Distinct().Take(300));
            File.Move(path+".tmp",path,true);
        }
    }
    static readonly string[] Builtin=[
        "optifine embeddium 描画エンジン","optifine rubidium 描画エンジン","sodium embeddium 描画エンジン",
        "rubidium embeddium 描画エンジン","oculus iris シェーダー","fabric_api forgified_fabric_api APIの重複"];
    static readonly string[] Groups=["レシピ jei rei emi roughlyenoughitems","地図 journeymap xaerominimap xaeroworldmap map_atlases",
        "情報表示 jade wthit theoneprobe","墓 gravestone corpse tombstone","描画 embeddium sodium rubidium optifine",
        "所持品整理 inventoryprofilesnext inventorysorter inventoryessentials","一括採掘 mineall ftbultimine veinmining"];
    internal static List<BuildMod> Read(string root,CancellationToken ct)
    {
        var rows=new List<BuildMod>();
        foreach(var path in BuildFiles.Files(Path.Combine(root,"mods")).Where(ModDistribution.Jar))
        {
            ct.ThrowIfCancellationRequested();
            var pack=new ScannedPack("local");
            ModHistoryScanner.ReadJar(path,pack,false);
            var jar=pack.Jars.First();
            var row=new BuildMod{ Path=path,Id=jar.File.Id,Ids=pack.Jars.Select(j=>j.File.Id).ToArray(),
                Version=jar.File.Version,Name=jar.Info.Name,Loader=jar.Loader,Hash=jar.File.Hash };
            row.Needs.AddRange(BuildAnalyzer.Requirements(path,jar.Loader));
            rows.Add(row);
        }
        return rows;
    }

    internal static IEnumerable<string> Warnings(List<BuildMod> rows)
    {
        var ids=rows.SelectMany(m=>m.Ids).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var g in rows.SelectMany(m=>m.Ids.Distinct()).GroupBy(x=>x).Where(g=>g.Count()>1))
            yield return "ID 重複  "+g.Key;
        foreach(string rule in Builtin.Concat(Custom()).Concat(Prior(Home)))
        {
            var p=rule.Split(' ',3,StringSplitOptions.RemoveEmptyEntries);
            if(p.Length>=2 && ids.Contains(p[0]) && ids.Contains(p[1]))
                yield return "競合候補  "+rule;
        }
        foreach(var line in Groups)
        {
            var p=line.Split(' ');
            var found=p.Skip(1).Where(ids.Contains).ToList();
            if(found.Count>1 && !(found.Count==2 && found.All(x=>x.StartsWith("xaero"))))
                yield return $"機能重複の候補  {p[0]}   {string.Join(" / ",found)}";
        }
        var needed=rows.SelectMany(r=>r.Needs).Select(n=>n.Id).ToHashSet();
        foreach(var r in rows)
        {
            if(!r.Ids.Any(needed.Contains) && Regex.IsMatch(r.Id,@"(?i)(lib|core|api|library)$|^(architectury|balm|cloth_config|curios|bookshelf|moonlight|puzzleslib|resourcefullib)$"))
                yield return "必須参照なし  "+r.File+"  任意依存やスクリプトを要確認";
        }
    }
    static readonly string[] Platform=["java","minecraft","forge","neoforge","fabricloader","quilt_loader"];
    internal static string Tree(List<BuildMod> rows)
    {
        var lines=Warnings(rows).ToList();
        var byId=rows.SelectMany(r=>r.Ids.Select(id=>(id,r))).ToLookup(x=>x.id,x=>x.r);
        lines.Add($"\n依存関係  {rows.Count} JAR  ｜  ! 未検出（内蔵ライブラリを含む場合あり）");
        foreach(var r in rows.OrderBy(r=>r.Name))
        {
            lines.Add($"\n{r.Name}  {r.Version}  [{string.Join(", ",r.Ids)}]");
            foreach(var n in r.Needs.Where(n=>!Platform.Contains(n.Id)).Distinct())
            {
                string versions=string.Join(" / ",byId[n.Id].Select(d=>d.Version));
                if(n.Range!="" && byId.Contains(n.Id) && byId[n.Id].All(d=>!BuildAnalyzer.Fits(d.Version,n.Range)))
                    versions+="  ! 要求範囲を確認";
                lines.Add($"  └─ {n.Id}  {n.Range}  {n.Side}   {(byId.Contains(n.Id)?versions:"! 未検出")}");
            }
        }
        return string.Join("\n",lines);
    }
    internal static void Inspect(string path,string? hash=null)
    {
        var rules=Custom().Where(x=>x.Length==64 && x.All(Uri.IsHexDigit)).ToArray();
        using var file=File.OpenRead(path);
        if(rules.Length>0 && rules.Contains(hash??Convert.ToHexString(SHA256.HashData(file)),StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("拒否リストの SHA-256 に一致  "+Path.GetFileName(path));
        file.Position=0;
        using var zip=new ZipArchive(file,ZipArchiveMode.Read);
        long bytes=0;
        foreach(var item in zip.Entries)
        {
            string name=item.FullName.Replace('\\','/');
            if(name.StartsWith('/') || name.Contains(':') || name.Split('/').Contains("..") ||
                Regex.IsMatch(name,@"(?i)\.(exe|cmd|bat|vbs|ps1|scr|msi|lnk|com|hta)$") ||
                (bytes+=item.Length)>4L*1024*1024*1024 || item.Length>10_000_000 && item.CompressedLength<item.Length/500)
                throw new InvalidDataException($"JAR 内の要確認項目  {Path.GetFileName(path)}  {name}");
        }
    }

    internal static HashSet<BuildMod> Cascade(List<BuildMod> all,IEnumerable<BuildMod> seed)
    {
        var removed=seed.ToHashSet();
        while(true)
        {
            var ids=removed.SelectMany(m=>m.Ids).ToHashSet();
            int count=removed.Count;
            foreach(var r in all)
                if(r.Needs.Any(d=>!d.Side.Equals("CLIENT",StringComparison.OrdinalIgnoreCase) && ids.Contains(d.Id))) removed.Add(r);
            if(removed.Count==count) return removed;
        }
    }
    internal static async Task<string> Isolate(BuildDraft draft,string java,Action<string> log,CancellationToken ct)
    {
        var all=Read(draft.Server,ct);
        var candidates=all.Where(r=>!r.Ids.Any(id=>id is "connector" or "legacyconnector" or "fabric_api")).ToList();
        var seen=new HashSet<string>();
        var queue=new Queue<List<BuildMod>>();
        queue.Enqueue(candidates);
        string result="切り分けで起動できる組み合わせを特定できませんでした。";
        while(queue.TryDequeue(out var group) && seen.Count<8)
        {
            if(group.Count==0) continue;
            var removed=Cascade(all,group);
            int mid=(group.Count+1)/2;
            if(group.Count>1){queue.Enqueue(group.Take(mid).ToList());queue.Enqueue(group.Skip(mid).ToList());}
            if(removed.Count>=all.Count || !seen.Add(string.Join('|',removed.Select(x=>x.Path).Order()))) continue;
            var skip=removed.Select(x=>Path.GetRelativePath(draft.Server,x.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            log($"切り分け {seen.Count}/8  一時除外 {skip.Count} 件");
            try
            {
                await BuildRuntime.TestServerAsync(draft,java,log,ct,skip);
                result="一時除外で起動成功（原因候補・未適用）\n"+string.Join("\n",skip);
                log(result);
                if(group.Count==1) break;
                queue.Clear();
                queue.Enqueue(group.Take(mid).ToList());queue.Enqueue(group.Skip(mid).ToList());
            }
            catch(InvalidDataException e){log("起動失敗  "+e.Message.Split('\n')[0]);}
        }
        return result;
    }
}
