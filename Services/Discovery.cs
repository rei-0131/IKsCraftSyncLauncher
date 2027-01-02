using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

internal static class Discovery
{
    internal record Hit(string Title,string Url,string Category,int Score);
    internal static string Timeline(ModHistory history,string query)
    {
        var lines=new List<string>();
        foreach(var s in history.History.OrderByDescending(s=>s.Imported))
        {
            var mods=s.Files.Select(f=>$"{history.Mods.GetValueOrDefault(f.Id)?.Name}  [{f.Id}]  {f.Version}")
                .Where(m=>m.Contains(query,StringComparison.OrdinalIgnoreCase)||s.Pack.Contains(query,StringComparison.OrdinalIgnoreCase)).Distinct().Order().ToList();
            if(mods.Count>0) lines.Add($"{s.Imported.LocalDateTime:yyyy-MM-dd HH:mm}    {s.Pack}   {s.EnvironmentLabel}   {mods.Count} 件\n  "+string.Join("\n  ",mods));
        }
        return "日時はプレイ記録の取り込み時刻です。\n\n"+string.Join("\n\n",lines);
    }
    internal static async Task<(List<Hit> Hits,string Note)> Search(ModHistory history,string query,string mc,string loader,bool recommend,CancellationToken ct,ModMetadataService? service=null)
    {
        var api=service??new();
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Key(string value)=>Regex.Replace(value,@"[^\p{L}\p{N}]","").ToLowerInvariant();
        var weights=new Dictionary<string,int>();
        foreach(var (id,m) in history.Mods)
        {
            foreach(var s in new[]{m.Name,id,m.Modrinth.TrimEnd('/').Split('/').Last(),m.CurseForge.TrimEnd('/').Split('/').Last()})
                if(Key(s).Length>0) seen.Add(Key(s));
            foreach(var c in m.Categories.Where(c=>c!=ModCategories.Unknown && c!=ModCategories.Library))
                weights[c]=weights.GetValueOrDefault(c)+(m.Favorite?5:1);
        }
        var hits=new List<Hit>();
        void Add(string id,string slug,string name,string url,IEnumerable<string> categories)
        {
            if(!ModDistribution.Page(url)||name.Length==0 || new[]{id,slug,name}.Any(x=>seen.Contains(Key(x))||ModExclusion.IsBlocked(x)))return;
            var info=new PlayedMod{Name=name};ModCategories.Classify(info,slug,categories);
            var score=info.Categories.Sum(c=>weights.GetValueOrDefault(c));
            if(recommend && info.Categories.Contains(ModCategories.Library)) return;
            hits.Add(new(name,url,string.Join("・",info.Categories),score));
        }
        var notes=new List<string>();
        var filters=new List<string[]>{new[]{"project_type:mod"}};
        if(mc!="") filters.Add(["versions:"+mc]);
        if(loader!="") filters.Add(["categories:"+loader.ToLowerInvariant()]);
        try
        {
            var r=await api.Request("https://api.modrinth.com/v2/search?limit=100&query="+Uri.EscapeDataString(query)+"&facets="+Uri.EscapeDataString(JsonSerializer.Serialize(filters)),null,ct);
            foreach(var x in r.Field("hits").Items()) Add(x.Text("project_id"),x.Text("slug"),x.Text("title"),"https://modrinth.com/mod/"+x.Text("slug"),x.Field("categories").Items().Select(v=>v.ToString()));
        }
        catch(Exception ex) when(!ct.IsCancellationRequested){notes.Add("Modrinth  "+ex.Message);}
        if(ModDistribution.Key is {Length:>0} key)
        {
            int type=loader.ToLowerInvariant() switch {"forge"=>1,"fabric"=>4,"neoforge"=>6,_=>0};
            try
            {
                var r=await api.CurseForgeDataAsync("mods/search?gameId=432&classId=6&pageSize=50&searchFilter="+Uri.EscapeDataString(query)+
                    (mc!=""?"&gameVersion="+Uri.EscapeDataString(mc):"")+(type>0?"&modLoaderType="+type:""),key,ct);
                foreach(var x in r.Items()) Add(x.Text("id"),x.Text("slug"),x.Text("name"),x.Field("links").Text("websiteUrl"),x.Field("categories").Items().Select(v=>v.Text("slug")));
            }
            catch(Exception ex) when(!ct.IsCancellationRequested){notes.Add("CurseForge  "+ex.Message);}
        }
        else notes.Add("CurseForge キー未設定");
        var results=hits.DistinctBy(h=>Key(h.Title));
        if(recommend) results=results.OrderByDescending(h=>h.Score);
        return (results.ToList(),string.Join("   ",notes));
    }

    internal record Request(DateTime Time,string From,string Url);
    static readonly object Gate=new();
    static string Inbox(string data)=>Path.Combine(data,"mod-requests.json");
    internal static List<Request> Read(string data)
    {
        lock(Gate) return File.Exists(Inbox(data))?JsonSerializer.Deserialize<List<Request>>(File.ReadAllText(Inbox(data)))??[]:[];
    }
    internal static bool Valid(string link)=>link.Length<256 && Regex.IsMatch(link,
        @"\Ahttps://(?:www\.)?(?:modrinth\.com/mod|curseforge\.com/minecraft/mc-mods)/[a-zA-Z0-9_-]+/?\z");
    internal static async Task<int> Receive(HttpListenerRequest req,string data)
    {
        if(req.HttpMethod!="POST" || req.Headers["X-CraftSync-Action"]!="request" || req.ContentLength64 is <1 or >2048) return 400;
        using var reader=new StreamReader(req.InputStream,Encoding.UTF8);
        Request? incoming;
        try{incoming=JsonSerializer.Deserialize<Request>(await reader.ReadToEndAsync());}
        catch(JsonException){return 400;}
        if(incoming==null || incoming.From is not {Length:>0 and <=64} || incoming.From.Any(char.IsControl) ||
            incoming.Url==null || !Valid(incoming.Url) || ModExclusion.IsBlocked(incoming.Url.Split('/').Last(x=>x.Length>0))) return 400;
        lock(Gate)
        {
            var rows=Read(data);
            if(rows.Any(x=>x.Url==incoming.Url && x.From==incoming.From && x.Time>DateTime.UtcNow.AddDays(-1))) return 409;
            if(rows.Count(x=>x.Time>DateTime.UtcNow.AddMinutes(-1))>=20) return 429;
            Directory.CreateDirectory(data);
            rows.Insert(0,incoming with{Time=DateTime.UtcNow});
            File.WriteAllText(Inbox(data)+".tmp",JsonSerializer.Serialize(rows.Take(500)));
            File.Move(Inbox(data)+".tmp",Inbox(data),true);
            return 201;
        }
    }
}
