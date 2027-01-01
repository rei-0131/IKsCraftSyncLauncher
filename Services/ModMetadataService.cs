using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public sealed class ModMetadataService(HttpClient? http = null)
{
    private const string MR = "https://api.modrinth.com/v2/";
    private const string CF = "https://api.curseforge.com/v1/";
    private static readonly HttpClient DefaultClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 32 * 1024 * 1024
    };

    internal async Task<JsonElement> Request(string url, object? body, CancellationToken token, string? key = null)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body);
        request.Headers.UserAgent.ParseAdd($"IKsCraftSyncLauncher/{AppUpdater.CurrentAppVersion}");
        if (key != null)
        {
            if(!ModHistoryStore.ValidLink(url,"api.curseforge.com")) throw new InvalidOperationException("APIキーの送信先が不正です。");
            request.Headers.Add("x-api-key", key);
        }
        using var response = await (http ?? DefaultClient).SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(token);
    }

    internal async Task<JsonElement> CurseForgeDataAsync(string path, string key, CancellationToken token) =>
        (await Request(CF + path,null,token,key)).Field("data");

    public async Task<List<string>> EnrichAsync(IEnumerable<ScannedPack> packs, string? key,
        CancellationToken token, IProgress<string>? progress = null)
    {
        var warnings = new List<string>();
        var jars = packs.SelectMany(p => p.Jars).ToList();
        async Task Run(string name, Func<Task> action)
        {
            progress?.Report(name + " と照合中…");
            try { await action(); }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException or FormatException)
            {
                warnings.Add($"{name} の照合を中断しました。取得済みの情報で登録できます。{(ex as HttpRequestException)?.StatusCode}");
            }
        }
        await Run("Modrinth", () => LookupModrinth(jars, token));
        if (!string.IsNullOrWhiteSpace(key))
            await Run("CurseForge", () => LookupCurseForge(jars, key, token));
        return warnings;
    }

    public async Task<List<string>> IdentifySidesAsync(List<ScannedMod> jars, CancellationToken token = default)
    {
        try { await LookupModrinth(jars, token, true); return []; }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            return ["Modrinthの照合が完了しませんでした。判定できた情報のみ表示します。"];
        }
    }

    private async Task LookupModrinth(List<ScannedMod> jars, CancellationToken token, bool onlySides = false)
    {
        var byHash = jars.ToLookup(j => j.File.Hash);
        foreach (var hashes in byHash.Select(g => g.Key).Chunk(60))
        {
            var versions = await Request(MR + "version_files", new { hashes, algorithm = "sha512" }, token);
            foreach (var property in versions.EnumerateObject())
            foreach (var jar in byHash[property.Name])
            {
                var side = ModSidePolicy.FromMetadata(property.Value.Text("environment"));
                jar.Project = property.Value.Text("project_id");
                jar.Release = property.Value.Text("id");
                jar.Games = property.Value.Field("game_versions").Items().Select(v => v.ToString()).ToArray();
                jar.Loaders = property.Value.Field("loaders").Items().Select(v => v.ToString()).ToArray();
                foreach (var dep in property.Value.Field("dependencies").Items().Where(d => d.Text("dependency_type") == "required"))
                    if (dep.Text("project_id") != "") jar.Dependencies.Add(new(dep.Text("project_id"), Release: dep.Text("version_id")));
                jar.File = jar.File with { Side = ModSidePolicy.Combine(jar.File.Side, side) };
            }
            var projects = versions.EnumerateObject().ToLookup(p => p.Value.Text("project_id"), p => p.Name);
            if (onlySides && hashes.All(h => byHash[h].All(j => j.File.Side != ModSide.Unknown))) continue;
            if (projects.Count == 0) continue;
            string Query(IEnumerable<string> ids) => "?ids=" + Uri.EscapeDataString(JsonSerializer.Serialize(ids.Distinct().ToArray()));
            var results = await Request(MR + "projects" + Query(projects.Select(g => g.Key)), null, token);
            var teams = new Dictionary<string, List<PlayedMod>>();
            foreach (var project in results.Items())
            {
                foreach (string hash in projects[project.Text("id")])
                foreach (var jar in byHash[hash])
                {
                    var info = jar.Info;
                    if (jar.File.Side == ModSide.Unknown) jar.File = jar.File with { Side = ModSidePolicy.FromProject(project) };
                    if (onlySides) continue;
                    string slug = project.Text("slug");
                    if (slug == "") continue;
                    info.Modrinth = "https://modrinth.com/mod/" + Uri.EscapeDataString(slug);
                    bool primary = jar == byHash[hash].First() || jar.File.Id == byHash[hash].First().File.Id;
                    if (primary && project.Text("title") != "") info.Name = project.Text("title");
                    if (info.Description == "") info.Description = project.Text("description");
                    if (ModHistoryStore.ValidIcon(project.Text("icon_url"))) info.Icon = project.Text("icon_url");
                    if (jar.File.Version == "不明" && versions.Field(hash).Text("version_number") is { Length: > 0 } version)
                        jar.File = jar.File with { Version = version };
                    ModCategories.Classify(info, jar.File.Id, project.Field("categories").Items().Select(c => c.ToString()));
                    if (info.Authors == "" && project.Text("team") is { Length: > 0 } team)
                    {
                        if (!teams.ContainsKey(team)) teams[team] = [];
                        teams[team].Add(info);
                    }
                }
            }
            if (teams.Count == 0) continue;
            var members = await Request(MR + "teams" + Query(teams.Keys), null, token);
            foreach (var group in members.Items())
            {
                if (!teams.TryGetValue(group.Items().FirstOrDefault().Text("team_id"), out var mods)) continue;
                string authors = string.Join(", ", group.Items().Where(m => m.Field("accepted").ValueKind != JsonValueKind.False)
                    .Select(m => m.Field("user").Text("username")).Where(s => s.Length > 0));
                foreach (var mod in mods) mod.Authors = authors;
            }
        }
    }

    private async Task LookupCurseForge(List<ScannedMod> jars, string key, CancellationToken token)
    {
        var byFingerprint = jars.Where(j => j.Fingerprint.HasValue).ToLookup(j => j.Fingerprint!.Value);
        foreach (var fingerprints in byFingerprint.Select(g => g.Key).Chunk(50))
        {
            var matches = await Request(CF + "fingerprints/432", new { fingerprints }, token, key);
            var files = matches.Field("data").Field("exactMatches").Items().Select(m => m.Field("file"))
                .ToLookup(f => f.Field("modId").GetInt32(), f => f.Field("fileFingerprint").GetUInt32());
            if (files.Count == 0) continue;
            var mods = await Request(CF + "mods", new { modIds = files.Select(g => g.Key).ToArray() }, token, key);
            foreach (var mod in mods.Field("data").Items())
            foreach (uint fingerprint in files[mod.Field("id").GetInt32()])
            foreach (var jar in byFingerprint[fingerprint])
            {
                var info = jar.Info;
                var link = mod.Field("links").Text("websiteUrl");
                if (ModHistoryStore.ValidLink(link, "curseforge.com", "www.curseforge.com")) info.CurseForge = link;
                if (info.Modrinth == "" && mod.Text("name") != "" && jar.File.Id == byFingerprint[fingerprint].First().File.Id)
                    info.Name = mod.Text("name");
                if (info.Description == "") info.Description = mod.Text("summary");
                if (info.Authors == "") info.Authors = string.Join(", ", mod.Field("authors").Items().Select(a => a.Text("name")));
                var icon = mod.Field("logo").Text("thumbnailUrl");
                if (info.Icon == "" && ModHistoryStore.ValidIcon(icon)) info.Icon = icon;
                ModCategories.Classify(info, jar.File.Id, mod.Field("categories").Items().Select(c => c.Text("slug")));
            }
        }
    }
}

// CurseForge file fingerprint: MurmurHash2, seed 1, excluding ASCII whitespace.
internal static class CurseFingerprint
{
    public static uint Compute(Stream input)
    {
        const uint m = 0x5bd1e995;
        var buffer = new byte[65536];
        uint length = 0, hash = 0, word = 0;
        int shift = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            input.Position = 0;
            hash = 1 ^ length;
            int n;
            while ((n = input.Read(buffer)) != 0)
            {
                foreach (byte b in buffer.AsSpan(0, n))
                {
                    if (b is 9 or 10 or 13 or 32) continue;
                    if (pass == 0) { length++; continue; }
                    word |= (uint)b << shift;
                    shift += 8;
                    if (shift != 32) continue;
                    word *= m;
                    hash = hash * m ^ (word ^ (word >> 24)) * m;
                    word = 0;
                    shift = 0;
                }
            }
        }
        if (shift > 0) hash = (hash ^ word) * m;
        hash = (hash ^ (hash >> 13)) * m;
        return hash ^ (hash >> 15);
    }
}
