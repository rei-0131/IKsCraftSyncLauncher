using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IKsCraftSyncLauncher.Services;

internal static class JapanesePack
{
    internal record Line(string Domain,string Key,string English);
    internal static IEnumerable<Line> Missing(string root,CancellationToken ct)
    {
        var translated=new HashSet<(string,string)>();
        var english=new Dictionary<(string,string),string>();
        foreach(var path in BuildFiles.Files(Path.Combine(root,"mods")).Where(ModDistribution.Jar))
        {
            ct.ThrowIfCancellationRequested();
            using var zip=ZipFile.OpenRead(path);
            foreach(var item in zip.Entries)
            {
                var m=Regex.Match(item.FullName,@"^assets/([a-z0-9_-]+)/lang/(en_us|ja_jp)\.json$");
                if(!m.Success || item.Length>4*1024*1024) continue;
                try
                {
                    using var stream=item.Open();
                    using var doc=JsonDocument.Parse(stream,new(){AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});
                    if(doc.RootElement.ValueKind!=JsonValueKind.Object) continue;
                    foreach(var p in doc.RootElement.EnumerateObject())
                    {
                        if(p.Value.ValueKind!=JsonValueKind.String) continue;
                        var key=(m.Groups[1].Value,p.Name);
                        if(m.Groups[2].Value=="ja_jp") translated.Add(key);
                        else if(DescriptionTranslator.NeedsTranslation(p.Value.ToString())) english[key]=p.Value.ToString();
                    }
                }
                catch(JsonException){continue;}
            }
        }
        return english.Where(x=>!translated.Contains(x.Key)).Select(x=>new Line(x.Key.Item1,x.Key.Item2,x.Value));
    }
    static int Format(string mc)
    {
        if(!Regex.IsMatch(mc,@"^1\.\d{1,2}(\.\d{1,2})?$")) throw new InvalidDataException("対象の Minecraft 版を指定してください。");
        string jar=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),".minecraft","versions",mc,mc+".jar");
        if(File.Exists(jar))
        {
            using var zip=ZipFile.OpenRead(jar);
            if(zip.GetEntry("version.json") is {} entry)
            {
                using var s=entry.Open();using var doc=JsonDocument.Parse(s);
                var v=doc.RootElement.Field("pack_version").Field("resource");
                if(v.ValueKind==JsonValueKind.Number && v.TryGetInt32(out int f) && f is >0 and <65) return f;
            }
        }
        return mc switch{"1.20" or "1.20.1"=>15,"1.20.2"=>18,"1.20.3" or "1.20.4"=>22,"1.20.5" or "1.20.6"=>32,
            "1.21" or "1.21.1"=>34,_=>throw new InvalidDataException("リソースパック形式が不明です。1.20.1 または 1.21.1 などの対応版を指定してください。")};
    }
    internal static async Task<string> Generate(string root,string mc,DescriptionTranslator translator,IProgress<string> progress,CancellationToken ct)
    {
        int format=Format(mc);
        var lines=Missing(root,ct).ToList();
        var output=new Dictionary<string,Dictionary<string,string>>();
        int requests=0,errors=0;
        foreach(var l in lines)
        {
            ct.ThrowIfCancellationRequested();
            string value=translator.Cached(l.English);
            if(value=="" && requests<80 && errors<3 && l.English.Length<=400 &&
                !Regex.IsMatch(l.English,@"(?i)https?://|password|token=|api.key|@|[\r\n]"))
            {
                requests++;
                progress.Report($"翻訳中  {requests} / 80   {l.Domain}");
                try{value=await translator.TranslateAsync(l.English,ct);}
                catch(Exception e) when(e is InvalidDataException or System.Net.Http.HttpRequestException or JsonException){ errors++; continue; }
                await Task.Delay(1050,ct);
            }
            static IEnumerable<string> Marks(string s)=>Regex.Matches(s,@"%(?:\d+\$)?[a-zA-Z%]|§.|\{[^}]*\}").Select(m=>m.Value);
            if(value.Length==0 || !Marks(l.English).SequenceEqual(Marks(value))) continue;
            if(!output.TryGetValue(l.Domain,out var map)) output[l.Domain]=map=[];
            map[l.Key]=value;
        }
        int count=output.Values.Sum(x=>x.Count);
        string report=$"未翻訳 {lines.Count} 件   収録 {count} 件   今回の翻訳要求 {requests} 件   エラー {errors} 件";
        if(count==0) return report+"\n生成できる訳がありません。";
        var path=SyncClient.GetSafePath(root,"resourcepacks/CraftSync-ja_JP.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp=path+"."+Guid.NewGuid().ToString("N");
        try
        {
            using(var zip=ZipFile.Open(temp,ZipArchiveMode.Create))
            {
                void Write(string name,object value){using var s=zip.CreateEntry(name).Open();JsonSerializer.Serialize(s,value);}
                Write("pack.mcmeta",new {pack=new {pack_format=format,description="CraftSync 日本語補完  "+mc}});
                foreach(var (domain,items) in output) Write("assets/"+domain+"/lang/ja_jp.json",items);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp,path,true);
        }
        finally{if(File.Exists(temp)) File.Delete(temp);}
        return report+"\n"+path+"\nゲームのリソースパック設定で有効にしてください。再生成時はキャッシュした訳も収録します。";
    }
}
