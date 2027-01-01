using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace IKsCraftSyncLauncher.Services;

public static class ModExclusion
{
    public const string Message = "Distant Horizons は導入対象外です。";
    private static readonly ConcurrentDictionary<string, (long Size, long Ticks, bool Blocked)> Checks =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool IsBlocked(string name)
    {
        string key = new(name.Where(char.IsAsciiLetterOrDigit).ToArray());
        return key.Contains("distanthorizons", StringComparison.OrdinalIgnoreCase) ||
               key.Equals("uCdwusMi", StringComparison.OrdinalIgnoreCase) || key == "508933";
    }

    public static bool IsModJar(string relative) =>
        relative.Replace('\\', '/').StartsWith("mods/", StringComparison.OrdinalIgnoreCase) &&
        relative.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);

    public static bool BlockedName(string relative) => IsModJar(relative) && IsBlocked(Path.GetFileNameWithoutExtension(relative));

    // Published manifests are read on every request. Reuse descriptor checks for unchanged files.
    public static bool Excluded(string relative, string path)
    {
        if (!IsModJar(relative)) return false;
        if (BlockedName(relative)) return true;
        var file = new FileInfo(path);
        if (!file.Exists) return false;
        var ticks = file.LastWriteTimeUtc.Ticks;
        if (Checks.TryGetValue(file.FullName, out var check) && check.Size == file.Length && check.Ticks == ticks)
            return check.Blocked;
        bool blocked = ContainsBlockedMod(path);
        if (Checks.Count >= 50000) Checks.Clear();
        Checks[file.FullName] = (file.Length, ticks, blocked);
        return blocked;
    }

    public static bool ContainsBlockedMod(string path)
    {
        ZipArchive zip;
        try { zip = ZipFile.OpenRead(path); }
        catch (InvalidDataException) { return false; } // Not a loadable JAR.
        using (zip)
        {
            foreach (var file in new[] { "fabric.mod.json", "quilt.mod.json", "META-INF/mods.toml", "META-INF/neoforge.mods.toml", "mcmod.info" })
            {
                var metadata = ModHistoryScanner.ReadEntry(zip, file);
                if (!metadata.Contains("distant", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    // Ignore references in optional dependencies and compatibility declarations.
                    if (file.EndsWith(".toml", StringComparison.Ordinal))
                    {
                        var table = TomlSerializer.Deserialize<TomlTable>(metadata);
                        if (table != null && table.TryGetValue("mods", out var mods) && mods is System.Collections.IEnumerable list)
                            foreach (var mod in list.OfType<TomlTable>())
                                if (mod.Any(pair => pair.Key is "modId" or "displayName" && IsBlocked(pair.Value?.ToString() ?? "")))
                                    return true;
                        continue;
                    }
                    using var doc = JsonDocument.Parse(metadata, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                    var root = doc.RootElement;
                    static bool Blocked(JsonElement mod) =>
                        IsBlocked(mod.Text("id")) || IsBlocked(mod.Text("modid")) || IsBlocked(mod.Text("name"));
                    if (Blocked(root) || Blocked(root.Field("quilt_loader")) || root.Items().Any(Blocked) ||
                        root.Field("modList").Items().Any(Blocked)) return true;
                }
                catch (Exception ex) when (ex is TomlException or JsonException)
                {
                    if (Regex.IsMatch(metadata, """(?i)(?:^|[\s{,])["']?(?:modid|id|displayname|name)["']?\s*[:=]\s*["']distant[\s_-]*horizons["']"""))
                        return true;
                }
            }
            return false;
        }
    }
}
