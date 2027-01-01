using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

// Resolve explicit loader dependencies only. Never select a similarly named search hit
// or infer a download URL for files that the publisher has not made available.
internal sealed class CurseForgeDependencies(ModMetadataService metadata, string key)
{
    internal static CurseForgeDependencies? Configured() =>
        Environment.GetEnvironmentVariable("CURSEFORGE_API_KEY")?.Trim() is { Length: > 0 } key ? new(new(),key) : null;

    private static string Normalize(string s) => s.ToLowerInvariant().Replace("-","").Replace("_","").Replace(" ","");

    public async Task<BasicModImportResult> ImportAsync(ModrinthService downloader, string id, string mc, string loader,
        string loaderVersion, IEnumerable<string> ranges, string temp, ModTarget target,
        IProgress<SyncProgressInfo>? progress, CancellationToken token)
    {
        var result = new BasicModImportResult { ModName=id, Target=target };
        BasicModImportResult Reject(string reason)
        {
            result.Message = "CurseForge  " + reason;
            return result;
        }
        int type = loader.ToLowerInvariant() switch { "forge"=>1,"fabric"=>4,"neoforge"=>6,_=>0 };
        if (type == 0 || !Regex.IsMatch(id,@"^[a-z][a-z0-9_-]{1,63}$") || ModExclusion.IsBlocked(id))
            return Reject("対象のMOD IDまたはローダーを確認できません。");
        var matches = await metadata.CurseForgeDataAsync("mods/search?gameId=432&classId=6&searchFilter=" +
            Uri.EscapeDataString(id.Replace('_',' ')),key,token);
        var projects = matches.Items().Where(p=>p.Text("gameId")=="432" && p.Text("classId")=="6" &&
            (Normalize(p.Text("slug")) == Normalize(id) || Normalize(p.Text("name")) == Normalize(id))).ToList();
        if (projects.Count != 1) return Reject("該当するプロジェクトを一意に特定できません。");
        var project = projects.Single();
        if (!int.TryParse(project.Text("id"),out int projectId) || ModExclusion.IsBlocked(project.Text("id")) ||
            ModExclusion.IsBlocked(project.Text("slug")) || ModExclusion.IsBlocked(project.Text("name")) ||
            project.Field("allowModDistribution").ValueKind == JsonValueKind.False ||
            project.Field("isAvailable").ValueKind != JsonValueKind.True) return Reject("自動配布が許可されたプロジェクトを確認できません。");
        result.Title = project.Text("name");
        var list = await metadata.CurseForgeDataAsync($"mods/{projectId}/files?gameVersion={Uri.EscapeDataString(mc)}&modLoaderType={type}",key,token);
        var files = list.Items().Where(f=>f.Text("modId")==project.Text("id") && f.Text("releaseType")=="1" &&
            f.Field("isAvailable").ValueKind == JsonValueKind.True &&
            f.Field("gameVersions").Items().Any(v=>v.ToString()==mc) &&
            f.Field("gameVersions").Items().Any(v=>v.ToString().Equals(loader,StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(f=>f.Text("fileDate")).Take(3);
        foreach (var file in files)
        {
            string url = file.Text("downloadUrl"), name = file.Text("fileName");
            string digest = file.Field("hashes").Items().FirstOrDefault(h=>h.Text("algo")=="1").Text("value");
            if (!ModHistoryStore.ValidLink(url,"edge.forgecdn.net","mediafilez.forgecdn.net","media.forgecdn.net") ||
                !Regex.IsMatch(digest,@"\A[a-fA-F0-9]{40}\z") || name.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
                !name.EndsWith(".jar",StringComparison.OrdinalIgnoreCase) || ModExclusion.IsBlocked(name)) continue;
            await downloader.DownloadFileAsync(url,temp,token,progress,id);
            using (var stream = File.OpenRead(temp))
                if (!Convert.ToHexString(await SHA1.HashDataAsync(stream,token)).Equals(digest,StringComparison.OrdinalIgnoreCase))
                {
                    result.Status = BasicModImportStatus.Failed;
                    return Reject("公式APIのSHA-1とダウンロード内容が一致しません。");
                }
            if (ModExclusion.ContainsBlockedMod(temp)) return Reject(ModExclusion.Message);
            var scan = new ScannedPack(id);
            ModHistoryScanner.ReadJar(temp,scan,false,loader);
            var jar = scan.Jars.FirstOrDefault(j=>j.File.Id==id && j.Loader.Equals(loader,StringComparison.OrdinalIgnoreCase));
            if (jar == null || ranges.Any(r=>jar.File.Version=="不明" || !BuildAnalyzer.Fits(jar.File.Version,r))) continue;
            var needs = BuildAnalyzer.Requirements(temp,loader);
            if (needs.Any(dep=>ModExclusion.IsBlocked(dep.Id) || dep.Id=="minecraft" && !BuildAnalyzer.Fits(mc,dep.Range) ||
                dep.Id.Equals(loader,StringComparison.OrdinalIgnoreCase) && !BuildAnalyzer.Fits(loaderVersion,dep.Range))) continue;
            result.Side = ModHistoryScanner.DeclaredSide(temp);
            if (result.Side != ModSide.Unknown && !result.Side.Allows(target)) return Reject(result.Side.Label());
            string dir = Path.GetDirectoryName(temp)!;
            string destination = Path.Combine(dir,name);
            foreach (var existing in Directory.EnumerateFiles(dir,"*.jar"))
            {
                var prior = new ScannedPack(id);
                ModHistoryScanner.ReadJar(existing,prior,false,loader);
                if (prior.Jars.Any(j=>j.File.Id==id))
                {
                    result.Status = BasicModImportStatus.AlreadyInstalled;
                    return Reject("構築先にある版を維持しました。");
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp,destination);
            result.FileName = name;
            result.Source = new Uri(url).Host;
            result.FileSize = new FileInfo(destination).Length;
            result.Status = BasicModImportStatus.Added;
            return result;
        }
        return Reject("MOD ID・対応版・導入先を確認できる正式版がありません。");
    }
}
