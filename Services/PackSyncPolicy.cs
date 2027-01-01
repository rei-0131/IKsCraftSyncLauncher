using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services
{
    public static class PackSyncPolicy
    {
        public static readonly string[] Folders = ["mods", "tacz", "resourcepacks", "config", "defaultconfigs",
            "kubejs", "scripts", "shaderpacks", "patchouli_books", "global_packs", "moonlight-global-datapacks"];
        public static readonly IReadOnlyList<string> DefaultInitialSyncOnlyPatterns = new[]
        {
            "options.txt",
            "optionsof.txt",
            "optionsshaders.txt",
            "config/sodium-options.json",
            "config/embeddium-options.json",
            "config/rubidium-options.json",
            "config/iris.properties",
            "config/oculus.properties",
            "config/*keybind*",
            "config/controlling-client.toml"
        };

        public static readonly IReadOnlyList<string> RootInitialSettingFiles = new[]
        {
            "options.txt",
            "optionsof.txt",
            "optionsshaders.txt"
        };

        public static List<string> NormalizeInitialSyncOnlyPatterns(IEnumerable<string>? patterns)
        {
            return (patterns ?? Array.Empty<string>())
                .Select(pattern => NormalizePath(pattern).Trim().TrimStart('/'))
                .Where(pattern =>
                    pattern.Length is > 0 and <= 512 &&
                    !pattern.Contains("..", StringComparison.Ordinal) &&
                    !IsOverlyBroadPattern(pattern) &&
                    (pattern.StartsWith("config/", StringComparison.OrdinalIgnoreCase) ||
                     RootInitialSettingFiles.Contains(pattern, StringComparer.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static bool IsInitialSyncOnly(string relativePath, ModpackManifest manifest)
        {
            string normalized = NormalizePath(relativePath).TrimStart('/');
            IEnumerable<string> configuredPatterns =
                manifest.InitialSyncOnlyPatterns is { Count: > 0 }
                    ? manifest.InitialSyncOnlyPatterns
                    : DefaultInitialSyncOnlyPatterns;
            return NormalizeInitialSyncOnlyPatterns(configuredPatterns)
                .Any(pattern => GlobMatches(normalized, pattern));
        }

        public static bool IsManagedPath(string relativePath, ModpackManifest manifest)
        {
            string normalized = NormalizePath(relativePath).TrimStart('/');
            return IsAlwaysManagedPath(normalized) ||
                   normalized.StartsWith("config/", StringComparison.OrdinalIgnoreCase) ||
                   RootInitialSettingFiles.Contains(normalized, StringComparer.OrdinalIgnoreCase);
        }

        public static bool IsAlwaysManagedPath(string relativePath)
        {
            string normalized = NormalizePath(relativePath).TrimStart('/');
            return normalized.Equals("servers.dat", StringComparison.OrdinalIgnoreCase) ||
                   Folders.Any(dir => dir != "config" && normalized.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase));
        }

        public static IEnumerable<FileEntry> GetManagedFiles(ModpackManifest manifest) =>
            manifest.Files.Where(file => IsManagedPath(file.Path, manifest) && !ModExclusion.BlockedName(file.Path));

        public static IEnumerable<FileEntry> GetFilesForSync(
            ModpackManifest manifest,
            bool isInitialInstall)
        {
            return GetManagedFiles(manifest).Where(file =>
                isInitialInstall || !IsInitialSyncOnly(file.Path, manifest));
        }

        public static bool GlobMatches(string path, string pattern)
        {
            string normalizedPath = NormalizePath(path).TrimStart('/');
            string normalizedPattern = NormalizePath(pattern).TrimStart('/');
            string escaped = Regex.Escape(normalizedPattern)
                .Replace(@"\*\*", "\u0001", StringComparison.Ordinal)
                .Replace(@"\*", @"[^/]*", StringComparison.Ordinal)
                .Replace(@"\?", @"[^/]", StringComparison.Ordinal)
                .Replace("\u0001", @".*", StringComparison.Ordinal);
            return Regex.IsMatch(
                normalizedPath,
                $"^{escaped}$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100));
        }

        private static bool IsOverlyBroadPattern(string pattern)
        {
            string normalized = NormalizePath(pattern).Trim().TrimEnd('/');
            return normalized.Equals("config/*", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Equals("config/**", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Equals("config/**/*", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizePath(string path) => path.Replace('\\', '/');
    }
}
