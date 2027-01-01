using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;

static class ModHistoryTests
{
    static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    static void Jar(string pack, string file, params (string Name, string Content)[] entries)
    {
        string mods = Directory.CreateDirectory(Path.Combine(pack, "mods")).FullName;
        using var zip = ZipFile.Open(Path.Combine(mods, file), ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry.Name).Open());
            writer.Write(entry.Content);
        }
    }

    public static Task RunAsync()
    {
        using var root = new DirectoryFixture();
        string a = Path.Combine(root.Path, "PACK_A");
        string b = Path.Combine(root.Path, "PACK_B");
        Jar(a, "a.jar", ("META-INF/mods.toml", """
            modLoader="javafml"
            [[mods]]
            modId="create"
            displayName="Create"
            version="${file.jarVersion}"
            authors="Test Author"
            description='''test
            mod'''
            displayURL="https://www.curseforge.com/minecraft/mc-mods/create"
            [[dependencies.create]]
            modId="forge"
            """), ("META-INF/MANIFEST.MF", "Implementation-Version: 0.5.1\r\n"));
        Jar(a, "lib.jar", ("fabric.mod.json", """{"id":"architectury","name":"Architectury","version":"1.0","authors":[{"name":"Team"}]}"""));
        File.WriteAllText(Path.Combine(a, "manifest_host.json"), """{"MinecraftVersion":"1.20.1","Loader":"forge-47.3.0"}""");
        File.WriteAllText(Path.Combine(a, "mods", "disabled.jar.disabled"), "ignored");
        var first = ModHistoryScanner.Scan(a, fingerprint: true);
        var history = new ModHistory();
        Check(first.Count == 2 && first.Name == "PACK_A" && first.Loader == "Forge" && first.LoaderVersion == "47.3.0", "パック識別");
        Check(history.Import(first) && !history.Import(ModHistoryScanner.Scan(a)), "同一構成の重複");
        Check(history.Mods["create"].CurseForge.EndsWith("/create") && history.Mods["architectury"].Authors == "Team", "メタデータ");
        Check(history.History[0].Files.Single(f => f.Id == "create").Version == "0.5.1", "JARの実装バージョン");
        history.Mods["create"].Favorite = true;
        history.Mods["create"].Notes = "忘れずに";
        history.Mods["create"].Edited = true;
        history.Mods["create"].Categories = ["独自", "工業系"];
        string neo = """
            [[mods]]
            modId="create"
            version="6.0.0"
            displayName="Create"
            """;
        Jar(b, "b.jar", ("META-INF/neoforge.mods.toml", neo));
        Jar(b, "unknown-1.1.jar");
        File.WriteAllText(Path.Combine(b, "manifest.json"), """{"minecraft":{"version":"1.21.1","modLoaders":[{"id":"neoforge-21.1.1"}]}}""");
        File.WriteAllText(Path.Combine(b, "minecraftinstance.json"), """
            {"installedAddons":[{"installedFile":{"fileName":"unknown-1.1.jar"},
            "webSiteURL":"https://www.curseforge.com/minecraft/mc-mods/test","authors":[{"name":"Local Author"}]}]}
            """);
        var second = ModHistoryScanner.Scan(b);
        Check(second.Warnings.Count == 1 && second.Loader == "NeoForge", "NeoForgeまたはファイル名フォールバック");
        Check(second.Jars.Single(j => j.Info.Authors == "Local Author").Info.CurseForge.EndsWith("/test"), "CurseForgeの管理情報");
        history.Import(second);
        File.Delete(Path.Combine(a, "mods", "lib.jar"));
        File.Delete(Path.Combine(a, "mods", "a.jar"));
        Jar(a, "new.jar", ("META-INF/mods.toml", neo));
        Jar(a, "extra.jar", ("fabric.mod.json", """{"id":"extra","name":"Extra","version":"1.0.0"}"""));
        history.Import(ModHistoryScanner.Scan(a));
        var store = new ModHistoryStore(root.Path);
        ModHistoryStore.Save(store.HostFile, history);
        ModHistoryStore.Save(store.HostFile, history);
        var loaded = store.LoadHost();
        Check(loaded.History.Count == 3 && loaded.Mods.Count == 4 && loaded.Mods["create"].Notes == "忘れずに", "履歴復元");
        Check(!File.ReadAllText(store.HostFile).Contains("PACK_A\\\\") && File.Exists(store.HostFile + ".bak"), "保存内容");
        var index = new ModHistoryIndex(loaded);
        var ranked = index.Query(rank: true);
        Check(ranked[0].Id == "create" && ranked[0].PackCount == 2 && ranked[0].Uses.Count == 3, "重複を除いたパック集計");
        Check(index.Query(search: "author", category: "独自", favorites: true, loader: "NeoForge").Count == 1, "検索");
        Check(index.Query(loader: "Forge", minecraft: "1.21.1").Count == 0, "版とローダーが別の履歴に一致");
        Check(index.Query(hideLibraries: true).Count == 3, "前提MOD除外");
        var revisions = loaded.Revisions("pack_a").ToArray();
        var changes = index.Query(revisions[0], revisions[1], previous: true).Select(r => r.Change).ToHashSet();
        Check(changes.SetEquals(["版変更", "追加", "削除"]), "履歴差分");
        var comparison = index.Query(revisions[0], loaded.Revisions("PACK_B").Single());
        Check(comparison.Any(r => r.Change.StartsWith("共通")) && comparison.Any(r => r.Change == "A のみ") &&
            comparison.Any(r => r.Change == "B のみ"), "パック比較");
        Check(store.ClientFile("localhost:9123") != store.ClientFile("localhost:9124"), "接続先別キャッシュ");
        loaded.Mods["create"].Modrinth = "file:///test";
        try { ModHistoryStore.Save(store.HostFile, loaded); throw new Exception("不正リンクを受理"); }
        catch (InvalidDataException) { }
        Check(store.LoadHost().Mods["create"].Modrinth == "", "検証エラーで元ファイル変更");
        return Task.CompletedTask;
    }

    public static async Task LookupAsync()
    {
        using var root = new DirectoryFixture();
        Jar(root.Path, "demo.jar", ("fabric.mod.json", """{"id":"demo","version":"1.0"}"""));
        var pack = ModHistoryScanner.Scan(root.Path, fingerprint: true);
        var jar = pack.Jars.Single();
        using var client = new HttpClient(new FakeApi(jar));
        var warnings = await new ModMetadataService(client).EnrichAsync([pack], "test", CancellationToken.None);
        Check(warnings.Count == 0 && jar.Info.Authors == "Alice" && jar.Info.Name == "Demo" &&
            jar.Info.Categories.Contains("魔法系") && jar.Info.Modrinth.EndsWith("/demo") &&
            jar.Info.CurseForge.EndsWith("/demo") && jar.Info.Icon.EndsWith(".png"), "サイト連携");
    }

    sealed class FakeApi(ScannedMod jar) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Check(request.Headers.Contains("x-api-key") == (uri.Host == "api.curseforge.com"), "APIキーの送信先");
            string payload = request.Content == null ? "" : await request.Content.ReadAsStringAsync(token);
            Check(!payload.Contains(".jar") && (uri.AbsolutePath != "/v2/version_files" || payload.Contains(jar.File.Hash)), "照合データ");
            object result = uri.AbsolutePath switch
            {
                "/v2/version_files" => new Dictionary<string,object> { [jar.File.Hash] = new { project_id = "proj" } },
                "/v2/projects" => new[] { new { id = "proj", slug = "demo", team = "team", title = "Demo", categories = new[] { "magic" }, icon_url = "https://cdn.modrinth.com/icon.png" } },
                "/v2/teams" => new[] { new[] { new { team_id = "team", user = new { username = "Alice" } } } },
                "/v1/fingerprints/432" => new { data = new { exactMatches = new[] { new { file = new { modId = 1, fileFingerprint = jar.Fingerprint } } } } },
                "/v1/mods" => new { data = new[] { new { id = 1, links = new { websiteUrl = "https://www.curseforge.com/minecraft/mc-mods/demo" } } } },
                _ => throw new Exception(uri.ToString())
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
        }
    }

    sealed class DirectoryFixture : IDisposable
    {
        readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("CraftSyncHistory-");
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(true);
    }
}
