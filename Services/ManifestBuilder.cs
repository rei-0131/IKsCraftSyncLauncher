using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services
{
    public class ManifestBuilder
    {
        public IProgress<SyncProgressInfo>? Progress { get; init; }
        private const string CacheFileName = ".craftsync_hash_cache.json";
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> CacheLocks = new(StringComparer.OrdinalIgnoreCase);

        // ★追加: calculateHash を false にするとサイズのみの超高速チェックになる
        public async Task<ModpackManifest> BuildManifestAsync(
            string rootFolderPath,
            bool calculateHash = true,
            IEnumerable<string>? initialSyncOnlyPatterns = null)
        {
            string fullRootPath = Path.GetFullPath(rootFolderPath);
            var normalizedPatterns = PackSyncPolicy.NormalizeInitialSyncOnlyPatterns(
                initialSyncOnlyPatterns ?? PackSyncPolicy.DefaultInitialSyncOnlyPatterns);
            if (!calculateHash) return await BuildManifestCoreAsync(fullRootPath, null, normalizedPatterns);

            var cacheLock = CacheLocks.GetOrAdd(fullRootPath, _ => new SemaphoreSlim(1, 1));
            await cacheLock.WaitAsync();
            try
            {
                string cachePath = Path.Combine(fullRootPath, CacheFileName);
                var state = await LoadCacheAsync(cachePath);
                var manifest = await BuildManifestCoreAsync(fullRootPath, state, normalizedPatterns);

                var stalePaths = state.Entries.Keys.Where(path => !state.UsedPaths.Contains(path)).ToList();
                foreach (string stalePath in stalePaths)
                {
                    state.Entries.Remove(stalePath);
                    state.Changed = true;
                }

                if (state.Changed)
                {
                    Progress?.Report(SyncProgressInfo.Stage("ハッシュのキャッシュを保存中"));
                    await SaveCacheAsync(cachePath, state.Entries);
                }
                return manifest;
            }
            finally
            {
                cacheLock.Release();
            }
        }

        private async Task<ModpackManifest> BuildManifestCoreAsync(
            string rootFolderPath,
            HashCacheState? cache,
            List<string> initialSyncOnlyPatterns)
        {
            var manifest = new ModpackManifest
            {
                InitialSyncOnlyPatterns = initialSyncOnlyPatterns
            };
            Progress?.Report(SyncProgressInfo.Stage("パック内のファイルを検索中"));
            var paths = new List<string>();
            var folders = File.Exists(Path.Combine(rootFolderPath,".craftsync-generated"))
                ? PackSyncPolicy.Folders : PackSyncPolicy.Folders.Take(4);
            foreach (string folder in folders)
            {
                string target = Path.Combine(rootFolderPath, folder);
                if (!Directory.Exists(target)) continue;
                paths.AddRange(BuildFiles.Files(target)
                    .Where(path => !path.EndsWith("pack_config.json") && !path.EndsWith("manifest_host.json")));
            }
            foreach (string name in PackSyncPolicy.RootInitialSettingFiles.Prepend("servers.dat"))
            {
                string path = Path.Combine(rootFolderPath, name);
                if (File.Exists(path)) paths.Add(path);
            }

            string phase = cache == null ? "パック構成を確認中" : "パックのハッシュを確認中";
            Progress?.Report(SyncProgressInfo.Files(phase, 0, paths.Count));
            int processed = 0;
            foreach (string path in paths)
            {
                if(PackSyncPolicy.PrivateFile(Path.GetRelativePath(rootFolderPath,path))) { processed++; continue; }
                var entry = await CreateFileEntryAsync(path, rootFolderPath, cache);
                if (!ModExclusion.Excluded(entry.Path, path)) manifest.Files.Add(entry);
                Progress?.Report(SyncProgressInfo.Files(phase, ++processed, paths.Count, entry.Path));
            }
            return manifest;
        }

        private async Task<FileEntry> CreateFileEntryAsync(string filePath, string rootDir, HashCacheState? cache)
        {
            var info = new FileInfo(filePath);
            info.Refresh();
            string relativePath = Path.GetRelativePath(rootDir, filePath).Replace("\\", "/");
            if (cache == null) return new FileEntry { Path = relativePath, Hash = string.Empty, Size = info.Length };

            cache.UsedPaths.Add(relativePath);
            if (cache.Entries.TryGetValue(relativePath, out var cached) &&
                cached.Size == info.Length &&
                cached.LastWriteTimeUtcTicks == info.LastWriteTimeUtc.Ticks &&
                !string.IsNullOrWhiteSpace(cached.Hash))
            {
                return new FileEntry { Path = relativePath, Hash = cached.Hash, Size = info.Length };
            }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                info.Refresh();
                long sizeBeforeHash = info.Length;
                long writeTimeBeforeHash = info.LastWriteTimeUtc.Ticks;
                string hash = await CalculateHashAsync(filePath);
                info.Refresh();
                if (info.Length != sizeBeforeHash || info.LastWriteTimeUtc.Ticks != writeTimeBeforeHash) continue;

                cache.Entries[relativePath] = new HashCacheEntry
                {
                    Size = sizeBeforeHash,
                    LastWriteTimeUtcTicks = writeTimeBeforeHash,
                    Hash = hash
                };
                cache.Changed = true;
                return new FileEntry { Path = relativePath, Hash = hash, Size = sizeBeforeHash };
            }

            throw new IOException($"ハッシュ計算中にファイルが変更されました: {relativePath}");
        }

        private static async Task<HashCacheState> LoadCacheAsync(string cachePath)
        {
            try
            {
                if (!File.Exists(cachePath)) return new HashCacheState();
                string json = await File.ReadAllTextAsync(cachePath);
                var entries = JsonSerializer.Deserialize<Dictionary<string, HashCacheEntry>>(json) ?? new Dictionary<string, HashCacheEntry>();
                return new HashCacheState { Entries = new Dictionary<string, HashCacheEntry>(entries, StringComparer.OrdinalIgnoreCase) };
            }
            catch
            {
                return new HashCacheState { Changed = true };
            }
        }

        private static async Task SaveCacheAsync(string cachePath, Dictionary<string, HashCacheEntry> entries)
        {
            string tempPath = cachePath + ".tmp";
            try
            {
                string json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = false });
                await File.WriteAllTextAsync(tempPath, json);
                File.Move(tempPath, cachePath, true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        public async Task<string> CalculateHashAsync(string filePath)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            return BitConverter.ToString(await sha256.ComputeHashAsync(stream)).Replace("-", "").ToLowerInvariant();
        }

        private class HashCacheState
        {
            public Dictionary<string, HashCacheEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> UsedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
            public bool Changed { get; set; }
        }

        private class HashCacheEntry
        {
            public long Size { get; set; }
            public long LastWriteTimeUtcTicks { get; set; }
            public string Hash { get; set; } = string.Empty;
        }
    }
}
