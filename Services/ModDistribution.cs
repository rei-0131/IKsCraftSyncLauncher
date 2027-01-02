using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

internal sealed class ModDistribution(ModMetadataService api)
{
    const string CF = "https://api.curseforge.com/v1/";
    const string MR = "https://api.modrinth.com/v2/";
    internal static string? Key => CurseForgeAccess.Local.Read();
    internal static bool Jar(string path) => path.EndsWith(".jar",StringComparison.OrdinalIgnoreCase);
    internal static bool CurseUrl(string url) => ModHistoryStore.ValidLink(url,"edge.forgecdn.net","mediafilez.forgecdn.net","media.forgecdn.net")
        && new Uri(url).AbsolutePath.StartsWith("/files/",StringComparison.Ordinal) && Clean(url);
    static bool Clean(string url) => url.Length <= 2048 && !url.Any(char.IsControl) &&
        !url.Contains('\\') && !url.Contains('?') && !url.Contains('#') && Jar(new Uri(url).AbsolutePath);
    internal static bool DownloadUrl(string url) => CurseUrl(url) ||
        ModHistoryStore.ValidLink(url,"cdn.modrinth.com") && new Uri(url).AbsolutePath.StartsWith("/data/",StringComparison.Ordinal) && Clean(url);
    internal static bool Page(string url) => url is not null && url.Length <= 2048 && !url.Any(char.IsControl) && !url.Contains('\\') &&
        (ModHistoryStore.ValidLink(url,"modrinth.com","www.modrinth.com") && new Uri(url).AbsolutePath.StartsWith("/mod/") ||
         ModHistoryStore.ValidLink(url,"www.curseforge.com","curseforge.com") && new Uri(url).AbsolutePath.StartsWith("/minecraft/mc-mods/"));

    internal static bool Permitted(JsonElement project, JsonElement file) =>
        project.Text("gameId")=="432" && project.Text("classId")=="6" &&
        project.Field("allowModDistribution").ValueKind == JsonValueKind.True &&
        project.Field("isAvailable").ValueKind == JsonValueKind.True &&
        file.Field("isAvailable").ValueKind == JsonValueKind.True &&
        int.TryParse(project.Text("id"),out int id) && id>0 && file.Text("modId")==project.Text("id") &&
        !ModExclusion.IsBlocked(project.Text("slug")) && !ModExclusion.IsBlocked(project.Text("id")) &&
        CurseUrl(file.Text("downloadUrl"));

    // Verified pins constrain the release, but don't grant permission to download it.
    internal static async Task<string?> PinnedUrlAsync(string slug,string fileId,CancellationToken token)
    {
        if (Key is not {Length:>0} key || !int.TryParse(fileId,out _)) return null;
        var service = new ModMetadataService();
        var data = await service.CurseForgeDataAsync("mods/search?gameId=432&classId=6&slug="+Uri.EscapeDataString(slug),key,token);
        var project = data.Items().FirstOrDefault(p=>p.Text("slug")==slug);
        if (!int.TryParse(project.Text("id"),out int id) || project.Field("allowModDistribution").ValueKind!=JsonValueKind.True) return null;
        var file = await service.CurseForgeDataAsync($"mods/{id}/files/{fileId}",key,token);
        return file.Text("id")==fileId && Permitted(project,file) ? file.Text("downloadUrl") : null;
    }

    private readonly SemaphoreSlim gate = new(1,1);
    private readonly Dictionary<string,(DateTime Expires,ModOrigin Origin)> cache = new(StringComparer.OrdinalIgnoreCase);
    private sealed record Item(FileEntry Entry,string Sha512,uint? Fingerprint,string Sha1);
    public async Task ResolveAsync(ModpackManifest manifest,string root,string? key,CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            bool useCf = !string.IsNullOrWhiteSpace(key);
            string CacheKey(FileEntry f) => (useCf ? "cf-" : "mr-")+f.Hash;
            var pending = new List<Item>();
            foreach (var f in manifest.Files.Where(f=>Jar(f.Path)))
            {
                token.ThrowIfCancellationRequested();
                if (cache.TryGetValue(CacheKey(f),out var known) && known.Expires>DateTime.UtcNow)
                {
                    f.Origin=known.Origin;
                    continue;
                }
                string path = SyncClient.GetSafePath(root,f.Path);
                f.Origin=new("","","","元ファイルが変更されています。ホストでパックを更新してください。");
                if (!File.Exists(path)) continue;
                using var stream=File.OpenRead(path);
                if (stream.Length!=f.Size || !Convert.ToHexString(await SHA256.HashDataAsync(stream,token)).Equals(f.Hash,StringComparison.OrdinalIgnoreCase)) continue;
                var scan = new ScannedPack("distribution");
                ModHistoryScanner.ReadJar(path,scan,useCf);
                var jar=scan.Jars.First();
                string page = new[]{jar.Info.Modrinth,jar.Info.CurseForge}.FirstOrDefault(Page) ?? "";
                var author=jar.Info.Authors;
                f.Origin=new("",page,author.Length>180 ? author[..180] : author,
                    useCf ? "配布許可または一致する公開ファイルを確認できません。" : "Modrinth で一致する版がなく、CurseForge API は未設定です。");
                stream.Position=0;
                pending.Add(new(f,jar.File.Hash,jar.Fingerprint,useCf ? Convert.ToHexString(await SHA1.HashDataAsync(stream,token)) : ""));
            }
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(35));
            foreach(var batch in pending.Chunk(60))
            {
                try
                {
                    var hashes=batch.Select(i=>i.Sha512).Distinct().ToArray();
                    var versions=await api.Request(MR+"version_files",new {hashes,algorithm="sha512"},limit.Token);
                    foreach(var i in batch)
                    {
                        var v=versions.Field(i.Sha512);
                        var id=v.Text("project_id");
                        var file=v.Field("files").Items().FirstOrDefault(f=>f.Field("hashes").Text("sha512")==i.Sha512);
                        string url=file.Text("url");
                        if (id=="" || !id.All(char.IsAsciiLetterOrDigit) || ModExclusion.IsBlocked(id) || v.Text("status")!="listed" ||
                            !DownloadUrl(url) || !ModHistoryStore.ValidLink(url,"cdn.modrinth.com") ||
                            !url.StartsWith("https://cdn.modrinth.com/data/"+id+"/",StringComparison.Ordinal)) continue;
                        i.Entry.Origin=new(url,"https://modrinth.com/mod/"+id,i.Entry.Origin!.Author,"公開版とSHA-512が一致");
                    }
                }
                catch(Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
                {
                    foreach(var i in batch) i.Entry.Origin=i.Entry.Origin! with {Note="Modrinth に接続できません。再度確認してください。"};
                }
                if(useCf)
                {
                    var rest=batch.Where(i=>i.Entry.Origin!.Url=="" && i.Fingerprint!=null).ToArray();
                    if(rest.Length==0) continue;
                    try { await ResolveCurseAsync(rest,key!,limit.Token); }
                    catch(Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
                    {
                        foreach(var i in rest) i.Entry.Origin=i.Entry.Origin! with {Note="CurseForge の認証・通信を確認してください。"};
                    }
                }
            }
            if(cache.Count>5000) cache.Clear();
            foreach(var i in pending)
                if(i.Entry.Origin is {} origin && (origin.Url!="" || !useCf))
                    cache[CacheKey(i.Entry)]=(DateTime.UtcNow.AddMinutes(origin.Provider=="Modrinth"?30:2),origin);
        }
        finally { gate.Release(); }
    }

    async Task ResolveCurseAsync(Item[] items,string key,CancellationToken token)
    {
        var fingerprints=items.Select(i=>i.Fingerprint!.Value).Distinct().ToArray();
        var result=await api.Request(CF+"fingerprints/432",new { fingerprints },token,key);
        var files=result.Field("data").Field("exactMatches").Items().Select(m=>m.Field("file")).ToArray();
        var modIds=files.Select(f=>f.Field("modId")).Where(x=>x.ValueKind==JsonValueKind.Number && x.TryGetInt32(out _)).Select(x=>x.GetInt32()).Distinct().ToArray();
        if(modIds.Length==0) return;
        var mods=await api.Request(CF+"mods",new {modIds},token,key);
        foreach(var i in items)
        {
            var f=files.FirstOrDefault(x=>x.Text("fileFingerprint")==i.Fingerprint.ToString() &&
                x.Field("hashes").Items().Any(h=>h.Text("algo")=="1" && h.Text("value").Equals(i.Sha1,StringComparison.OrdinalIgnoreCase)));
            var p=mods.Field("data").Items().FirstOrDefault(m=>m.Text("id")==f.Text("modId"));
            if(p.ValueKind!=JsonValueKind.Object) continue;
            bool allowed=Permitted(p,f);
            var link=p.Field("links").Text("websiteUrl");
            if(Page(link) && int.TryParse(f.Text("id"),out int fileId)) link=link.TrimEnd('/')+"/files/"+fileId;
            var author=string.Join(", ",p.Field("authors").Items().Take(6).Select(a=>a.Text("name")));
            i.Entry.Origin=new(allowed?f.Text("downloadUrl"):"",Page(link)?link:i.Entry.Origin!.Page,
                author.Length is >0 and <200 ? author:i.Entry.Origin!.Author,allowed?"作者の配布許可を確認済み":"自動配布の許可またはダウンロード先を確認できません。");
        }
    }
}
