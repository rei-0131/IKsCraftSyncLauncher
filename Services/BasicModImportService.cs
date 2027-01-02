using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace IKsCraftSyncLauncher.Services
{
    public enum BasicModImportStatus
    {
        Added,
        Replaced,
        AlreadyInstalled,
        Skipped,
        NotFound,
        Failed
    }

    /// <summary>1つの軽量化Mod導入の結果。ホスト画面・履歴・スモークテストで同じ表記を使う。</summary>
    public sealed class BasicModImportResult
    {
        public ModTarget Target { get; set; }
        public ModSide Side { get; set; }
        public bool Changed => Status is BasicModImportStatus.Added or BasicModImportStatus.Replaced;
        public string ModName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public long FileSize { get; set; }
        public BasicModImportStatus Status { get; set; } = BasicModImportStatus.NotFound;
        public string Message { get; set; } = string.Empty;
        public List<string> ReplacedFiles { get; } = new List<string>();
    }

    /// <summary>
    /// ホスト側で、登録した軽量化Modをパックの mods フォルダへ導入する。
    /// パックの Minecraft 版本・ローダーに合う最適版本を Modrinth から選び、
    /// 同一 Mod の別版本が既にあれば退避してから入れ替える。
    /// </summary>
    public sealed class BasicModImportService
    {
        private const string ArchiveRelativePath = ".craftsync/replaced-mods";
        private const string TempFilePattern = "~craftsync-import-*";
        private readonly ModrinthService _modrinth;
        public Dictionary<string,string> Supplied { get; init; } = new();
        public bool Sinytra { get; init; }
        public bool PreserveExisting { get; init; }
        public HashSet<string> ExcludedProjects { get; init; } = [];
        public Dictionary<string,string> RequestedVersions { get; init; } = new();
        private readonly Dictionary<string, HashSet<string>> _ranges = new();
        internal CurseForgeDependencies? CurseForge { get; init; } = CurseForgeDependencies.Configured();
        internal HashSet<string> DependencyIds { get; } = [];

        // Palladium G1RE5I57 calls BoolEntry.withWarning(HighlightWarning). The newer
        // 1.3.5S builds expose withWarning(TooltipSuffix), which fails at client bootstrap.
        internal static string CompatibleRelease(string parentRelease, string dependency, string requested) =>
            (parentRelease,dependency,requested) switch
            {
                ("G1RE5I57","CYQ7VYrM","") => "C8Nh7OYF",
                _ => requested
            };

        public void RequireRange(string reference, string range, string minecraft)
        {
            // Only constrain machine-readable Forge ranges, not arbitrary release labels.
            range = range.Replace(".+,", ",");
            string numeric = range.Replace(minecraft + "-", "").Replace(minecraft + ":", "");
            if (!System.Text.RegularExpressions.Regex.IsMatch(numeric, @"^[\[(]\s*[\d.]*\s*(?:,\s*[\d.]*\s*)?[\])]$")) return;
            if (!_ranges.TryGetValue(reference, out var ranges)) _ranges[reference] = ranges = [];
            ranges.Add(range);
        }

        public BasicModImportService() : this(new ModrinthService()) { }

        public BasicModImportService(ModrinthService modrinth)
        {
            _modrinth = modrinth ?? throw new ArgumentNullException(nameof(modrinth));
        }

        public async Task<List<BasicModImportResult>> ImportAsync(
            string packFolder,
            string minecraftVersion,
            string loaderType,
            IEnumerable<string> modNames,
            IProgress<Models.SyncProgressInfo>? progress = null,
            CancellationToken cancellationToken = default,
            ModTarget target = ModTarget.Client, string loaderVersion = "")
        {
            string packRoot = Path.GetFullPath(packFolder);
            string modsFolder = Path.Combine(packRoot, "mods");
            Directory.CreateDirectory(modsFolder);
            RemoveStaleTempFiles(modsFolder);

            var results = new List<BasicModImportResult>();
            var installed = new Dictionary<string, string>(Supplied);
            var names = modNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList();
            for (int i = 0; i < names.Count; i++)
            {
                string modName = names[i];
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(Models.SyncProgressInfo.Files($"{target.Label()}用MODを検索中", i, names.Count, modName));
                    results.Add(await ImportOneAsync(packRoot, modsFolder, minecraftVersion, loaderType, modName, progress,
                        cancellationToken, target, results, installed, new HashSet<string>(), RequestedVersions.GetValueOrDefault(modName, ""), loaderVersion));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    results.Add(new() { ModName = modName, Target = target, Status = BasicModImportStatus.Skipped,
                        Message = "残りの導入を中止しました。配置済みのMODは維持します。" });
                    break;
                }
                progress?.Report(Models.SyncProgressInfo.Files($"{target.Label()}用MODを処理済み", i + 1, names.Count, modName));
            }
            return results;
        }

        /// <summary>
        /// mods フォルダから同一 Mod の旧 jar を見つけて退避フォルダへ移動する。
        /// 退避先は <c>.craftsync\replaced-mods\{時刻}</c> で、配信対象(mods/tacz/resourcepacks/config)外なのでクライアントへは届かない。
        /// </summary>
        public static List<string> ArchiveStaleModFiles(
            string packFolder,
            string modsFolder,
            string modName,
            string keepFileName,
            DateTime timestamp) => ArchiveAndInstall(packFolder, modsFolder, modName, keepFileName, timestamp, null, []);

        private static List<string> ArchiveAndInstall(string packFolder, string modsFolder, string modName,
            string keepFileName, DateTime timestamp, string? tempPath, IEnumerable<string> knownNames)
        {
            var moved = new List<string>();
            if (!Directory.Exists(modsFolder)) return moved;

            string stamp = timestamp.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string archiveRoot = Path.GetFullPath(Path.Combine(packFolder, ArchiveRelativePath, stamp));

            var backups = new Stack<(string Original, string Backup)>();
            try
            {
                foreach (string file in Directory.GetFiles(modsFolder, "*.jar", SearchOption.TopDirectoryOnly))
                {
                    string fileName = Path.GetFileName(file);
                    if (fileName.Equals(keepFileName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!knownNames.Contains(fileName, StringComparer.OrdinalIgnoreCase) &&
                        !ModJarIdentity.BelongsToMod(fileName, modName) &&
                        !ModJarIdentity.BelongsToMod(fileName, modName.Replace("-", ""))) continue;
                    Directory.CreateDirectory(archiveRoot);
                    string destination = Path.Combine(archiveRoot, fileName);
                    for (int suffix = 2; File.Exists(destination); suffix++)
                        destination = Path.Combine(archiveRoot, $"{Path.GetFileNameWithoutExtension(fileName)}.{suffix}.jar");
                    File.Move(file, destination);
                    backups.Push((file, destination));
                    moved.Add(fileName);
                }
                if (tempPath != null) { PackAudit.Inspect(tempPath); File.Move(tempPath, Path.Combine(modsFolder, keepFileName)); }
            }
            catch
            {
                foreach (var (original, backup) in backups) File.Move(backup, original);
                throw;
            }
            return moved;
        }

        private async Task<BasicModImportResult> ImportOneAsync(
            string packRoot,
            string modsFolder,
            string minecraftVersion,
            string loaderType,
            string modName,
            IProgress<Models.SyncProgressInfo>? progress,
            CancellationToken cancellationToken, ModTarget target, List<BasicModImportResult> results,
            Dictionary<string, string> installed, HashSet<string> path, string requiredVersion, string loaderVersion)
        {
            var result = new BasicModImportResult { ModName = modName, Target = target };
            BasicModImportResult Skip(string reason)
            {
                result.Status = BasicModImportStatus.Skipped;
                result.Message = reason;
                return result;
            }
            string tempPath = Path.Combine(modsFolder, $"~craftsync-import-{Guid.NewGuid():N}.tmp");

            try
            {
                if (ModExclusion.IsBlocked(modName)) return Skip(ModExclusion.Message);
                if (ExcludedProjects.Contains(modName)) return Skip("構築画面で対象外に指定されています。");
                bool canLookup = PreserveExisting && path.Count == 0 && requiredVersion == "" && DependencyIds.Contains(modName);
                Task<BasicModImportResult> LookupAsync() => CurseForge!.ImportAsync(_modrinth,modName,minecraftVersion,
                    loaderType,loaderVersion,_ranges.GetValueOrDefault(modName) ?? [],tempPath,target,progress,cancellationToken);
                var pinned = path.Count == 0 || modName == "cf:cupboard"
                    ? CurseForgePresets.Find(modName, minecraftVersion, loaderType) : null;
                var project = pinned ?? TrustedModSources.Project(modName) ?? (path.Count == 0 ? await _modrinth.FindProjectAsync(modName, cancellationToken)
                    : await _modrinth.GetProjectAsync(modName, cancellationToken));
                if (project == null)
                {
                    if (canLookup && CurseForge != null) return await LookupAsync();
                    result.Status = BasicModImportStatus.NotFound;
                    result.Message = canLookup ? "Modrinthと登録済み配布元に該当なし。追加検索にはホストの「CurseForge API 設定」でキーを登録してください。"
                        : "Modrinthで見つかりませんでした。登録したMod名を確認してください。";
                    return result;
                }

                result.Title = string.IsNullOrWhiteSpace(project.Title) ? project.Slug : project.Title;
                if (project.Slug == "mpalladium" && target == ModTarget.Server &&
                    minecraftVersion == "1.20.1" && loaderType.Equals("Forge",StringComparison.OrdinalIgnoreCase))
                    return Skip("Forge 1.20.1 の専用サーバーでは Palladium がクライアント専用の ToadConfig を読み込むため自動導入しません。");
                if (ExcludedProjects.Contains(project.ProjectId)) return Skip("構築画面で対象外に指定されています。");
                if (ModExclusion.IsBlocked(project.ProjectId) || ModExclusion.IsBlocked(project.Slug) ||
                    ModExclusion.IsBlocked(result.Title)) return Skip(ModExclusion.Message);
                if (ModSidePolicy.Conflict(project.Slug, Directory.EnumerateFiles(modsFolder, "*.jar")) is string conflict)
                    return Skip($"既存の {conflict} と競合するため導入しません。");
                if (path.Count >= 12 || !path.Add(project.ProjectId)) return Skip("前提MODが循環しているか、階層が深すぎます。");
                if (installed.TryGetValue(project.ProjectId, out string? existing))
                {
                    if (requiredVersion != "" && existing != requiredVersion) return Skip("前提MODの要求バージョンが競合しています。");
                    result.Status = BasicModImportStatus.AlreadyInstalled;
                    return result;
                }

                var alternate = TrustedModSources.Find(project.ProjectId,minecraftVersion,loaderType);
                List<ModrinthService.ModVersion> versions;
                try
                {
                    versions = pinned != null ? CurseForgePresets.Versions(pinned, minecraftVersion, loaderType)
                        : await _modrinth.GetVersionsAsync(project.ProjectId, minecraftVersion, loaderType, cancellationToken);
                }
                catch (Exception e) when (alternate != null && !cancellationToken.IsCancellationRequested &&
                    e is HttpRequestException or TimeoutException or HttpIOException or JsonException)
                {
                    versions = [];
                }
                if (alternate != null && !versions.Any(v=>v.VersionId == alternate.ReleaseId))
                    versions = [..versions,alternate.ToVersion()];
                var ranges = new[] {modName, project.ProjectId, project.Slug}.Distinct()
                    .Where(_ranges.ContainsKey).SelectMany(key=>_ranges[key]).Distinct().ToArray();
                var candidates = versions.Where(v => (requiredVersion == "" || v.VersionId == requiredVersion) &&
                    ranges.All(range => BuildAnalyzer.Fits(v.VersionNumber, range))).ToArray();
                if (versions.Count > 0 && ranges.Length > 0 && candidates.Length == 0)
                    return Skip($"{project.Title} の要求範囲 {string.Join(" / ",ranges)} に合う版がありません。");
                ModSide Side(ModrinthService.ModVersion v) => ModSidePolicy.Combine(project.Side, v.Side);
                var best = ModrinthService.SelectBestVersion(candidates.Where(v => Side(v).Allows(target)));
                if (best == null && candidates.Length > 0)
                {
                    result.Side = Side(ModrinthService.SelectBestVersion(candidates)!);
                    return Skip($"{result.Side.Label()}。{target.Label()}向けの版を確認できません。");
                }
                if (best == null)
                {
                    if (canLookup && CurseForge != null && pinned == null && alternate == null) return await LookupAsync();
                    result.Status = BasicModImportStatus.NotFound;
                    result.Message = $"Minecraft {minecraftVersion} / {loaderType} 向けのバージョンがありません。";
                    return result;
                }

                result.Side = Side(best);
                if (pinned != null && CurseForgePresets.CheckRequirements(pinned, modsFolder, loaderType, loaderVersion) is string reason)
                    return Skip(reason);
                if (alternate != null && (alternate.ReleaseId != best.VersionId ||
                    !alternate.Hash.Equals(best.File.Sha512,StringComparison.OrdinalIgnoreCase))) alternate = null;
                if (best.File.Url != alternate?.Maven && !ModHistoryStore.ValidLink(best.File.Url, pinned != null ? "www.curseforge.com" : "cdn.modrinth.com")
                    || best.File.Sha512.Length != 128)
                    return Skip("配布URLまたはSHA-512を確認できません。");
                string fileName = Path.GetFileName(best.File.FileName);
                if (ModExclusion.IsBlocked(Path.GetFileNameWithoutExtension(fileName))) return Skip(ModExclusion.Message);
                string targetPath = Path.Combine(modsFolder, fileName);
                if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    !Path.GetFullPath(targetPath).StartsWith(Path.GetFullPath(modsFolder) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                {
                    result.Status = BasicModImportStatus.Failed;
                    result.Message = $"配布ファイル名を mods へ配置できません: {best.File.FileName}";
                    return result;
                }

                result.FileName = fileName;
                if (PreserveExisting && !File.Exists(targetPath) &&
                    Directory.EnumerateFiles(modsFolder, "*.jar").Select(Path.GetFileName).Any(n => n != null &&
                    (versions.Any(v => v.File.FileName.Equals(n, StringComparison.OrdinalIgnoreCase)) ||
                     ModJarIdentity.BelongsToMod(n, project.Slug) ||
                     ModJarIdentity.BelongsToMod(n, project.Slug.Replace("-", "")) ||
                     project.Slug == "timeless-and-classics-zero" && ModJarIdentity.BelongsToMod(n, "tacz"))))
                {
                    result.Status = BasicModImportStatus.AlreadyInstalled;
                    result.Message = "ホストが用意した版を維持";
                    return result;
                }

                bool exists = File.Exists(targetPath);
                if (!exists)
                {
                    string urlToFetch=best.File.Url;
                    if (pinned != null)
                    {
                        var approved=await ModDistribution.PinnedUrlAsync(pinned.ProjectId[3..],best.VersionId,cancellationToken);
                        if (approved==null) return Skip("CurseForge の自動配布を確認できません。公式ページから手動で導入してください。 " + best.File.Url);
                        urlToFetch=approved;
                    }
                    string[] urls = alternate == null ? [urlToFetch] : [urlToFetch,alternate.Maven];
                    var errors = new List<string>();
                    foreach (var url in urls.Distinct())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var host = new Uri(url).Host;
                        try
                        {
                            await _modrinth.DownloadFileAsync(url,tempPath,cancellationToken,progress,modName);
                            if (alternate != null)
                            {
                                using var stream = File.OpenRead(tempPath);
                                if (Convert.ToHexStringLower(await SHA512.HashDataAsync(stream,cancellationToken)) != alternate.Hash)
                                {
                                    errors.Add(host + " SHA-512が一致しません。");
                                    continue;
                                }
                            }
                            result.Source = host;
                            break;
                        }
                        catch (Exception e) when (!cancellationToken.IsCancellationRequested &&
                            e is HttpRequestException or TimeoutException or HttpIOException or EndOfStreamException)
                        {
                            errors.Add(host + " " + e.Message);
                        }
                    }
                    if (result.Source == "") throw new IOException("配布ファイルを取得できません。 " + string.Join(" / ",errors));
                }
                progress?.Report(Models.SyncProgressInfo.Stage($"{modName} を検証・配置中"));

                string source = exists ? targetPath : tempPath;
                using (var verifyStream = File.OpenRead(source))
                {
                    string actual = Convert.ToHexString(await SHA512.HashDataAsync(verifyStream, cancellationToken));
                    if (!actual.Equals(best.File.Sha512, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Status = BasicModImportStatus.Failed;
                        result.Message = exists ? "同名ファイルの内容が異なるため変更しません。" : "SHA-512が一致しません。";
                        return result;
                    }
                }
                if (ModExclusion.ContainsBlockedMod(source)) return Skip(ModExclusion.Message);
                result.Side = ModSidePolicy.Combine(result.Side, ModHistoryScanner.DeclaredSide(source));
                if (!result.Side.Allows(target)) return Skip($"JARを確認した結果、{result.Side.Label()}です。");

                foreach (var dependency in best.Required)
                {
                    if (Sinytra && dependency.ProjectId == "P7dR8mSH") continue;
                    // Some universal JARs list Kotlin bridges for both loader families as mandatory.
                    if (project.Slug == "lazyyyyy" && best.Required.Any(r => r.ProjectId == "Ha28R6CL") &&
                        best.Required.Any(r => r.ProjectId == "1vrSzlao") && dependency.ProjectId ==
                        (loaderType.Equals("Fabric", StringComparison.OrdinalIgnoreCase) ? "1vrSzlao" : "Ha28R6CL")) continue;
                    // The universal Preloading Tricks archive declares Fabric API in fabric.mod.json only.
                    if (project.Slug == "preloading-tricks" && dependency.ProjectId == "P7dR8mSH" &&
                        !loaderType.Equals("Fabric", StringComparison.OrdinalIgnoreCase)) continue;
                    if (dependency.ProjectId == "") return Skip("必須の前提MODを特定できません。");
                    // Shulker Box Tooltip 4.0.4 for Forge 1.20.1 declares cloth_config [10.0.0,)
                    // in mods.toml. Reuse 11.1.165 from InvMove instead of downgrading to 11.1.106.
                    string versionId = CompatibleRelease(best.VersionId, dependency.ProjectId, dependency.VersionId);
                    if (best.VersionId == "QMp2SF1u" && dependency is { ProjectId: "9s6osm5g", VersionId: "JoLgnJ0G" } &&
                        installed.GetValueOrDefault(dependency.ProjectId) == "XDxq18VI") versionId = "XDxq18VI";
                    var child = await ImportOneAsync(packRoot, modsFolder, minecraftVersion, loaderType,
                        dependency.ProjectId, progress, cancellationToken, target, results, installed,
                        new HashSet<string>(path), versionId, loaderVersion);
                    if (child.Status != BasicModImportStatus.AlreadyInstalled) results.Add(child);
                    if (!child.Changed && child.Status != BasicModImportStatus.AlreadyInstalled)
                        return Skip($"必須の前提MOD {child.Title} ({child.ModName}) を導入できません。");
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (exists)
                {
                    installed[project.ProjectId] = best.VersionId;
                    result.Status = BasicModImportStatus.AlreadyInstalled;
                    result.FileSize = new FileInfo(targetPath).Length;
                    return result;
                }

                var knownNames = versions.Select(v => v.File.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                // Older builds and the NeoForge port use the same mod ID with a different project slug.
                if (project.Slug == "timeless-and-classics-zero")
                    foreach (string jar in Directory.EnumerateFiles(modsFolder, "*.jar"))
                        if (ModJarIdentity.BelongsToMod(Path.GetFileName(jar), "tacz")) knownNames.Add(Path.GetFileName(jar));
                List<string> replaced = ArchiveAndInstall(packRoot, modsFolder, project.Slug, fileName, DateTime.Now, tempPath, knownNames);
                installed[project.ProjectId] = best.VersionId;

                result.FileSize = new FileInfo(targetPath).Length;
                result.ReplacedFiles.AddRange(replaced);
                result.Status = replaced.Count > 0 ? BasicModImportStatus.Replaced : BasicModImportStatus.Added;
                result.Message = replaced.Count > 0
                    ? $"{replaced.Count} 件の旧バージョンを .craftsync\\replaced-mods へ退避しました。"
                    : string.Empty;
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Status = BasicModImportStatus.Failed;
                result.Message = ex.Message;
                return result;
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        private static void RemoveStaleTempFiles(string modsFolder)
        {
            DateTime cutoff = DateTime.UtcNow.AddHours(-6);
            foreach (string leftover in Directory.GetFiles(modsFolder, TempFilePattern))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(leftover) < cutoff) File.Delete(leftover);
                }
                catch
                {
                    // 後片付けの失敗は導入結果に影響しない。
                }
            }
        }
    }
}
