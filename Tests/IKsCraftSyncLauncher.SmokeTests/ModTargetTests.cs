using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;

static class ModTargetTests
{
    static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    public static async Task TranslationAsync()
    {
        var dir = Directory.CreateTempSubdirectory("CraftTranslate-");
        try
        {
            var mock = new Mock();
            using var http = new HttpClient(mock);
            var service = new DescriptionTranslator(dir.FullName, http);
            const string text = "A better crafting table.";
            Check(await service.TranslateAsync("これは日本語です。", default) == "これは日本語です。" && mock.Calls == 0, "日本語のまま表示");
            Check(await service.TranslateAsync(text, default) == "改良した作業台です。", "翻訳取得");
            Check(await service.TranslateAsync(text, default) == "改良した作業台です。" && mock.Calls == 1, "キャッシュの再利用");
            Check(DescriptionTranslator.Split(string.Concat(Enumerable.Repeat("Mine ⚒🎮 abc. ", 100)))
                .All(p => Encoding.UTF8.GetByteCount(p) <= 500 && !p.Contains('\uFFFD')), "長文処理");
            var store = new ModHistoryStore(dir.FullName);
            var data = new ModHistory();
            data.Mods["demo"] = new() { Name = "Demo", Description = text };
            ModHistoryStore.Save(store.HostFile, data);
            var fresh = store.LoadHost().Mods["demo"];
            Check(fresh.JapaneseDescription == "改良した作業台です。" && fresh.Description == text, "原文と訳文の保持");
            mock.Fail = true;
            try { await service.TranslateAsync("Updated English description", default); throw new Exception("通信失敗を無視"); }
            catch (HttpRequestException) { }
            Check(service.Cached("Updated English description") == "" && service.Cached(text) != "", "失敗のキャッシュ防止");
        }
        finally { dir.Delete(true); }
    }

    public static async Task TargetsAsync()
    {
        var root = Directory.CreateTempSubdirectory("CraftTargets-");
        try
        {
            var old = JsonSerializer.Deserialize<BasicModEntry>("""{"ModName":"demo","Enabled":true}""")!;
            Check(old.Client && !old.Server, "既存の登録はクライアントだけに使用");
            var presets = ModSidePolicy.Recommended().ToList();
            var previous = new ModHistory();
            previous.Mods["gpumemleakfix"] = new() { Name = "Gpu memory leak fix" };
            previous.Mods["alltheleaks"] = new() { Name = "All The Leaks" };
            previous.Mods["smoothchunk"] = new() { Name = "Smooth Chunk Save", Edited = true };
            var store = new ModHistoryStore(root.FullName);
            ModHistoryStore.Save(store.HostFile, previous);
            var updated = store.LoadHost();
            Check(updated.Mods["gpumemleakfix"].Categories.Contains("軽量化・最適化") &&
                updated.Mods["alltheleaks"].Categories.Contains("軽量化・最適化") &&
                !updated.Mods["smoothchunk"].Categories.Any(), "未分類のみ軽量化に変更");
            var upgrade = new AppSettings { ModDefaultsV41Applied = true,
                BasicModInstallations = [new() { ModName = "BetterTab", Enabled = false }, new() { ModName = "Distant Horizons" }] };
            ModSidePolicy.ApplyDefaults(upgrade);
            Check(upgrade.BasicModInstallations.Select(e => e.ModName).ToHashSet().SetEquals(Extras.Append("gravestone-mod"))
                && !upgrade.BasicModInstallations.Single(e => e.ModName == "BetterTab").Enabled, "追加候補だけを移行");
            upgrade.BasicModInstallations.RemoveAll(e => e.ModName == "BetterTab");
            ModSidePolicy.ApplyDefaults(upgrade);
            Check(upgrade.BasicModInstallations.Count == Extras.Length, "削除した候補を再追加しない");
            var current = new AppSettings { ModDefaultsV41Applied = true, ModDefaultsV411Applied = true, BasicModInstallations = [] };
            ModSidePolicy.ApplyDefaults(current);
            var grave = current.BasicModInstallations.Single();
            Check(grave is { ModName:"gravestone-mod", Enabled:true, Server:true, Client:true, Utility:true, Preset:true }
                && ModSidePolicy.Selected(grave,ModTarget.Client,"Forge") && ModSidePolicy.Selected(grave,ModTarget.Server,"NeoForge")
                && !ModSidePolicy.Selected(grave,ModTarget.Server,"fabric"),"GraveStoneの旧版からの移行・対象ローダー");
            current.BasicModInstallations.Clear();
            ModSidePolicy.ApplyDefaults(current);
            Check(!current.BasicModInstallations.Any(),"削除したGraveStoneは維持");
            current.GraveStoneDefaultApplied = false;
            current.BasicModInstallations.Add(new() { ModName="GraveStone Mod", Enabled=false });
            ModSidePolicy.ApplyDefaults(current);
            Check(!current.BasicModInstallations.Single().Enabled,"同一候補の無効設定を維持");
            var serverChoices = ModSidePolicy.Names(presets, ModTarget.Server, "NeoForge", false);
            Check(serverChoices.Intersect(Extras).ToHashSet().SetEquals(["crafting-tweaks", "trashslot", "better-village",
                "timeless-and-classics-zero", "CutAll SMP", "immersive-aircraft", "jade-modded-entities", "MineAll SMP",
                "mmmmmmmmmmmm", "sophisticated-backpacks", "All The Leaks", "ThreadTweak Reforged", "mobtimizations",
                "Smooth Chunk Save", "Chunk Sending", "Limited Chunkloading", "adaptive-performance-tweaks"]), "追加候補のサーバー側選択");
            Check(presets.Count(e => !e.Utility) >= 40, "最適化候補が不足");
            Check(ModSidePolicy.Conflict("sodium", ["embeddium-0.3.31.jar"]) != null &&
                ModSidePolicy.Conflict("sodium", ["sodium-extra-1.20.jar"]) == null, "描画エンジンの重複判定");
            var entries = new List<BasicModEntry> { new() { ModName = "modernfix", Enabled = false } };
            ModSidePolicy.AddDefaults(entries);
            ModSidePolicy.AddDefaults(entries);
            Check(entries.Count == presets.Count && !entries.Single(e => e.ModName == "modernfix").Enabled, "既存の無効設定の引き継ぎ");
            var clientChoices = ModSidePolicy.Names(entries, ModTarget.Client, "Forge", false);
            Check(clientChoices.Intersect(Extras).ToHashSet().SetEquals(Extras.Except(["better-village", "Accelerated Rendering",
                "Smooth Chunk Save", "Chunk Sending", "Limited Chunkloading", "adaptive-performance-tweaks"])) &&
                clientChoices.Count(n => n == "neat") == 1, "追加候補のクライアント側選択");
            Check(clientChoices.Contains("journeymap") && clientChoices.Contains("jei") && !clientChoices.Contains("waystones") &&
                !clientChoices.Contains("xaeros-minimap") && !clientChoices.Contains("spark"), "便利系の選択");
            Check(ModSidePolicy.Names(entries, ModTarget.Server, "Forge", true).Contains("waystones"), "Waystonesの選択");
            Check(presets.Count(p => (p.ModName is "sodium" or "embeddium") && ModSidePolicy.Selected(p, ModTarget.Client, "Forge")) == 1, "描画MODの競合");
            string server = root.CreateSubdirectory("server").FullName;
            string client = root.CreateSubdirectory("client").FullName;
            ModSidePolicy.ValidateServerPath(server, [client]);
            foreach (string path in new[] { server, root.FullName, Path.Combine(server, "sub") })
            {
                try { ModSidePolicy.ValidateServerPath(server, [path]); throw new Exception("重複を検出できません"); }
                catch (InvalidDataException) { }
            }
            using var http = new HttpClient(new Mock());
            var installer = new BasicModImportService(new ModrinthService(http));
            var forgeDir = root.CreateSubdirectory("forge-check").FullName;
            installer.RequireRange("9nfaJPtX","[1.20.1-1,1.20.1-2)","1.20.1");
            var forgeResults = await installer.ImportAsync(forgeDir,"1.20.1","Forge",["9nfaJPtX","mpalladium"],target:ModTarget.Server);
            Check(forgeResults.Single(x=>x.ModName=="9nfaJPtX") is { Changed:true, FileName:"irons_lib-1.20.1-1.1.0.jar" },
                "Minecraft版付きの範囲で前提MODを選択");
            Check(forgeResults.Single(x=>x.ModName=="mpalladium").Message.Contains("ToadConfig"),"Palladium の専用サーバーへの誤配置を防止");
            await ExclusionAsync(root, installer);
            var results = await installer.ImportAsync(server, "1.20.1", "fabric",
                ["clientmod","servermod","both","mystery","localclient","baddep","mismatch","badsha"], target: ModTarget.Server);
            var files = Directory.GetFiles(Path.Combine(server, "mods")).Select(Path.GetFileName).ToHashSet();
            Check(files.SetEquals(["both.jar","servermod.jar","lib.jar"]), "導入先判定 " + string.Join(",", files));
            Check(results.Count(r => r.ModName == "clientmod" && r.Side == ModSide.ClientOnly && r.Status == BasicModImportStatus.Skipped) == 2 &&
                results.Single(r => r.ModName == "baddep").Status == BasicModImportStatus.Skipped &&
                results.Single(r => r.ModName == "localclient").Status == BasicModImportStatus.Skipped &&
                results.Single(r => r.ModName == "badsha").Status == BasicModImportStatus.Failed, "専用MODと不正ファイルの拒否");
            await installer.ImportAsync(client, "1.20.1", "fabric", ["clientmod","servermod","localclient"]);
            Check(Directory.GetFiles(Path.Combine(client, "mods")).Select(Path.GetFileName).ToHashSet()
                .SetEquals(["clientmod.jar", "localclient.jar"]), "クライアント側の判定");
            var pack = ModHistoryScanner.Scan(client);
            Check(pack.Jars.Single(j => j.File.Id == "localclient").File.Side == ModSide.ClientOnly, "JARの環境指定を記録");
            var history = new ModHistory();
            history.Import(pack);
            Check(new ModHistoryIndex(history).Query(clientOnly: true).Single().Id == "localclient", "専用MODの絞り込み");
            pack.Jars[0].File = pack.Jars[0].File with { Side = ModSide.ClientOnly };
            Check(!history.Import(pack) && history.History.Count == 1, "対応先の判明で履歴が増えました");
        }
        finally { root.Delete(true); }
    }

    static async Task ExclusionAsync(DirectoryInfo root, BasicModImportService installer)
    {
        string folder = root.CreateSubdirectory("exclude").FullName;
        var blocked = await installer.ImportAsync(folder, "1.20.1", "fabric",
            ["Distant Horizons", "distant-horizons", "uCdwusMi", "508933", "dependsdh", "renamed", "alias"]);
        var mods = Path.Combine(folder, "mods");
        Check(blocked.Count == 8 && blocked.All(r => r.Status == BasicModImportStatus.Skipped) &&
            !Directory.EnumerateFiles(mods).Any(), "禁止MODとそれを要求するMODを除外");
        var noQuests = await installer.ImportAsync(folder, "1.21.1", "NeoForge", ["BetterTab"], loaderVersion: "21.1.219");
        Check(noQuests.Single().Message.Contains("FTB Quests"), "BetterTab の前提チェック");
        CreateJar(mods, "DistantHorizons-1.jar", "distanthorizons", "1");
        CreateJar(mods, "hidden.jar", "distanthorizons", "1");
        using (var zip = ZipFile.Open(Path.Combine(mods, "hidden-neo.jar"), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("META-INF/neoforge.mods.toml").Open()))
            writer.WriteLine("[[mods]]\nmodId = 'distanthorizons'");
        using (var zip = ZipFile.Open(Path.Combine(mods, "other.jar"), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("META-INF/mods.toml").Open()))
            writer.WriteLine("[[mods]]\nmodId = 'other'\n[[dependencies.other]]\nmodId = 'distanthorizons'\nmandatory = false");
        var manifest = await new ManifestBuilder().BuildManifestAsync(folder);
        Check(manifest.Files.Single().Path == "mods/other.jar", "名前変更後も禁止MODを配信しない");
        manifest.Files.Add(new() { Path = "mods/Distant-Horizons.jar" });
        Check(PackSyncPolicy.GetFilesForSync(manifest, true).Count() == 1, "旧ホストの禁止MODも除外");
        var client = new SyncClient();
        client.CleanupObsoleteFiles(folder, new ModpackManifest());
        Check(Directory.GetFiles(mods).Length == 3 && !File.Exists(Path.Combine(mods, "other.jar")), "既存の禁止MODは削除しない");
        var staging = Directory.CreateDirectory(Path.Combine(folder, ".craftsync-staging", "mods"));
        CreateJar(staging.FullName, "new.jar", "distanthorizons", "1");
        byte[] bytes = File.ReadAllBytes(Path.Combine(staging.FullName, "new.jar"));
        var incoming = new ModpackManifest { AllocatedMemoryGb = 4 };
        incoming.Files.Add(new() { Path = "mods/new.jar", Size = bytes.Length, Hash = Convert.ToHexString(SHA256.HashData(bytes)) });
        try
        {
            await client.SyncFilesAsync("http://localhost:1", "Test", incoming, folder,
                new Progress<SyncProgressInfo>(), CancellationToken.None, deferCompletion: true);
            throw new Exception("名前変更された禁止MODの受信を拒否できません");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains(ModExclusion.Message)) { }
        Check(!File.Exists(Path.Combine(mods, "new.jar")), "同期時の配置を防止");
    }

    public static async Task CatalogAsync()
    {
        foreach (var (loader, mc) in new[] { ("Forge", "1.20.1"), ("NeoForge", "1.21.1") })
        {
            var installer = new BasicModImportService();
            foreach (ModTarget target in new[] { ModTarget.Server, ModTarget.Client })
            {
                var root = Directory.CreateTempSubdirectory("CraftCatalog-");
                try
                {
                    var names = ModSidePolicy.Names(ModSidePolicy.Recommended(), target, loader, true).ToList();
                    if (target == ModTarget.Client) names.Add("Accelerated Rendering");
                    // Fixture for BetterTab's optional selection in packs that already contain FTB Quests.
                    if (target == ModTarget.Client) CreateJar(root.CreateSubdirectory("mods").FullName,
                        "ftb-quests-" + loader + "-1.jar", "ftbquests", loader == "Forge" ? "2001.4.18" : "2101.1.21");
                    var results = await installer.ImportAsync(root.FullName, mc, loader, names, target: target,
                        loaderVersion: loader == "Forge" ? "47.4.10" : "21.1.219");
                    Console.WriteLine($"{loader} {mc} {target} {names.Count} 候補 / 前提含め {results.Count(r => r.Changed)} 件");
                    foreach (var result in results.Where(r => !r.Changed && r.Status != BasicModImportStatus.AlreadyInstalled))
                        Console.WriteLine($"  {result.ModName} {result.Status} {result.Message}");
                    foreach (var result in results.Where(r => r.Changed && Extras.Contains(r.ModName)))
                        Console.WriteLine($"  {result.ModName} {result.FileName}");
                    Check(results.All(r => !r.Changed || r.Side.Allows(target)) && results.Count(r => r.Changed) >= 10, "導入先のフィルタ");
                    var missing = names.Intersect(Extras).Except(results.Where(r => r.Changed).Select(r => r.ModName)).ToList();
                    if (loader == "NeoForge" && results.Any(r => r.ModName == "mobtimizations" && r.Status == BasicModImportStatus.NotFound))
                        missing.Remove("mobtimizations");
                    Check(missing.Count == 0, "追加MODの導入失敗 " + string.Join(", ", missing));
                    var scan = ModHistoryScanner.Scan(root.FullName);
                    var duplicate = scan.Jars.GroupBy(j => j.File.Id).Where(g => g.Select(j => j.File.Jar).Distinct().Count() > 1);
                    foreach (var group in duplicate) Console.WriteLine($"重複 {group.Key} {string.Join(", ",group.Select(j => j.File.Jar))}");
                    Check(!duplicate.Any(), "MOD ID 重複");
                }
                finally { root.Delete(true); }
            }
        }
    }

    private static readonly string[] Extras = ["shulkerboxtooltip", "better-advancements", "equipment-compare",
        "betterf3", "chat-heads", "crafting-tweaks", "trashslot", "Better Tags", "BetterTab", "better-village",
        "timeless-and-classics-zero", "CutAll SMP", "immersive-aircraft", "jade-modded-entities", "MineAll SMP",
        "mmmmmmmmmmmm", "sophisticated-backpacks", "nbt-autocomplete", "GPU Memory Leak Fix", "All The Leaks",
        "ThreadTweak Reforged", "mobtimizations", "Smooth Chunk Save", "Chunk Sending", "Limited Chunkloading",
        "adaptive-performance-tweaks", "Accelerated Rendering"];

    private static void CreateJar(string folder, string filename, string id, string version)
    {
        using var zip = ZipFile.Open(Path.Combine(folder, filename), ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("fabric.mod.json").Open());
        writer.Write(JsonSerializer.Serialize(new { id, version }));
    }

    public static async Task NetworkAsync()
    {
        var root = Directory.CreateTempSubdirectory("CraftTargetNet-");
        try
        {
            var installer = new BasicModImportService();
            foreach (var (mc,loader) in new[] { ("1.20.1","Forge"), ("1.21.1","NeoForge") })
            {
                foreach (var target in new[] {ModTarget.Client,ModTarget.Server})
                {
                    string folder = root.CreateSubdirectory(mc + target).FullName;
                    var mods = await installer.ImportAsync(folder,mc,loader,["gravestone-mod","brandonscore","codechickenlib"],target:target);
                    var jars = ModHistoryScanner.Scan(folder).Jars;
                    if(target==ModTarget.Client)
                    {
                        var manifest=await new ManifestBuilder().BuildManifestAsync(folder);
                        await new ModDistribution(new ModMetadataService()).ResolveAsync(manifest,folder,null,default);
                        Check(manifest.Files.All(f=>f.Origin?.Provider=="Modrinth"),"ModrinthとJARの実照合");
                        var copy=root.CreateSubdirectory(mc+"-client");
                        var receiver=new SyncClient();
                        await receiver.SyncFilesAsync("http://localhost:1","test",manifest,copy.FullName,new Progress<SyncProgressInfo>(),default);
                        Check(receiver.ReceivedBytes==manifest.Files.Sum(f=>f.Size),"ホストに依存せず公式から直接同期");
                        Console.WriteLine($"{mc} 公式から直接同期 {receiver.ReceivedBytes} bytes");
                        File.WriteAllText(Path.Combine(copy.FullName,"manifest_local.json"),JsonSerializer.Serialize(manifest));
                        var reused=new SyncClient {ReuseInstalled=true};
                        await reused.SyncFilesAsync("http://localhost:1","test",manifest,root.CreateSubdirectory(mc+"-reuse").FullName,
                            new Progress<SyncProgressInfo>(),default);
                        Check(reused.ReceivedBytes==0 && reused.ReusedJars==3 && reused.ReusedBytes==receiver.ReceivedBytes,"同一JARの再取得を回避");
                        Console.WriteLine($"{mc} 再利用 {reused.ReusedJars} 件 / 受信 {reused.ReceivedBytes} bytes");
                    }
                    Check(jars.Select(j=>j.File.Id).ToHashSet().SetEquals(["gravestone","codechickenlib","brandonscore"])
                        && jars.Single(j=>j.File.Id=="gravestone").Info.Categories.Contains("便利系") && mods.Count(m=>m.Changed)==3,
                        mc + target + string.Join(" / ",mods.Select(m=>m.ModName + " " + m.Message)));
                }
                using var mirrorHttp = new HttpClient(new MirrorHandler());
                var fallback = new BasicModImportService(new ModrinthService(mirrorHttp));
                var mirror = await fallback.ImportAsync(root.CreateSubdirectory(mc+"-fallback").FullName,mc,loader,["brandonscore"]);
                Check(mirror.Count==2 && mirror.All(x=>x.Changed && x.Source=="maven.covers1624.net"),
                    "作者の Maven を使った実導入 " + string.Join(" / ",mirror.Select(x=>x.Message)));
            }
            string forge = root.CreateSubdirectory("Forge").FullName;
            var palladium = await installer.ImportAsync(forge,"1.20.1","Forge",["mpalladium"],target:ModTarget.Client);
            Check(palladium.Any(x=>x.Changed && x.FileName.StartsWith("Palladium-",StringComparison.OrdinalIgnoreCase)) &&
                palladium.Any(x=>x.Changed && x.FileName=="ToadLib-1.3.5-1.20.1.jar"),
                "Palladium 1.1.6.2 と ToadLib 1.3.5 の組み合わせ");
            var extra = await installer.ImportAsync(forge, "1.20.1", "Forge",
                ["mobtimizations", "All The Leaks", "GPU Memory Leak Fix", "neat"], loaderVersion: "47.4.10");
            if (string.IsNullOrEmpty(ModDistribution.Key))
            {
                Check(extra.Any(x=>x.ModName=="neat" && x.Changed) && extra.Where(x=>x.ModName!="neat").All(
                    x=>x.Source=="" && x.Message.Contains("手動")),"許可確認前の固定URL取得を禁止");
            }
            else
            {
            Check(extra.Any(r => r.Changed && r.FileName == "mobtimizations-forge-1.20.1-1.0.1.jar") &&
                extra.Any(r => r.Changed && r.FileName.StartsWith("coroutil-")) &&
                extra.All(r => r.Changed || r.Status == BasicModImportStatus.AlreadyInstalled),
                "軽量化MOD・Neatと前提MODの導入失敗 " + string.Join(", ", extra.Where(r => !r.Changed).Select(r => r.Message)));
            var scanned = ModHistoryScanner.Scan(forge);
            Check(scanned.Jars.Single(j => j.File.Id == "gpumemleakfix").File.Side == ModSide.ClientOnly &&
                scanned.Jars.Single(j => j.File.Id == "alltheleaks").File.Side == ModSide.Both, "リーク修正の対応先照合");
            }
            foreach (var target in new[] { ModTarget.Server, ModTarget.Client })
            {
                string folder = root.CreateSubdirectory(target.ToString()).FullName;
                var results = await installer.ImportAsync(folder, "1.20.1", "Forge",
                    ["embeddium", "mouse-tweaks", "ferrite-core", "spark"], target: target);
                foreach (var result in results)
                    Console.WriteLine($"  {target.Label()} {result.ModName} {result.Side.Label()} {result.Status} {result.Message}");
                Check(results.Count(r => r.Changed) == (target == ModTarget.Client ? 4 : 2), "導入したファイル数が想定と違います。");
                var scan = ModHistoryScanner.Scan(folder);
                var warnings = await new ModMetadataService().IdentifySidesAsync(scan.Jars);
                Check(warnings.Count == 0 && scan.Jars.All(j => j.File.Side.Allows(target)), "既存JAR検査が不一致");
            }
        }
        finally { root.Delete(true); }
    }

    sealed class CurseHandler : HttpMessageHandler
    {
        public bool Corrupt, ClientOnly, Disabled;
        private byte[] jar = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var uri = request.RequestUri!;
            Check((uri.Host=="api.curseforge.com")==request.Headers.Contains("x-api-key"),"APIキーを外部サイトに送信");
            Task<HttpResponseMessage> Json(object value) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {Content=JsonContent.Create(value)});
            if (uri.Host=="api.modrinth.com")
                return uri.AbsolutePath.EndsWith("search") ? Json(new {hits=Array.Empty<object>()}) : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (uri.Host=="edge.forgecdn.net")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content=new ByteArrayContent(jar) });
            if (uri.AbsolutePath.EndsWith("search"))
                return Json(new {data=new[]{new {id=99,gameId=432,classId=6,name="Demo Lib",slug="demo-lib",allowModDistribution=!Disabled,isAvailable=true}}});
            using var ms = new MemoryStream();
            using (var zip=new ZipArchive(ms,ZipArchiveMode.Create,true))
            using (var writer=new StreamWriter(zip.CreateEntry("META-INF/mods.toml").Open()))
                writer.Write($"clientSideOnly={ClientOnly.ToString().ToLowerInvariant()}\n[[mods]]\nmodId='demolib'\nversion='2.1.0'");
            jar = ms.ToArray();
            return Json(new {data=new[]{new {modId=99,releaseType=1,isAvailable=true,gameVersions=new[]{"1.20.1","Forge"},
                downloadUrl="https://edge.forgecdn.net/files/1/99/demo-lib.jar",fileName="demo-lib.jar",
                hashes=new[]{new {algo=1,value=Corrupt ? new string('0',40) : Convert.ToHexString(SHA1.HashData(jar))}}}}});
        }
    }

    public static async Task CurseAsync()
    {
        var temp=Directory.CreateTempSubdirectory("CraftSources-");
        try
        {
            var handler=new CurseHandler();
            using var http=new HttpClient(handler);
            var importer=new BasicModImportService(new ModrinthService(http)) {
                PreserveExisting=true,CurseForge=new(new ModMetadataService(http),"mock") };
            importer.DependencyIds.Add("demolib");
            importer.RequireRange("demolib","[2.0,3.0)","1.20.1");
            async Task<BasicModImportResult> Test(string dir) =>
                (await importer.ImportAsync(temp.CreateSubdirectory(dir).FullName,"1.20.1","Forge",["demolib"],target:ModTarget.Server)).Single();
            var pass=await Test("pass");
            Check(pass.Changed && pass.Source=="edge.forgecdn.net","自動検索 " + pass.Message);
            handler.Corrupt=true;
            Check((await Test("corrupt")).Status==BasicModImportStatus.Failed,"不正な配布ファイルの拒否");
            handler.Corrupt=false;
            handler.ClientOnly=true;
            Check(!(await Test("side")).Changed,"クライアント専用を拒否");
            handler.ClientOnly=false;
            handler.Disabled=true;
            Check(!(await Test("disabled")).Changed,"配布不可のファイルを拒否");
            handler.Disabled=false;
            importer.RequireRange("demolib","[3.0,)","1.20.1");
            Check(!(await Test("version")).Changed && temp.GetFiles("*",SearchOption.AllDirectories).Length==1,"必須版違いと一時ファイル");
        }
        finally { temp.Delete(true); }
    }

    sealed class MirrorHandler : HttpClientHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.modrinth.com") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (uri.Host == "edge.forgecdn.net" && uri.AbsolutePath.Contains("CodeChickenLib"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content=new StringContent("bad digest") });
            return base.SendAsync(request,token);
        }
    }

    sealed class Mock : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;
        readonly Dictionary<string,byte[]> jars = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var uri = request.RequestUri!;
            HttpResponseMessage Json(object obj) => new(HttpStatusCode.OK) { Content = JsonContent.Create(obj) };
            if (Fail) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (uri.Host == "api.mymemory.translated.net")
                return Task.FromResult(Json(new { responseStatus = 200, responseData = new { translatedText = "改良した作業台です。" } }));
            if (uri.Host == "cdn.modrinth.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jars[uri.AbsolutePath]) });
            string id = uri.Segments[3].TrimEnd('/');
            string env = id switch
            {
                "clientmod" => "client_only", "servermod" => "dedicated_server_only", "mystery" => "unknown", _ => "client_or_server"
            };
            if (!uri.AbsolutePath.EndsWith("/version"))
                return Task.FromResult(Json(new { id, slug = id == "alias" ? "distanthorizons" : id, title = id, project_type = "mod", environment = new[] { env } }));
            var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(zip.CreateEntry("fabric.mod.json").Open()))
                writer.Write(JsonSerializer.Serialize(new { id = id == "renamed" ? "distanthorizons" : id, version = "1.0", environment = id == "localclient" ? "client" : "*" }));
            var bytes = jars["/" + id] = ms.ToArray();
            if (id == "9nfaJPtX")
                return Task.FromResult(Json(new[] {"2.5.0","1.1.0"}.Select(version=>new {
                    id = "iron-" + version, version_number = "1.20.1-" + version, game_versions = new[]{"1.20.1"},
                    loaders = new[]{"forge"}, environment = env, version_type="release",
                    date_published = version.StartsWith('2') ? "2026-06-01T00:00:00Z" : "2026-01-01T00:00:00Z",
                    files = new[]{ new {filename = $"irons_lib-1.20.1-{version}.jar", url = "https://cdn.modrinth.com/" + id,
                        hashes = new { sha512 = Convert.ToHexString(SHA512.HashData(bytes)) } } }
                })));
            var files = new[] { new { filename = id + ".jar", url = "https://cdn.modrinth.com/" + id,
                hashes = new { sha512 = id == "badsha" ? new string('0',128) : Convert.ToHexString(SHA512.HashData(bytes)) } } };
            string[] deps = id switch { "both" => ["lib"], "baddep" => ["clientmod"], "dependsdh" => ["uCdwusMi"], _ => [] };
            return Task.FromResult(Json(new[] { new { id = id + "1", game_versions = new[] { id == "mismatch" ? "1.21.1" : "1.20.1" },
                loaders = new[] { "fabric" }, environment = env, version_type = "release", files,
                dependencies = deps.Select(p => new { project_id = p, dependency_type = "required" }) } }));
        }
    }
}
