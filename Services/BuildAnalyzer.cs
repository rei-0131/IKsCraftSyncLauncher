using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;
using Tomlyn;
using Tomlyn.Model;

namespace IKsCraftSyncLauncher.Services;

public sealed class BuildAnalyzer
{
    public const string Legacy = "Legacy Connector", Sinytra = "Sinytra Connector", Native = "通常版へ変更",
        Blocked = "導入禁止", Unsupported = "非対応", Normal = "通常";
    private static readonly string[] LegacyVersions = ["1.20.1","1.19.2","1.18.2","1.17.1","1.16.5","1.12.2",
        "1.11.2","1.10.2","1.9.4","1.8.9","1.7.10","1.6.4","1.5.2","1.4.7","1.2.5","b1.7.3"];
    public static string Route(BuildRecipe r, string game, string loader, bool native)
    {
        bool same = game == "" || game == r.Minecraft;
        if (same && (loader == "" || loader.Equals(r.Loader, StringComparison.OrdinalIgnoreCase))) return Normal;
        if (native) return Native;
        if (loader == "Forge" && r.Loader == "NeoForge" && r.Minecraft == "1.21.1" && LegacyVersions.Contains(game)) return Legacy;
        if (loader == "Fabric" && same && (r.Loader == "NeoForge" && r.Minecraft == "1.21.1" ||
            r.Loader == "Forge" && r.Minecraft == "1.20.1")) return Sinytra;
        return Unsupported;
    }

    public static string GameHint(string path, string modVersion = "")
    {
        var matches = Regex.Matches(Path.GetFileNameWithoutExtension(path),
            @"(?i)(?:^|[^\d.])(mc)?(1\.(?:[6-9]|1\d|2\d)\.\d{1,2})(?![\d.])");
        return matches.OrderByDescending(m=>m.Groups[1].Success)
            .Where(m=>m.Groups[1].Success || m.Groups[2].Value != modVersion && Version.Parse(m.Groups[2].Value).Build <= 12)
            .Select(m=>m.Groups[2].Value).FirstOrDefault() ?? "";
    }

    public static bool Fits(string version, string range)
    {
        if (range is "" or "*" or "不明" || version is "" or "不明" || range.Contains('$')) return true;
        if (range.Contains("||")) return range.Split("||").Any(s => Fits(version, s.Trim()));
        // Forge libraries can use a Minecraft prefix on both the version and the range.
        // Comparing only the first dotted number would collapse 1.20.1-1 and 1.20.1-2.
        var prefix = Regex.Match(range, @"^[\[(]\s*,?\s*(1\.\d+(?:\.\d+)?[-:])(?=\d)").Groups[1].Value;
        if (prefix.Length > 0 && version.StartsWith(prefix,StringComparison.Ordinal))
        {
            version = version[prefix.Length..];
            range = range.Replace(prefix,"",StringComparison.Ordinal);
        }
        static Version? Parse(string s)
        {
            if (int.TryParse(s, out int major) && major >= 0) return new Version(major,0,0,0);
            return Version.TryParse(Regex.Match(s, @"\d+(\.\d+){1,3}").Value, out var v)
                ? new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision)) : null;
        }
        var actual = Parse(version);
        if (actual == null) return true;
        if (range.StartsWith('[') || range.StartsWith('('))
        {
            string[] bounds = range.Trim('[',']','(',')').Split(',');
            if (bounds.Length == 1) return Parse(bounds[0]) is not Version exact || exact == actual;
            if (bounds.Length > 2) return true;
            if (Parse(bounds[0]) is Version lo && (actual < lo || range.StartsWith('(') && actual == lo)) return false;
            return Parse(bounds[1]) is not Version hi || actual < hi || range.EndsWith(']') && actual == hi;
        }
        if (range.EndsWith(".x") || range.EndsWith(".*")) return version.StartsWith(range[..^1]);
        if (Parse(range) is not Version bound) return true;
        if (range.StartsWith(">=")) return actual >= bound;
        if (range.StartsWith("<=")) return actual <= bound;
        if (range.StartsWith('>')) return actual > bound;
        if (range.StartsWith('<')) return actual < bound;
        if (range.StartsWith('~')) return actual >= bound && actual.Minor == bound.Minor && actual.Major == bound.Major;
        return range.StartsWith('^') ? actual >= bound && actual.Major == bound.Major : actual == bound;
    }

    internal static List<BuildDependency> Requirements(string path, string loader)
    {
        using var zip = ZipFile.OpenRead(path);
        var deps = new List<BuildDependency>();
        if (loader == "Fabric")
        {
            string json = ModHistoryScanner.ReadEntry(zip, "fabric.mod.json");
            if (json == "") return deps;
            using var doc = JsonDocument.Parse(json, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.Field("depends") is { ValueKind: JsonValueKind.Object } map)
                foreach (var p in map.EnumerateObject())
                    deps.Add(new(p.Name, p.Value.ValueKind == JsonValueKind.Array ?
                        string.Join(" || ",p.Value.Items()) : p.Value.ToString()));
        }
        else
        {
            string text = loader == "NeoForge" ? ModHistoryScanner.ReadEntry(zip, "META-INF/neoforge.mods.toml") : "";
            if (text.Length == 0) text = ModHistoryScanner.ReadEntry(zip, "META-INF/mods.toml");
            if (text.Length == 0) return deps;
            var table = TomlSerializer.Deserialize<TomlTable>(text)!;
            if (table.TryGetValue("dependencies", out var d) && d is TomlTable lists)
            foreach (var items in lists.Values.OfType<System.Collections.IEnumerable>())
            foreach (var dep in items.OfType<TomlTable>())
            {
                string Get(string key) => dep.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";
                if (Get("mandatory") == "False" || Get("type") is "optional" or "incompatible" or "discouraged") continue;
                if (Get("modId") != "") deps.Add(new(Get("modId"), Get("versionRange"), Get("side")));
            }
            // A Forge JAR may already provide a required library (e.g. Create embeds Flywheel and Ponder).
            var nested = ModHistoryScanner.ReadEntry(zip,"META-INF/jarjar/metadata.json");
            if (nested.Length > 0)
            {
                using var doc = JsonDocument.Parse(nested);
                foreach (var entry in doc.RootElement.Field("jars").Items())
                {
                    string file = entry.Text("path");
                    if (!file.StartsWith("META-INF/jarjar/",StringComparison.Ordinal) || zip.GetEntry(file)==null) continue;
                    var artifact = entry.Field("identifier").Text("artifact");
                    var id = Regex.Replace(artifact,@"(?i)-(?:neo)?forge-1\.\d+(?:\.\d+)?$","");
                    var version = entry.Field("version").Text("artifactVersion");
                    if (version != "") deps.RemoveAll(dep=>dep.Id.Equals(id,StringComparison.OrdinalIgnoreCase) && Fits(version,dep.Range));
                }
            }
        }
        return deps;
    }

    public static async Task<List<BuildMod>> AnalyzeAsync(BuildRecipe r, BuildPreferences options, ModHistory history,
        ModrinthService api, Action<string> log, CancellationToken token, bool online = true)
    {
        BuildFiles.Validate(r, options.Template);
        var paths = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var scan = new ScannedPack(r.Name);
        var fromServer = new HashSet<string>();
        var serverIds = new HashSet<string>();
        bool firstImport = r.Existing != "" && !options.Recipes.Any(p=>p.Id == r.Id &&
            p.Existing.Equals(r.Existing,StringComparison.OrdinalIgnoreCase));
        if (firstImport) r.ImportedCommonIds.Clear();
        foreach (var root in new[] { r.Source, r.Existing }.Where(p => p.Length > 0))
        {
            var dir = Path.Combine(root, "mods");
            foreach (string path in BuildFiles.Files(dir).Where(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)))
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetDirectoryName(path) != dir && !LegacyVersions.Contains(Path.GetFileName(Path.GetDirectoryName(path)))) continue;
                int index = scan.Count;
                ModHistoryScanner.ReadJar(path, scan, online && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CURSEFORGE_API_KEY")), r.Loader);
                var jar = scan.Jars[index];
                if (root == r.Existing)
                    foreach (var parsed in scan.Jars.Skip(index)) serverIds.Add(parsed.File.Id);
                if (!paths.TryAdd(jar.File.Hash, path)) continue;
                if (root == r.Existing) fromServer.Add(jar.File.Hash);
            }
        }
        if (scan.Count == 0) throw new InvalidDataException("mods 内に JAR がありません。");
        r.ImportedCommonIds.UnionWith(scan.Jars.Where(j=>!fromServer.Contains(j.File.Hash))
            .Select(j=>j.File.Id).Where(serverIds.Contains));
        log($"JAR {paths.Count} 件を照合中");
        if (online)
            foreach (var warning in await new ModMetadataService().EnrichAsync([scan], Environment.GetEnvironmentVariable("CURSEFORGE_API_KEY"), token)) log(warning);
        var rows = new List<BuildMod>();
        foreach (var group in scan.Jars.GroupBy(j => j.File.Hash))
        {
            token.ThrowIfCancellationRequested();
            var j = group.First();
            var f = j.File;
            var path = paths[group.Key];
            bool imported = fromServer.Contains(group.Key);
            if (imported && (r.ImportedCommonIds.Contains(f.Id) || rows.Any(row => row.Id == f.Id))) continue;
            string loader = j.Loaders.Contains(r.Loader.ToLowerInvariant()) ? r.Loader :
                j.Loaders.Length > 0 ? new[] {"NeoForge","Forge","Fabric","Quilt"}.FirstOrDefault(s => j.Loaders.Contains(s.ToLowerInvariant())) ?? j.Loader : j.Loader;
            if (j.Loader == r.Loader && j.Loaders.Length > 0 && r.Loader == "Forge" && r.Minecraft == "1.20.1" &&
                j.Loaders.Contains("neoforge")) loader = r.Loader;
            var row = new BuildMod { Path = path, Hash = f.Hash, Id = f.Id, Name = j.Info.Name, Version = f.Version,
                Project = j.Project, Release = j.Release, Loader = loader, Ids = group.Select(g => g.File.Id).Distinct().ToArray(),
                Played = history.Mods.ContainsKey(f.Id) ? "既出" : "初回", Side = f.Side.Label() };
            var folder = Path.GetFileName(Path.GetDirectoryName(path))!;
            string hint = LegacyVersions.Contains(folder) ? folder : GameHint(f.Jar, f.Version);
            if (ModExclusion.IsBlocked(f.Id) || ModExclusion.IsBlocked(f.Jar) || ModExclusion.IsBlocked(j.Project) || ModExclusion.ContainsBlockedMod(path))
                row.Route = Blocked;
            else
            {
                try { row.Needs.AddRange(Requirements(path, loader)); }
                catch (Exception ex) when (ex is InvalidDataException or TomlException or JsonException)
                { log(f.Jar + " のメタデータを要確認"); }
                row.Needs.AddRange(j.Dependencies);
                if (loader == "Forge" && row.Needs.Any(n=>n.Id=="neoforge") && row.Needs.All(n=>n.Id!="forge"))
                    row.Loader = loader = "NeoForge";
                var range = row.Needs.FirstOrDefault(n => n.Id == "minecraft")?.Range ?? "";
                row.Mc = j.Games.Contains(r.Minecraft) ? r.Minecraft :
                    j.Games.Length > 0 ? (j.Games.Contains(hint) ? hint : j.Games[^1]) :
                    loader == "Forge" && r.Loader == "NeoForge" && LegacyVersions.Contains(hint) ? hint :
                    range != "" && Fits(r.Minecraft, range) && !LegacyVersions.Contains(folder) ? r.Minecraft :
                    hint != "" ? hint : Regex.Match(range, @"1\.\d+(?:\.\d+)?").Value;
                row.Route = Route(r,row.Mc,loader,false);
                if (row.Route != Normal && row.Project != "" && online)
                {
                    var candidates = await api.GetVersionsAsync(row.Project, r.Minecraft, r.Loader, token);
                    if (candidates.Count > 0) row.Route = Native;
                }
                row.ClientAllowed = f.Side is not (ModSide.ServerOnly or ModSide.SinglePlayer or ModSide.Conflict);
                row.ServerAllowed = f.Side is not (ModSide.ClientOnly or ModSide.SinglePlayer or ModSide.Conflict);
                row.Client = !imported && row.ClientAllowed;
                row.Server = row.ServerAllowed && (imported || !firstImport || serverIds.Contains(row.Id) || f.Side == ModSide.ServerOnly);
                if (options.SideOverrides.TryGetValue(row.Key(r), out var selected))
                {
                    row.Client = selected.Contains('C') && row.ClientAllowed;
                    row.Server = selected.Contains('S') && row.ServerAllowed;
                }
            }
            if (row.Route is Blocked or Unsupported)
                row.Client = row.Server = row.ClientAllowed = row.ServerAllowed = false;
            rows.Add(row);
        }
        foreach (var dup in rows.GroupBy(m => m.Id).Where(g => g.Count() > 1))
        {
            var keep = dup.OrderByDescending(m => m.Route == Normal).ThenByDescending(m => m.Version).First();
            foreach (var m in dup.Where(x => x != keep)) { m.Client = m.Server = false; m.Side = "重複・保留"; }
        }
        return rows;
    }
}
