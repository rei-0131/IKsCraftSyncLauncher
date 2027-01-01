using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using IKsCraftSyncLauncher.Models;
using static IKsCraftSyncLauncher.Services.BuildAnalyzer;

namespace IKsCraftSyncLauncher.Services;

public sealed class BuildInstaller(ModrinthService api, Action<string> log, Func<string,bool> confirm)
{
    private static readonly HttpClient Downloads = new() { Timeout = TimeSpan.FromMinutes(8) };
    private readonly HashSet<string> approved = [];
    public const string LegacyRelease = "0.6.3";
    private const string LegacyHash = "3d3969c7594f55b76dfdffd63605ee7d974845176fb3374ac4bc92b26e424ee6";
    internal static string Alias(string id) => id switch
    {
        "codechickenlib" => TrustedModSources.Chicken, "brandonscore" => TrustedModSources.Brandon,
        "irons_lib" => "9nfaJPtX", "resourcefullib" => "G1hIVOrD", "resourcefulconfig" => "M1953qlQ",
        "toadlib" => "CYQ7VYrM",
        "cloth_config" or "cloth-config2" => "cloth-config",
        "fabric" => "fabric-api", "forgeconfigapiport" => "forge-config-api-port",
        "sophisticatedcore" => "sophisticated-core", "moonlight" => "moonlight",
        "geckolib3" => "geckolib", "kotlinforforge" => "kotlin-for-forge",
        "fabric-language-kotlin" => "Ha28R6CL", "architectury" => "architectury-api",
        "curios" => "curios", "ftblibrary" => "ftb-library", "bookshelf" => "bookshelf-lib",
        "cloth-config" => "9s6osm5g", "terrablender" => "kkmrDlKT",
        "jade" => "nvQzSEkH", "balm" => "balm", "fabric-api" => "P7dR8mSH", _ => id
    };
    private static string Bridge(string id) => id switch
    {
        "baubles" => "curios", "waila" or "theoneprobe" => "jade", "nei" or "notenoughitems" => "jei",
        "patchouli" or "curios" or "geckolib" or "architectury" or "pehkui" => id,
        _ => ""
    };
    private static string Key(string id) => ModSidePolicy.IsGraveStone(id) ? "gravestone" :
        new(id.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
    private bool Allow(string name, string reason)
    {
        if (approved.Contains(name)) return true;
        if (!confirm($"{reason}\n\n{name} と必須ライブラリを生成先に追加しますか？\n互換動作は保証されません。拒否すると構築を中止します。")) return false;
        approved.Add(name);
        return true;
    }

    public async Task ComposeAsync(BuildDraft draft, List<BuildMod> mods, List<BasicModEntry> entries,
        IProgress<SyncProgressInfo> progress, CancellationToken token)
    {
        var r = draft.Recipe;
        foreach (var m in mods.Where(m => !m.Client && !m.Server))
            draft.Warnings.Add($"除外  {m.File}  {m.Route}  {m.Side}");
        foreach (var target in new[] { ModTarget.Client, ModTarget.Server })
        {
            bool server = target == ModTarget.Server;
            var selected = mods.Where(m => server ? m.Server && m.ServerAllowed : m.Client && m.ClientAllowed).ToList();
            var excluded = mods.Except(selected).Where(m=>m.Route is not (Unsupported or Blocked)).ToList();
            var excludedIds = excluded.SelectMany(m=>m.Ids.Append(m.Name)).Select(Key).ToHashSet();
            var excludedProjects = excluded.Select(m=>m.Project).Where(id=>id!="").Except(selected.Select(m=>m.Project)).ToHashSet();
            foreach (var id in excluded.SelectMany(m=>m.Ids).Except(selected.SelectMany(m=>m.Ids)))
                excludedProjects.Add(Alias(id));
            draft.Exclusions[target] = excludedProjects;
            if (selected.SelectMany(m => m.Ids).GroupBy(id => id).FirstOrDefault(g => g.Count() > 1) is { } dup)
                throw new InvalidDataException($"重複している {dup.Key} の導入先を確認してください。");
            string destination = server ? draft.Server : draft.Client;
            var dir = Directory.CreateDirectory(Path.Combine(destination, "mods")).FullName;
            var supplied = new Dictionary<string,string>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var required = new Dictionary<string,string>();
            var fabric = new Dictionary<string,string>();
            var legacy = new Dictionary<string,HashSet<string>>();
            bool sinytra = selected.Any(m => m.Route == Sinytra);
            if (sinytra && selected.RemoveAll(m => m.Route == Sinytra && (m.Project == "P7dR8mSH" || m.Id == "fabric-api")) > 0)
                log("Fabric API は Forgified Fabric API に置き換えます。");
            bool hasSinytra = selected.Any(m => m.Project == "u58R1TMW" || m.Id == "connector" || m.File.StartsWith("connector-",StringComparison.OrdinalIgnoreCase));
            bool hasLegacy = selected.Any(m => m.Id == "legacyconnector" || m.File.StartsWith("legacyconnector-",StringComparison.OrdinalIgnoreCase));
            bool useLegacy = hasLegacy || selected.Any(m => m.Route == Legacy);
            log($"{target.Label()}用の構成を作成中");
            foreach (var row in selected.OrderBy(m => m.Route == Native ? 1 : 0))
            {
                if (row.Route is Blocked or Unsupported || ModExclusion.IsBlocked(row.File)) continue;
                if (row.Route == Native)
                {
                    required[row.Project] = "";
                    log("通常対応版を優先  " + row.Name);
                    continue;
                }
                string output = Path.Combine(dir, row.Route == Legacy ? row.Mc : "", row.File);
                if (File.Exists(output)) throw new IOException("JAR名が重複しています " + row.File);
                BuildFiles.Copy(row.Path, output, token);
                using var stream = File.OpenRead(output);
                if (!Convert.ToHexStringLower(await SHA512.HashDataAsync(stream,token)).Equals(row.Hash,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("解析後に変更されました " + row.File);
                if (row.Project != "") supplied[row.Project] = row.Release;
                foreach (var id in row.Ids)
                    if (TrustedModSources.Project(id) is { } library) supplied[library.ProjectId] = row.Release;
                foreach (string id in row.Ids) ids.Add(Key(id));
                if (row.Route is Legacy or Sinytra)
                    draft.Routes[row.Hash] = $"{row.Route} / {row.Loader} {row.Mc}";
            }

            var importer = new BasicModImportService(api) { Supplied = supplied, PreserveExisting = true,
                RequestedVersions = required, ExcludedProjects = excludedProjects };
            async Task<List<BasicModImportResult>> Import(BasicModImportService service, IEnumerable<string> names,
                string loader, string mc, string root)
            {
                var results = await service.ImportAsync(root,mc,loader,names.Distinct(StringComparer.OrdinalIgnoreCase),progress,token,target,r.Version);
                token.ThrowIfCancellationRequested();
                foreach (var result in results)
                {
                    if (result.Changed) log($"＋ {target.Label()}  {result.FileName}  {result.Source}");
                    else if (result.Status != BasicModImportStatus.AlreadyInstalled)
                        log($"保留  {result.ModName}  {result.Message}");
                }
                return results;
            }
            async Task EnsureSinytra()
            {
                if (!hasSinytra)
                {
                    if (!Allow(Sinytra,"同一Minecraft版の Fabric MOD を検出しました。")) throw new OperationCanceledException();
                    required["u58R1TMW"] = "";
                }
                if (!ids.Contains("forgifiedfabricapi") && !supplied.ContainsKey("Aqlf1Shp")) required["Aqlf1Shp"] = "";
            }
            if (useLegacy)
            {
                if (!hasLegacy)
                {
                    if (!Allow(Legacy,"旧Forge MODを検出しました。公式GitHubの v" + LegacyRelease + " を使用します。"))
                        throw new OperationCanceledException();
                    await DownloadLegacyAsync(dir,token);
                }
                if (!ids.Contains("terrablender")) required["kkmrDlKT"] = "";
            }
            if (sinytra || hasSinytra) await EnsureSinytra();
            if (r.Dependencies)
            foreach (var row in selected.Where(m => m.Route is Normal or Legacy or Sinytra))
            {
                foreach (var dep in row.Needs)
                {
                    if (dep.Id is "minecraft" or "java" or "forge" or "neoforge" or "fabricloader" or "javafml" ||
                        dep.Side == (server ? "CLIENT" : "SERVER")) continue;
                    if (ModExclusion.IsBlocked(dep.Id)) throw new InvalidDataException(row.Name + " は禁止MODを必要とします。");
                    if (row.Route == Sinytra && (dep.Id is "fabric" or "fabric-api" or "P7dR8mSH" || dep.Id.StartsWith("fabric-") && dep.Id != "fabric-language-kotlin")) continue;
                    var found = selected.FirstOrDefault(m => m.Ids.Contains(dep.Id) || m.Project == dep.Id);
                    if (found != null)
                    {
                        // A bare Maven version is a recommendation. [version] is an exact requirement.
                        bool recommended = row.Loader is "Forge" or "NeoForge" && Version.TryParse(dep.Range,out _);
                        if (!recommended && found.Route != Native && !Fits(found.Version, dep.Range))
                            draft.Warnings.Add($"{row.Name} が要求する {dep.Id} {dep.Range} と {found.Version} の整合性をテストします。");
                        continue;
                    }
                    string reference = Alias(dep.Id);
                    if (row.Route == Legacy)
                    {
                        string bridge = Bridge(dep.Id);
                        if (bridge != "") { if (!ids.Contains(Key(bridge))) required[Alias(bridge)] = ""; }
                        else
                        {
                            if (!legacy.TryGetValue(row.Mc, out var needs)) legacy[row.Mc] = needs = [];
                            needs.Add(reference);
                        }
                        continue;
                    }
                    var requests = row.Route == Sinytra ? fabric : required;
                    if (row.Route == Normal && dep.Id == reference && dep.Id != "" && dep.Release == "")
                        importer.DependencyIds.Add(dep.Id);
                    var release = BasicModImportService.CompatibleRelease(row.Release,reference,dep.Release);
                    if (row.Route == Normal && r.Loader is "Forge" or "NeoForge")
                        importer.RequireRange(reference,dep.Range,r.Minecraft);
                    if (requests.TryGetValue(reference, out var other) && other != "" && release != "" && release != other)
                        throw new InvalidDataException($"前提MOD {dep.Id} の指定版が競合しています。");
                    if (!requests.ContainsKey(reference) || release.Length > 0) requests[reference] = release;
                }
            }

            var choices = entries.Where(e => e.Utility ? r.Utilities : e.Preset ? r.Performance : true).ToList();
            var names = ModSidePolicy.Names(choices,target,r.Loader,r.Waystones)
                .Where(n => !ids.Contains(Key(n)) && !excludedIds.Contains(Key(n))).ToList();
            if (r.Loader == "NeoForge" && r.Minecraft == "1.21.1" || r.Loader == "Forge" && r.Minecraft == "1.20.1")
            foreach (string name in names.ToArray())
            {
                if (!choices.Any(e => e.Utility && e.ModName == name) || CurseForgePresets.Find(name,r.Minecraft,r.Loader) != null ||
                    ModSidePolicy.IsGraveStone(name) || TrustedModSources.Project(name) != null) continue;
                ModrinthService.ModProject? project;
                try
                {
                    project = await api.FindProjectAsync(name,token);
                    if (project == null || supplied.ContainsKey(project.ProjectId) || excludedProjects.Contains(project.ProjectId) ||
                        (await api.GetVersionsAsync(project.ProjectId,r.Minecraft,r.Loader,token)).Count > 0) continue;
                    if (!(await api.GetVersionsAsync(project.ProjectId,r.Minecraft,"Fabric",token)).Any(v =>
                        ModSidePolicy.Combine(project.Side,v.Side).Allows(target))) continue;
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or TimeoutException or HttpIOException)
                {
                    log($"互換版を確認できないため通常版を試します  {name}  {ex.Message}");
                    continue;
                }
                await EnsureSinytra();
                names.Remove(name);
                fabric[project.ProjectId] = "";
            }
            var all = await Import(importer,required.Keys.Concat(names),r.Loader,r.Minecraft,destination);
            foreach (var result in all.Where(x => !x.Changed && x.Status != BasicModImportStatus.AlreadyInstalled))
            {
                if (result.ModName is "u58R1TMW" or "Aqlf1Shp" or "kkmrDlKT" || selected.Any(m => m.Route == Native && m.Project == result.ModName))
                    throw new InvalidDataException($"{result.ModName} を導入できません。{result.Message}");
                if (required.ContainsKey(result.ModName) || result.Status == BasicModImportStatus.Failed)
                    draft.Warnings.Add(target.Label() + "  " + result.ModName + "  " + result.Message);
            }
            if (fabric.Count > 0)
            {
                var results = await Import(new BasicModImportService(api) { PreserveExisting = true, Supplied = supplied,
                    RequestedVersions = fabric, Sinytra = true, ExcludedProjects = excludedProjects }, fabric.Keys, "Fabric", r.Minecraft,destination);
                foreach (var result in results.Where(x => x.Changed))
                {
                    using var stream = File.OpenRead(Path.Combine(dir,result.FileName));
                    draft.Routes[Convert.ToHexStringLower(await SHA512.HashDataAsync(stream,token))] = Sinytra + " / Fabric " + r.Minecraft;
                }
                foreach (var result in results.Where(x => !x.Changed && x.Status != BasicModImportStatus.AlreadyInstalled))
                    draft.Warnings.Add("Fabric 前提MOD " + result.ModName + "  " + result.Message);
            }
            foreach (var (mc, refs) in legacy)
            {
                string work = Path.Combine(draft.Trial,target.ToString(),mc);
                var results = await Import(importer, refs, "Forge",mc,work);
                foreach (var res in results)
                {
                    if (res.Changed) BuildFiles.Copy(Path.Combine(work,"mods",res.FileName),Path.Combine(dir,mc,res.FileName),token);
                    else if (res.Status != BasicModImportStatus.AlreadyInstalled) draft.Warnings.Add($"{mc}  {res.ModName}  {res.Message}");
                }
            }
            var check = new ScannedPack(r.Name);
            foreach (var path in BuildFiles.Files(dir).Where(f => f.EndsWith(".jar",StringComparison.OrdinalIgnoreCase)))
            {
                if (ModExclusion.ContainsBlockedMod(path)) throw new InvalidDataException(ModExclusion.Message);
                ModHistoryScanner.ReadJar(path,check,false,r.Loader);
            }
            foreach (var dupe in check.Jars.GroupBy(j=>j.File.Id).Where(g => g.Select(j=>j.File.Hash).Distinct().Count()>1))
                throw new InvalidDataException("構築後にMOD IDが重複しました " + dupe.Key + " / " + string.Join(", ",dupe.Select(j=>j.File.Jar)));
            log($"{target.Label()}  {check.Jars.Select(j=>j.File.Hash).Distinct().Count()} JAR");
        }
    }

    public static async Task DownloadLegacyAsync(string dir, CancellationToken token)
    {
        string file = $"legacyconnector-{LegacyRelease}.jar";
        string url = $"https://github.com/KyleBeep/Legacy-Connector/releases/download/v{LegacyRelease}/{file}";
        string temp = Path.Combine(dir,Guid.NewGuid()+".tmp");
        try
        {
            await BuildDownload.GetAsync(Downloads,url,token,async (response,t)=>
            {
                using var stream = File.Create(temp);
                await response.Content.CopyToAsync(stream,t);
                return true;
            });
            using (var read = File.OpenRead(temp))
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(read,token)) != LegacyHash)
                    throw new InvalidDataException("Legacy Connector の SHA-256 が一致しません。");
            File.Move(temp,Path.Combine(dir,file));
        }
        finally { File.Delete(temp); }
    }
}
