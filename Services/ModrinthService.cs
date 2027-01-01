using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IKsCraftSyncLauncher.Services
{
    /// <summary>
    /// Modrinth の公開APIから Mod のプロジェクトと、パックの Minecraft 版本・ローダーに合う
    /// 配布ファイルを取得する。Mod名(表示名・slug どちらも可)で検索し、最適版本を選ぶ。
    /// </summary>
    public sealed class ModrinthService
    {
        private const string ApiBase = "https://api.modrinth.com/v2";
        private static readonly HttpClient DefaultHttp = CreateHttpClient();
        private readonly HttpClient Http;
        private readonly Dictionary<string, ModProject> _projects = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ModVersion>> _versions = new();
        public ModrinthService(HttpClient? http = null) => Http = http ?? DefaultHttp;

        public sealed record ModProject(string ProjectId, string Slug, string Title, ModSide Side = ModSide.Unknown);
        public sealed record RequiredMod(string ProjectId, string VersionId);

        public sealed record ModVersionFile(string FileName, string Url, long Size, string Sha512);

        public sealed record ModVersion(
            string VersionId,
            string VersionNumber,
            string VersionType,
            DateTime PublishedUtc,
            long Downloads,
            ModVersionFile File)
        {
            public ModSide Side { get; init; }
            public List<RequiredMod> Required { get; init; } = [];
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect=false }) { Timeout = TimeSpan.FromSeconds(60) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"IKsCraftSyncLauncher/{AppUpdater.CurrentAppVersion}");
            return client;
        }

        public async Task<ModProject?> GetProjectAsync(string id, CancellationToken token)
        {
            if (_projects.TryGetValue(id, out var cached)) return cached;
            using var doc = await BuildDownload.GetAsync(Http,$"{ApiBase}/project/{Uri.EscapeDataString(id)}",token,
                async (response,t)=>response.IsSuccessStatusCode ? JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(t)) : null,true);
            if (doc == null) return null;
            var project = doc.RootElement;
            if (project.Text("project_type") != "mod" || project.Text("id") == "" || project.Text("slug") == "") return null;
            var metadata = new ModProject(project.Text("id"), project.Text("slug"), project.Text("title"), ModSidePolicy.FromProject(project));
            _projects[metadata.ProjectId] = _projects[metadata.Slug] = metadata;
            return metadata;
        }

        /// <summary>プロジェクトID、slugまたは表示名が一致するMODだけを導入する。</summary>
        public async Task<ModProject?> FindProjectAsync(string modName, CancellationToken cancellationToken = default)
        {
            string name = (modName ?? string.Empty).Trim();
            if (name.Length == 0) return null;
            if (ModSidePolicy.IsGraveStone(name))
                return await GetProjectAsync(ModSidePolicy.GraveStoneProject, cancellationToken);
            if (name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
                await GetProjectAsync(name, cancellationToken) is { } direct) return direct;

            string url = $"{ApiBase}/search?query={Uri.EscapeDataString(name)}&limit=10";
            using JsonDocument doc = await BuildDownload.JsonAsync(Http,url,cancellationToken);
            if (!doc.RootElement.TryGetProperty("hits", out JsonElement hits) || hits.ValueKind != JsonValueKind.Array)
                return null;

            var candidates = new List<ModProject>();
            foreach (JsonElement hit in hits.EnumerateArray())
            {
                string slug = GetString(hit, "slug");
                string projectId = GetString(hit, "project_id");
                if (slug.Length == 0 || projectId.Length == 0) continue;
                candidates.Add(new ModProject(projectId, slug, GetString(hit, "title")));
            }

            string normalized = ModJarIdentity.NormalizeModName(name);
            ModProject? exact = candidates.FirstOrDefault(c =>
                ModJarIdentity.NormalizeModName(c.Slug).Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
                c.Title.Equals(name, StringComparison.OrdinalIgnoreCase));
            return exact == null ? null : await GetProjectAsync(exact.ProjectId, cancellationToken);
        }

        /// <summary>指定 Minecraft 版本・ローダーで利用可能な版本を、配布ファイル付きで取得する。</summary>
        public async Task<List<ModVersion>> GetVersionsAsync(
            string projectReference,
            string minecraftVersion,
            string loaderType,
            CancellationToken cancellationToken = default)
        {
            string gameVersions = Uri.EscapeDataString($"[\"{minecraftVersion.Trim()}\"]");
            string loaders = Uri.EscapeDataString($"[\"{ToModrinthLoader(loaderType)}\"]");
            string url = $"{ApiBase}/project/{Uri.EscapeDataString(projectReference.Trim())}/version" +
                $"?game_versions={gameVersions}&loaders={loaders}";

            if (_versions.TryGetValue(url, out var cached)) return cached;
            using JsonDocument doc = await BuildDownload.JsonAsync(Http,url,cancellationToken);
            var versions = new List<ModVersion>();
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return versions;

            foreach (JsonElement element in doc.RootElement.EnumerateArray())
            {
                if (!element.Field("game_versions").Items().Any(v => v.ToString() == minecraftVersion.Trim()) ||
                    !element.Field("loaders").Items().Any(v => v.ToString() == ToModrinthLoader(loaderType))) continue;
                string status = GetString(element, "status");
                if (status.Length > 0 && !status.Equals("listed", StringComparison.OrdinalIgnoreCase)) continue;

                ModVersionFile? file = ReadPrimaryFile(element);
                if (file == null) continue;

                versions.Add(new ModVersion(
                    GetString(element, "id"),
                    GetString(element, "version_number"),
                    GetString(element, "version_type"),
                    GetDate(element, "date_published"),
                    GetInt64(element, "downloads"),
                    file)
                {
                    Side = ModSidePolicy.FromMetadata(element.Text("environment")),
                    Required = element.Field("dependencies").Items().Where(d => d.Text("dependency_type") == "required")
                        .Select(d => new RequiredMod(d.Text("project_id"), d.Text("version_id"))).ToList()
                });
            }
            _versions[url] = versions;
            return versions;
        }

        /// <summary>release を最優先、次に公開日が新しい順、同刻ならダウンロード数が多い順で最適版本を選ぶ。</summary>
        public static ModVersion? SelectBestVersion(IEnumerable<ModVersion> versions)
        {
            return versions
                .Where(version => version.File.Url.Length > 0)
                .OrderBy(version => VersionTypeRank(version.VersionType))
                .ThenByDescending(version => version.PublishedUtc)
                .ThenByDescending(version => version.Downloads)
                .ThenBy(version => version.VersionNumber, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        public static string ToModrinthLoader(string loaderType)
        {
            string loader = (loaderType ?? string.Empty).Trim();
            if (loader.Equals(LoaderInfoService.Fabric, StringComparison.OrdinalIgnoreCase)) return "fabric";
            if (loader.Equals(LoaderInfoService.Forge, StringComparison.OrdinalIgnoreCase)) return "forge";
            if (loader.Equals(LoaderInfoService.NeoForge, StringComparison.OrdinalIgnoreCase)) return "neoforge";
            throw new NotSupportedException($"未対応のローダーです: {loaderType}");
        }

        /// <summary>配布ファイルを一時ファイルへ保存する(検証用にハッシュは呼び出し側で確認)。</summary>
        public async Task DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken = default,
            IProgress<Models.SyncProgressInfo>? progress = null, string name = "Mod")
        {
            await BuildDownload.GetAsync(Http,url,cancellationToken,async (response,t)=>
            {
                using var stream = await response.Content.ReadAsStreamAsync(t);
                using var target = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await ProgressCopy.CopyAsync(stream,target,response.Content.Headers.ContentLength,
                    progress,$"{name} をダウンロード中",t);
                return true;
            });
        }

        private static int VersionTypeRank(string versionType) => versionType.ToLowerInvariant() switch
        {
            "release" => 0,
            "beta" => 1,
            "alpha" => 2,
            _ => 3
        };

        private static ModVersionFile? ReadPrimaryFile(JsonElement versionElement)
        {
            if (!versionElement.TryGetProperty("files", out JsonElement files) || files.ValueKind != JsonValueKind.Array)
                return null;

            ModVersionFile? fallback = null;
            foreach (JsonElement file in files.EnumerateArray())
            {
                string fileName = Path.GetFileName(GetString(file, "filename"));
                string url = GetString(file, "url");
                if (fileName.Length == 0 || url.Length == 0) continue;
                if (!fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                    continue;

                long size = GetInt64(file, "size");
                string sha512 = string.Empty;
                if (file.TryGetProperty("hashes", out JsonElement hashes) && hashes.ValueKind == JsonValueKind.Object)
                    sha512 = GetString(hashes, "sha512");

                var entry = new ModVersionFile(fileName, url, size, sha512);
                if (file.TryGetProperty("primary", out JsonElement primary) && primary.ValueKind == JsonValueKind.True)
                    return entry;
                fallback ??= entry;
            }
            return fallback;
        }

        private static string GetString(JsonElement element, string name) =>
            element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;

        private static long GetInt64(JsonElement element, string name) =>
            element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out long parsed)
                ? parsed
                : 0;

        private static DateTime GetDate(JsonElement element, string name)
        {
            string text = GetString(element, name);
            if (text.Length == 0) return DateTime.MinValue;
            return DateTime.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTime parsed)
                ? parsed
                : DateTime.MinValue;
        }
    }
}
