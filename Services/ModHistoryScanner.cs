using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;
using Tomlyn;
using Tomlyn.Model;

namespace IKsCraftSyncLauncher.Services;

internal static class MetadataJson
{
    public static JsonElement Field(this JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;
    public static string Text(this JsonElement obj, string key) => obj.Field(key).ToString().Trim();
    public static IEnumerable<JsonElement> Items(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
}

public static class ModHistoryScanner
{
    public static ScannedPack Scan(string folder, SharedPack? registered = null, bool fingerprint = false,
        CancellationToken token = default, IProgress<string>? progress = null)
    {
        var pack = new ScannedPack(new DirectoryInfo(folder).Name);
        string mods = Path.Combine(folder, "mods");
        if (!Directory.Exists(mods)) throw new DirectoryNotFoundException($"{pack.Name} に mods フォルダがありません。");
        var paths = Directory.GetFiles(mods, "*.jar", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateDirectories(mods).Where(d => Regex.IsMatch(Path.GetFileName(d), @"^b?1\.\d+(\.\d+)?$") &&
                !File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint)).SelectMany(d => Directory.GetFiles(d, "*.jar"))).ToArray();
        if (paths.Length == 0) throw new InvalidDataException($"{pack.Name}/mods にJARがありません。");
        int count = 0;
        foreach (string path in paths.Order(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"{pack.Name}  ·  {++count} / {paths.Length}  ·  {Path.GetFileName(path)}");
            int start = pack.Count;
            ReadJar(path, pack, fingerprint, registered?.LoaderType ?? "");
            if (Path.GetDirectoryName(path) != mods)
                foreach (var jar in pack.Jars.Skip(start))
                    jar.File = jar.File with { Compatibility = "Legacy Connector / Forge " + Path.GetFileName(Path.GetDirectoryName(path)) };
        }
        ReadEnvironment(folder, pack, registered);
        return pack;
    }

    private static void ReadEnvironment(string folder, ScannedPack pack, SharedPack? registered)
    {
        string loader = "";
        if (registered != null)
        {
            pack.Minecraft = registered.MinecraftVersion;
            loader = registered.LoaderType + "-" + registered.LoaderVersion;
        }
        foreach (var name in new[] { "manifest_host.json", "manifest.json", "minecraftinstance.json", "modrinth.index.json" })
        {
            string path = Path.Combine(folder, name);
            if (!File.Exists(path) || name != "minecraftinstance.json" && pack.Minecraft != "" && loader != "") continue;
            try
            {
                using var input = File.OpenRead(path);
                if (input.Length > 32 * 1024 * 1024) continue;
                using var doc = JsonDocument.Parse(input);
                var root = doc.RootElement;
                if (name == "minecraftinstance.json") ReadInstalledAddons(root, pack);
                var mc = root.Field("minecraft");
                var deps = root.Field("dependencies");
                if (pack.Minecraft == "") pack.Minecraft = new[] { root.Text("MinecraftVersion"), mc.Text("version"),
                    root.Text("gameVersion"), deps.Text("minecraft") }.FirstOrDefault(x => x.Length > 0) ?? "";
                if (loader == "") loader = new[] { root.Text("Loader"), mc.Field("modLoaders").Items().FirstOrDefault().Text("id"),
                    root.Field("baseModLoader").Text("name") }.FirstOrDefault(x => x.Length > 0) ?? "";
                foreach (string key in new[] { "forge", "neoforge", "fabric-loader", "quilt-loader" })
                    if (loader == "" && deps.Text(key) is { Length: > 0 } version) loader = key + "-" + version;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                pack.Warnings.Add($"{name} を読み取れませんでした。");
            }
        }
        var split = loader.Replace("-loader-", "-", StringComparison.OrdinalIgnoreCase).Split('-', 2);
        pack.Loader = split[0].ToLowerInvariant() switch
        {
            "fabric" => "Fabric", "forge" => "Forge", "neoforge" => "NeoForge", "quilt" => "Quilt",
            _ => pack.Jars.Where(j => j.Loader != "").GroupBy(j => j.Loader)
                .OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? ""
        };
        pack.LoaderVersion = split.ElementAtOrDefault(1) ?? "";
        if (pack.Minecraft == "")
        {
            var hints = pack.Jars.Select(j => Regex.Match(j.File.Jar,
                @"(?i)(?:^|[-_+])mc(\d+\.\d+(?:\.\d+)?)(?=[-+_]|\.jar$)").Groups[1].Value)
                .Where(v => v.Length > 0).Distinct().ToList();
            if (hints.Count == 1)
            {
                pack.Minecraft = hints[0];
                pack.Warnings.Add("Minecraftの版はJAR名から推定しました。");
            }
        }
    }

    private static void ReadInstalledAddons(JsonElement root, ScannedPack pack)
    {
        var files = pack.Jars.ToLookup(j => j.File.Jar, StringComparer.OrdinalIgnoreCase);
        foreach (var addon in root.Field("installedAddons").Items())
        {
            var installed = addon.Field("installedFile");
            foreach (var jar in files[installed.Text("fileName")])
            {
                if (installed.Field("fileFingerprint").ValueKind == JsonValueKind.Number &&
                    installed.Field("fileFingerprint").TryGetUInt32(out uint value) &&
                    jar.Fingerprint is uint actual && value != actual) continue;
                var link = addon.Text("webSiteURL");
                if (link == "") link = addon.Text("websiteUrl");
                if (ModHistoryStore.ValidLink(link, "www.curseforge.com", "curseforge.com"))
                    jar.Info.CurseForge = link;
                if (jar.Info.Authors == "") jar.Info.Authors = string.Join(", ",
                    addon.Field("authors").Items().Select(a => a.Text("name")).Where(n => n != ""));
                if (jar.Info.Description == "") jar.Info.Description = addon.Text("summary");
                string icon = addon.Text("thumbnailUrl");
                if (ModHistoryStore.ValidIcon(icon)) jar.Info.Icon = icon;
                ModCategories.Classify(jar.Info, jar.File.Id, addon.Field("categories").Items().Select(c => c.Text("slug")));
            }
        }
    }

    public static ModSide DeclaredSide(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var side = ModSide.Unknown;
        foreach (string name in new[] { "fabric.mod.json", "quilt.mod.json" })
        {
            string text = ReadEntry(zip, name);
            if (text.Length == 0) continue;
            using var json = JsonDocument.Parse(text, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = json.RootElement;
            string env = (name == "fabric.mod.json" ? root : root.Field("minecraft")).Text("environment");
            side = ModSidePolicy.Combine(side, ModSidePolicy.FromMetadata(env));
        }
        foreach (string name in new[] { "META-INF/neoforge.mods.toml", "META-INF/mods.toml" })
        {
            string text = ReadEntry(zip, name);
            if (text.Length == 0) continue;
            var table = TomlSerializer.Deserialize<TomlTable>(text)!;
            if (table.TryGetValue("clientSideOnly", out var clientOnly) && clientOnly is true)
                side = ModSidePolicy.Combine(side, ModSide.ClientOnly);
        }
        return side;
    }

    internal static string ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        if (entry == null) return "";
        if (entry.Length > 1024 * 1024) throw new InvalidDataException("メタデータが大きすぎます。");
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    internal static void ReadJar(string path, ScannedPack pack, bool fingerprint, string preferredLoader = "")
    {
        using var stream = File.OpenRead(path);
        string hash = Convert.ToHexStringLower(SHA512.HashData(stream));
        uint? fp = fingerprint ? CurseFingerprint.Compute(stream) : null;
        stream.Position = 0;
        string jar = Path.GetFileName(path);
        int before = pack.Count;
        ModSide side = ModSide.Unknown;
        void Add(string id, string name, string version, string authors, string description, string loader, params string[] links)
        {
            string stem = ModJarIdentity.GetStem(jar);
            if (stem.Length == 0) stem = Path.GetFileNameWithoutExtension(jar);
            if (id == "" || id.Contains('$'))
            {
                id = "jar:" + Regex.Replace(stem, @"(?i)-(fabric|forge|neoforge|quilt)$", "");
                pack.Warnings.Add($"{jar} はファイル名で識別しました。");
            }
            id = id.ToLowerInvariant();
            if (version == "" || version.Contains('$') || version.StartsWith('@'))
            {
                var parts = Regex.Matches(Path.GetFileNameWithoutExtension(jar), @"(?i)(?:^|[-_+])v?(\d+\.\d+[\w.]*)");
                version = parts.Count > 0 ? parts[^1].Groups[1].Value : "不明";
            }
            var info = new PlayedMod
            {
                Name = name.Length > 0 && !name.Contains('$') ? name : stem,
                Authors = authors, Description = description,
                CurseForge = links.FirstOrDefault(x => ModHistoryStore.ValidLink(x, "www.curseforge.com", "curseforge.com")) ?? "",
                Modrinth = links.FirstOrDefault(x => ModHistoryStore.ValidLink(x, "modrinth.com", "www.modrinth.com")) ?? ""
            };
            if (CurseForgePresets.ByHash(hash) is { } preset)
            {
                side = ModSidePolicy.Combine(side, preset.Side);
                info.CurseForge = "https://www.curseforge.com/minecraft/mc-mods/" + preset.ProjectId[3..];
            }
            ModCategories.Classify(info, id, []);
            pack.Jars.Add(new(new(id, version, jar, hash) { Side = side }, info, loader, fp));
        }
        try
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            bool forge = preferredLoader == "Forge" && zip.GetEntry("META-INF/mods.toml") != null;
            bool neo = preferredLoader == "NeoForge" && zip.GetEntry("META-INF/neoforge.mods.toml") != null;
            foreach (var (file, loader) in new[] { ("fabric.mod.json", "Fabric"), ("quilt.mod.json", "Quilt"), ("mcmod.info", "Forge") })
            {
                if (forge || neo) break;
                string json = ReadEntry(zip, file);
                if (json == "") continue;
                using var doc = JsonDocument.Parse(json, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var root = doc.RootElement;
                if (loader == "Forge")
                {
                    foreach (var m in (root.ValueKind == JsonValueKind.Array ? root : root.Field("modList")).Items())
                        Add(m.Text("modid"), m.Text("name"), m.Text("version"), string.Join(", ", m.Field("authorList").Items()),
                            m.Text("description"), loader, m.Text("url"));
                }
                else
                {
                    var mod = loader == "Quilt" ? root.Field("quilt_loader") : root;
                    var meta = loader == "Quilt" ? mod.Field("metadata") : mod;
                    side = ModSidePolicy.FromMetadata(loader == "Quilt"
                        ? root.Field("minecraft").Text("environment") : mod.Text("environment"));
                    string authors = string.Join(", ", meta.Field("authors").Items().Select(a =>
                        a.ValueKind == JsonValueKind.String ? a.ToString() : a.Text("name")));
                    if (meta.Field("contributors") is { ValueKind: JsonValueKind.Object } contributors && authors == "")
                        authors = string.Join(", ", contributors.EnumerateObject().Select(p => p.Name));
                    var contact = meta.Field("contact");
                    Add(mod.Text("id"), meta.Text("name"), mod.Text("version"), authors, meta.Text("description"), loader,
                        contact.Text("homepage"), contact.Text("modrinth"), contact.Text("curseforge"));
                }
                if (pack.Count > before) return;
            }

            foreach (var (file, loader) in new[] { ("META-INF/neoforge.mods.toml", "NeoForge"), ("META-INF/mods.toml", "Forge") })
            {
                if (forge && loader != "Forge") continue;
                string text = ReadEntry(zip, file);
                if (text == "") continue;
                var table = TomlSerializer.Deserialize<TomlTable>(text)!;
                if (table.TryGetValue("clientSideOnly", out var clientOnly) && clientOnly is true) side = ModSide.ClientOnly;
                if (!table.TryGetValue("mods", out var mods) || mods is not System.Collections.IEnumerable list) continue;
                string manifest = ReadEntry(zip, "META-INF/MANIFEST.MF");
                string impl = Regex.Match(manifest, @"(?im)^Implementation-Version:[ \t]*([^\r\n]+)").Groups[1].Value.Trim();
                foreach (TomlTable m in list.OfType<TomlTable>())
                {
                    string Get(string k) => m.TryGetValue(k, out var v) ? v?.ToString()?.Trim() ?? "" : "";
                    string version = Get("version");
                    if (version.Contains('$') || version == "") version = impl;
                    Add(Get("modId"), Get("displayName"), version, Get("authors"), Get("description"), loader, Get("displayURL"));
                }
                if (pack.Count > before) return;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or TomlException or NotSupportedException)
        {
            pack.Warnings.Add($"{jar} のメタデータを解析できませんでした。");
        }
        if (pack.Count == before) Add("", "", "", "", "", "");
    }
}
