using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;

if (args is ["-Xms16G", .., "nogui"])
{
    var properties = BuildRuntime.ReadProperties(Environment.CurrentDirectory);
    if (properties["server-ip"] != "127.0.0.1" || properties["level-name"] != "craftsync-test" ||
        properties["enable-rcon"] != "false" || properties.ContainsKey("rcon.password") ||
        Directory.Exists("custom-world") || !File.Exists("mods/sample.jar")) return 2;
    Directory.CreateDirectory("logs");
    Console.WriteLine("Done (0.8s)! For help, type help");
    if (Console.ReadLine() != "stop") return 3;
    File.WriteAllText("logs/latest.log","stopped");
    return 0;
}

var tests = new List<(string Name, Func<Task> Run)>
{
    ("運用ツールの依存関係・JAR検査・世代保管・参加準備", OperationsTests.Revisions),
    ("ダッシュボード統計・クラッシュ通知・署名検証", OperationsTests.Monitor),
    ("プレイ記録・おすすめ・日本語パック・解決履歴",OperationsTests.History),
    ("クラッシュ診断・latest.log・個人情報保護・容量制限",CrashReportTests.Capture),
    ("マルチサーバーの登録と変更、一覧保護",ServerListTests.RunAsync),
    ("パック名と保存先", TestPackPathsAsync),
    ("構築画面", BuildTests.ViewAsync),
    ("一時サーバーの隔離・自動停止・ログ保持", BuildTests.ServerTrialAsync),
    ("パック構築・復元・同期・禁止MOD", BuildTests.RunAsync),
    ("互換性判定と振り分け", BuildTests.CompatibilityAsync),
    ("Forge の必須MODの不足とバージョン範囲", BuildTests.ForgeDependencyAsync),
    ("一時的な通信エラーの再試行と中止", BuildTests.RetryAsync),
    ("CurseForgeの前提検索・版・配布許可・ハッシュ確認", ModTargetTests.CurseAsync),
    ("クライアントのクラッシュレポートなしの異常終了", BuildTests.ClientBootstrapAsync),
    ("公式ランチャーの旧テスト構成を検出し再登録", BuildTests.TrialProfileAsync),
    ("ダッシュボードの追加と差分更新", BuildTests.DashboardAsync),
    ("manifest検証", TestManifestValidationAsync),
    ("ホスト署名・改ざん拒否・リプレイ拒否", TestManifestTrustAsync),
    ("Javaとローダーの検証失敗時に導入を拒否", TestInstallerIntegrityAsync),
    ("配布権限・手動取り込み・別パック再利用・再接続", DistributionTests.RunAsync),
    ("バージョン情報", TestVersionInformationAsync),
    ("MODプレイ記録・取り込み・比較・復元", ModHistoryTests.RunAsync),
    ("MODプレイ記録・外部照合", ModHistoryTests.LookupAsync),
    ("説明の自動翻訳とキャッシュ", ModTargetTests.TranslationAsync),
    ("MODの導入先判定・必須依存・誤配置防止", ModTargetTests.TargetsAsync),
    ("Hamachi/Porthole接続方式", TestHostConnectionModesAsync),
    ("サーバー状況URLの解決", TestStatusDashboardUrlAsync),
    ("ローダーID", TestLoaderVersionIdAsync),
    ("工程ごとの実測進捗", TestProgressAsync),
    ("同期コミットのロールバック", TestSyncCommitRollbackAsync),
    ("Ping EOF", TestPingEofAsync),
    ("Error report display", TestClientReportFormattingAsync),
    ("Fast download row retention", TestFastDownloadRowRetentionAsync),
    ("Client display name", TestClientDisplayNameAsync),
    ("Config initial-only sync policy", TestConfigSyncPolicyAsync),
    ("Sync pause and resume", TestSyncPauseAndResumeAsync),
    ("Working manifest refresh", TestWorkingManifestRefreshAsync),
    ("軽量化Modのjar名判定と旧版本退避", TestBasicModImportAsync),
    ("軽量化Mod設定の初期値", TestBasicModSettingsAsync),
    ("共有コードの作成と貼り付け読み取り", TestPackShareCodeAsync)
};
if (args.Contains("--network", StringComparer.OrdinalIgnoreCase))
{
    tests.Add(("未プレイMODを検索",OperationsTests.Live));
    tests.Add(("NeoForge公式Maven", TestNeoForgeMavenAsync));
    tests.Add(("Adoptiumの配布情報と3種類のローダーの照合", TestJavaDownloadApiAsync));
    tests.Add(("軽量化Mod導入", TestModrinthImportAsync));
    tests.Add(("サーバー・クライアント別の実導入", ModTargetTests.NetworkAsync));
    tests.Add(("Draconic EvolutionとMekanism構成の前提解決・再試行", BuildTests.DependenciesAsync));
}
if (args.Contains("--java-install", StringComparer.OrdinalIgnoreCase))
    tests.Add(("Java 21実導入", TestJavaInstallationAsync));
if (args.Contains("--builder-network", StringComparer.OrdinalIgnoreCase))
    tests.Add(("サーバー用インストーラーと互換性MOD", BuildTests.NetworkAsync));
if (args.Contains("--catalog", StringComparer.OrdinalIgnoreCase))
    tests.Add(("全候補の導入検査", ModTargetTests.CatalogAsync));
if (args.Contains("--host-http", StringComparer.OrdinalIgnoreCase))
    tests.Add(("Host HTTP endpoints", TestHostHttpEndpointsAsync));

int failed = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"[PASS] {test.Name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"[FAIL] {test.Name}: {ex}");
    }
}

Console.WriteLine($"{tests.Count - failed}/{tests.Count} tests passed.");
return failed == 0 ? 0 : 1;

static Task TestPackPathsAsync()
{
    Assert(PackPathService.IsValidPackName("身内 Pack 1"),"通常の日本語パック名を受理できません。");
    foreach (string invalid in new[] { "..", "../pack", @"C:\Temp", @"\\server\share", "CON", "pack." })
        Assert(!PackPathService.IsValidPackName(invalid), $"不正なパック名を受理しました: {invalid}");

    string root = Path.Combine(Path.GetTempPath(), "CraftSyncSmoke", "ClientInstances");
    string folder = PackPathService.GetPackFolder(root, "TestPack");
    Assert(Path.GetDirectoryName(folder) == Path.GetFullPath(root),"保存先がClientInstances直下ではありません。");
    AssertThrows<InvalidDataException>(() => PackPathService.GetPackFolder(root, ".."));
    return Task.CompletedTask;
}

static Task TestManifestValidationAsync()
{
    var valid = new ModpackManifest
    {
        AllocatedMemoryGb = 4,
        InitialSyncOnlyPatterns = PackSyncPolicy.DefaultInitialSyncOnlyPatterns.ToList(),
        Files = new List<FileEntry>
        {
            new() { Path = "mods/example.jar", Size = 123, Hash = new string('a', 64) },
            new() { Path = "config/example.json", Size = 10, Hash = new string('0', 64) },
            new() { Path = "options.txt", Size = 10, Hash = new string('1', 64) },
            new() { Path = "servers.dat", Size = 20, Hash = new string('f', 64) }
        }
    };
    SyncClient.ValidateManifest(valid);

    AssertManifestRejected("../outside.txt", new string('a', 64));
    AssertManifestRejected("/mods/rooted.jar", new string('a', 64));
    AssertManifestRejected("mods/../config/example.json", new string('a', 64));
    AssertManifestRejected("saves/world/level.dat", new string('a', 64));
    AssertManifestRejected("mods/example.jar", "not-a-hash");
    AssertManifestRejected("mods/example.jar", "");
    AssertManifestRejected("mods/example.jar:stream",new string('a',64));
    AssertManifestRejected("mods/com1.jar",new string('a',64));
    AssertManifestRejected("mods/example.jar.",new string('a',64));
    AssertManifestRejected("config/.env",new string('a',64));
    AssertManifestRejected("config/secrets/api.json",new string('a',64));

    valid.Files.Add(new FileEntry { Path = "MODS/EXAMPLE.JAR", Size = 123, Hash = new string('a', 64) });
    AssertThrows<InvalidDataException>(() => SyncClient.ValidateManifest(valid));
    return Task.CompletedTask;
}

static Task TestBasicModImportAsync()
{
    // jar名からMod識別子と版本を分割する(同一modの別版本だけを入替対象にするための判定)。
    Assert(ModJarIdentity.GetStem("sodium-fabric-0.5.13+mc1.20.1.jar") == "sodium-fabric",
        $"Mod識別子を正しく分割できません: {ModJarIdentity.GetStem("sodium-fabric-0.5.13+mc1.20.1.jar")}");
    Assert(ModJarIdentity.GetStem("sodium-fabric-mc1.20.1-0.5.3.jar") == "sodium-fabric",
        $"Minecraft版本付きのファイル名を分割できません: {ModJarIdentity.GetStem("sodium-fabric-mc1.20.1-0.5.3.jar")}");

    Assert(ModJarIdentity.BelongsToMod("sodium-0.4.2.jar", "sodium"), "同一modの旧jarを別modと判定しました。");
    Assert(ModJarIdentity.BelongsToMod("sodium-neoforge-0.5.13.jar", "Sodium"), "表示名での同一mod判定に失敗しました。");
    Assert(ModJarIdentity.BelongsToMod("fabric-api-0.92.2+1.20.1.jar", "Fabric API"), "Fabric APIの同一mod判定に失敗しました。");
    Assert(!ModJarIdentity.BelongsToMod("sodium-extra-0.5.4+mc1.20.1.jar", "sodium"), "別mod(sodium-extra)をsodiumの入替対象と判定しました。");
    Assert(!ModJarIdentity.BelongsToMod("lithium-0.11.1.jar", "sodium"), "無関係なmodを入替対象と判定しました。");

    // 最適版本は release を最優先、その後は公開日・ダウンロード数順。
    var fileA = new ModrinthService.ModVersionFile("sodium-fabric-0.5.13+mc1.20.1.jar", "https://cdn.modrinth.com/a.jar", 100, "");
    var fileB = new ModrinthService.ModVersionFile("sodium-fabric-0.6.0-beta.5.jar", "https://cdn.modrinth.com/b.jar", 100, "");
    var release = new ModrinthService.ModVersion("rel", "0.5.13", "release", new DateTime(2025, 3, 3, 0, 0, 0, DateTimeKind.Utc), 100, fileA);
    var beta = new ModrinthService.ModVersion("beta", "0.6.0-beta.5", "beta", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 9999, fileB);
    var olderRelease = new ModrinthService.ModVersion("old", "0.5.11", "release", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), 5000, fileA);

    ModrinthService.ModVersion? best = ModrinthService.SelectBestVersion(new[] { beta, olderRelease, release });
    Assert(best?.VersionId == "rel", $"releaseを優先できていません: {best?.VersionId}");
    Assert(ModrinthService.SelectBestVersion(new[] { olderRelease, release })?.VersionId == "rel", "新しいreleaseを選べていません。");
    Assert(ModrinthService.SelectBestVersion(Array.Empty<ModrinthService.ModVersion>()) == null,"版本なしのときにnullを返していません。");
    Assert(ModrinthService.ToModrinthLoader("NeoForge") == "neoforge", "NeoForgeのローダー語が変換できません。");
    AssertThrows<NotSupportedException>(() => ModrinthService.ToModrinthLoader("Optifine"));

    // 旧版本の退避: 同一modのjarだけ移動し、別mod・退避フォルダは配信対象外のまま。
    string root = Path.Combine(Path.GetTempPath(), $"CraftSyncBasicMod-{Guid.NewGuid():N}");
    string mods = Path.Combine(root, "mods");
    Directory.CreateDirectory(mods);
    try
    {
        foreach (string name in new[]
        {
            "sodium-fabric-mc1.20.1-0.5.3.jar",
            "sodium-fabric-0.5.11+mc1.20.1.jar",
            "sodium-extra-0.5.4+mc1.20.1.jar",
            "lithium-0.11.1.jar"
        })
            File.WriteAllText(Path.Combine(mods, name), "dummy");

        List<string> moved = BasicModImportService.ArchiveStaleModFiles(
            root,
            mods,
            "sodium",
            "sodium-fabric-0.5.13+mc1.20.1.jar",
            new DateTime(2026, 1, 2, 3, 4, 5));

        Assert(moved.Count == 2, $"退避対象が一致しません: {string.Join(", ", moved)}");
        Assert(File.Exists(Path.Combine(mods, "sodium-extra-0.5.4+mc1.20.1.jar")), "別modを退避しました。");
        Assert(File.Exists(Path.Combine(mods, "lithium-0.11.1.jar")), "無関係なmodを退避しました。");
        Assert(!File.Exists(Path.Combine(mods, "sodium-fabric-mc1.20.1-0.5.3.jar")), "旧版本がmodsに残っています。");
        Assert(File.Exists(Path.Combine(root, ".craftsync", "replaced-mods", "20260102-030405", "sodium-fabric-mc1.20.1-0.5.3.jar")),
            "退避フォルダへ移動していません。");

        var manifest = new ModpackManifest
        {
            AllocatedMemoryGb = 4,
            Files = new List<FileEntry>
            {
                new() { Path = "mods/sodium-fabric-0.5.13+mc1.20.1.jar", Size = 5, Hash = new string('a', 64) }
            }
        };
        Assert(!PackSyncPolicy.IsManagedPath(".craftsync/replaced-mods/20260102-030405/sodium-fabric-mc1.20.1-0.5.3.jar", manifest),
            "退避フォルダがクライアントへ配信される対象になっています。");
    }
    finally
    {
        try { Directory.Delete(root, true); } catch { }
    }
    return Task.CompletedTask;
}

static Task TestBasicModSettingsAsync()
{
    var settings = new AppSettings();
    Assert(settings.BasicModInstallations is not null && settings.BasicModInstallations.Count == 0,
        "軽量化Modの初期登録は空でなければなりません。");
    Assert(settings.AutoImportBasicModsOnPackUpdate, "パック更新時の自動導入は初期値がONでなければなりません。");

    var entry = new BasicModEntry { ModName = "sodium", Enabled = false };
    Assert(entry.ModName == "sodium" && !entry.Enabled, "軽量化Modの個別ON/OFFを保持できません。");
    return Task.CompletedTask;
}

static async Task TestModrinthImportAsync()
{
    var service = new ModrinthService();
    ModrinthService.ModProject? sodium = await service.FindProjectAsync("sodium");
    Assert(sodium != null, "Modrinthでsodiumを検索できません。");
    Assert(sodium!.Slug == "sodium", $"検索結果のslugが一致しません: {sodium!.Slug}");

    List<ModrinthService.ModVersion> fabricVersions = await service.GetVersionsAsync(sodium!.ProjectId, "1.20.1", "Fabric");
    ModrinthService.ModVersion? best = ModrinthService.SelectBestVersion(fabricVersions);
    Assert(best != null, "Minecraft 1.20.1 / Fabric向けのsodiumを取得できません。");
    Assert(best!.VersionType == "release", $"release以外の版本を選びました: {best!.VersionType}");
    Assert(ModJarIdentity.BelongsToMod(best!.File.FileName, sodium!.Slug),
        $"選んだjarが同一mod判定に一致しません: {best!.File.FileName}");

    ModrinthService.ModProject? embeddium = await service.FindProjectAsync("Embeddium");
    Assert(embeddium != null,"ModrinthでEmbeddiumを検索できません。");
    List<ModrinthService.ModVersion> forgeVersions = await service.GetVersionsAsync(embeddium!.ProjectId, "1.20.1", "Forge");
    Assert(forgeVersions.Count > 0,"Forge 1.20.1向けのEmbeddiumを取得できません。");

    // ホストでの実導入: 旧版本jarが置き換わり、SHA512検証済みでmodsに配置される。
    string root = Path.Combine(Path.GetTempPath(), $"CraftSyncModrinth-{Guid.NewGuid():N}");
    string mods = Path.Combine(root, "mods");
    Directory.CreateDirectory(mods);
    try
    {
        await File.WriteAllTextAsync(Path.Combine(mods, "sodium-fabric-mc1.20.1-0.5.3.jar"), "stale-placeholder");
        List<BasicModImportResult> results = await new BasicModImportService(service).ImportAsync(
            root, "1.20.1", "Fabric", new[] { "sodium", "在しません-xyz" });

        Assert(results.Count == 2, $"導入結果が2件になりません: {results.Count}");
        BasicModImportResult sodiumResult = results[0];
        Assert(sodiumResult.Status is BasicModImportStatus.Added or BasicModImportStatus.Replaced,
            $"sodiumの導入に失敗しました: {sodiumResult.Status} / {sodiumResult.Message}");
        Assert(File.Exists(Path.Combine(mods, sodiumResult.FileName)), "modsへjarが配置されていません。");
        Assert(new FileInfo(Path.Combine(mods, sodiumResult.FileName)).Length > 100_000, "小さすぎます(中身未検証?)。");
        Assert(!File.Exists(Path.Combine(mods, "sodium-fabric-mc1.20.1-0.5.3.jar")), "旧版本がmodsに残っています。");
        Assert(results[1].Status == BasicModImportStatus.NotFound, "存在しないmodの判定が失敗になっていません。");
    }
    finally
    {
        try { Directory.Delete(root, true); } catch { }
    }
}

static Task TestVersionInformationAsync()
{
    // 版本は csproj の InformationalVersion から導出されるため、固定値と比較しない。
    Assert(
        Version.TryParse(AppUpdater.CurrentAppVersion, out Version? parsed) && parsed is not null,
        $"アプリバージョンが版本として解析できません: ");
    return Task.CompletedTask;
}

static Task TestHostConnectionModesAsync()
{
    Assert(
        HostConnectionService.NormalizeUrl("25.123.45.6:9123") == "http://25.123.45.6:9123",
        "HamachiのスキームなしURLを正規化できませんでした。");
    Assert(
        HostConnectionService.IsHamachiUrl("http://25.123.45.6:9123"),
        "25.x.x.xをHamachi URLとして判定できませんでした。");
    Assert(
        !HostConnectionService.IsHamachiUrl("http://192.168.1.10:9123"),
        "通常のプライベートIPをHamachi URLとして誤判定しました。");
    Assert(
        HostConnectionService.NormalizeMode("Porthole", "http://25.123.45.6:9123") == HostConnectionService.HamachiMode,
        "既存のHamachi URLから接続方式を移行できませんでした。");
    Assert(
        HostConnectionService.GetDiagnosticLabel(HostConnectionService.PortholeMode) == "Porthole" &&
        HostConnectionService.GetDiagnosticLabel(HostConnectionService.HamachiMode) == "Hamachi",
        "接続方式の診断ラベルが一致しません。");
    return Task.CompletedTask;
}

static Task TestStatusDashboardUrlAsync()
{
    // 空欄は接続先URLのホスト部だけを使ってダッシュボードのポートに置き換える。
    StatusDashboardTarget hamachi = StatusDashboardService.Resolve(null, "http://25.123.45.6:9123");
    Assert(hamachi.Error == null && hamachi.Url == "http://25.123.45.6:9080",
        $"Hamachiの接続先からサーバー状況のURLが作れません: {hamachi.Url} / {hamachi.Error}");
    Assert(hamachi.IsAuto && !hamachi.IsLoopback, "Hamachi由来のURLの判定が正しくありません。");

    StatusDashboardTarget noScheme = StatusDashboardService.Resolve(null, "25.123.45.6:9123");
    Assert(noScheme.Error == null && noScheme.Url == "http://25.123.45.6:9080",
        $"スキームなしの接続先からサーバー状況のURLが作れません: {noScheme.Url} / {noScheme.Error}");

    // Porthole(参加側のlocalhost)は localhost:9080 になり、ポート共有が必要だと分かる。
    StatusDashboardTarget porthole = StatusDashboardService.Resolve(null, "http://localhost:9123");
    Assert(porthole.Error == null && porthole.Url == "http://localhost:9080" && porthole.IsLoopback,
        $"Porthole側のURLが正しくありません: {porthole.Url} / {porthole.Error}");
    Assert(porthole.Note.Contains("9080", StringComparison.Ordinal), "Porthole側の断りがURLを含んでいません。");

    // 直指定は書いたポートを守る。ポートを書かなければ既定ポートになる。
    StatusDashboardTarget explicitPort = StatusDashboardService.Resolve("http://25.123.45.6:9", null);
    Assert(explicitPort.Error == null && explicitPort.Url == "http://25.123.45.6:9" && !explicitPort.IsAuto,
        $"直指定のポートが守られません: {explicitPort.Url} / {explicitPort.Error}");
    StatusDashboardTarget bareExplicit = StatusDashboardService.Resolve("25.123.45.6", null);
    Assert(bareExplicit.Error == null && bareExplicit.Url == "http://25.123.45.6:9080",
        $"ポートを書かない直指定が既定ポートになりません: {bareExplicit.Url} / {bareExplicit.Error}");

    Assert(DashboardUrl.MigrateSavedUrl("127.0.0.1:8080") == "http://127.0.0.1:9080", "旧ポート移行失敗");
    Assert(DashboardUrl.MigrateSavedUrl("http://test:9199") == "http://test:9199", "独自ポートが変更されました。");
    Assert(StatusDashboardService.Resolve(null, "http://[::1]:9123").Url == "http://[::1]:9080", "IPv6 URL が不正です。");
    Assert(StatusDashboardService.Resolve("https://example.test:443/status", null).Url == "https://example.test/status",
        "明示された標準ポートかパスが失われました。");
    Assert(!StatusDashboardService.Resolve("file:///C:/test", null).CanOpen, "HTTP以外のURLを許可しています。");

    // 読めない入力は理由を1文で返す(壊れたURLを開かない)。
    StatusDashboardTarget badExplicit = StatusDashboardService.Resolve("not a url", "http://25.123.45.6:9123");
    Assert(badExplicit.Error != null && !badExplicit.CanOpen, "読めない直指定を通しています。");
    StatusDashboardTarget badHost = StatusDashboardService.Resolve(null, "not a url");
    Assert(badHost.Error != null && !badHost.CanOpen, "読めない接続先を通しています。");

    // 設定の初期値は空(= 接続先から自動)。
    Assert(string.IsNullOrWhiteSpace(new AppSettings().StatusDashboardUrl),
        "サーバー状況URLの初期値が空ではありません。");
    return Task.CompletedTask;
}

static Task TestLoaderVersionIdAsync()
{
    var launcher = new LauncherService();
    string actual = launcher.GetActualVersionId("fabric-0.15.11-beta.1", "1.20.1");
    Assert(actual == "fabric-loader-0.15.11-beta.1-1.20.1", $"ローダー版が途中で切れています: {actual}");
    Assert(launcher.GetActualVersionId("neoforge-21.1.209-beta", "1.21.1") == "neoforge-21.1.209-beta",
        "NeoForgeのランチャーIDが正しくありません。");
    Assert(launcher.GetActualVersionId("neoforge-47.1.106", "1.20.1") == "1.20.1-forge-47.1.106",
        "NeoForge 1.20.1の旧ランチャーIDが正しくありません。");
    Assert(LoaderVersionService.GetNeoForgeVersionPrefix("1.20.4") == "20.4.",
        "NeoForge 1.20.4のバージョン接頭辞が正しくありません。");
    Assert(LoaderVersionService.GetNeoForgeVersionPrefix("1.21.1") == "21.1.",
        "NeoForge 1.21.1のバージョン接頭辞が正しくありません。");
    Assert(LoaderVersionService.GetNeoForgeVersionPrefix("26.1") == "26.1.0.",
        "NeoForge 26.1のバージョン接頭辞が正しくありません。");
    Assert(LoaderInstallerService.GetNeoForgeInstallerUrl("1.21.1", "21.1.209") ==
        "https://maven.neoforged.net/releases/net/neoforged/neoforge/21.1.209/neoforge-21.1.209-installer.jar",
        "NeoForgeのインストーラーURLが正しくありません。");
    Assert(LoaderInstallerService.GetNeoForgeInstallerUrl("1.20.1", "47.1.106") ==
        "https://maven.neoforged.net/releases/net/neoforged/forge/1.20.1-47.1.106/forge-1.20.1-47.1.106-installer.jar",
        "NeoForge 1.20.1の旧インストーラーURLが正しくありません。");
    var versions = new List<string> { "21.1.9", "21.1.100", "21.1.100-beta" };
    versions.Sort(LoaderVersionService.CompareLoaderVersionsDescending);
    Assert(versions.SequenceEqual(new[] { "21.1.100", "21.1.100-beta", "21.1.9" }),
        $"NeoForgeバージョンの並び順が正しくありません: {string.Join(", ", versions)}");
    return Task.CompletedTask;
}

static Task TestClientReportFormattingAsync()
{
    var exception = new HttpRequestException(
        "Not Found",
        null,
        HttpStatusCode.NotFound);
    string details = ClientReportService.BuildDetailedError(
        "Java環境の取得に失敗しました。",
        exception,
        "http://localhost:9123",
        "TestClient",
        "TestPack");

    Assert(details.Contains("【何が起きたか】", StringComparison.Ordinal), "エラー概要の表示がありません。");
    Assert(details.Contains("HTTP 404", StringComparison.Ordinal), "HTTP 404の原因説明がありません。");
    Assert(details.Contains("環境の取得に失敗しました。", StringComparison.Ordinal),"操作内容がありません。");
    Assert(details.Contains(exception.ToString(), StringComparison.Ordinal),"技術情報が省略されています。");

    var payload = new ClientReportPayload
    {
        ReportType = "Error",
        ClientId = "client-1",
        ClientName = "CLIENT-PC",
        LauncherVersion = AppUpdater.CurrentAppVersion,
        PackName = "TestPack",
        Summary = "Java環境の取得に失敗しました。",
        Log = details
    };
    var receipt = new ReportReceipt
    {
        ReportId = "report-1",
        HostName = "HOST-PC",
        HostIp = "192.0.2.10",
        ReceivedAtUtc = DateTime.UtcNow
    };
    string receiptText = ClientReportService.FormatReceipt(receipt, payload);

    Assert(receiptText.Contains("HOST-PC", StringComparison.Ordinal), "送信先ホストPC名がありません。");
    Assert(receiptText.Contains("192.0.2.10", StringComparison.Ordinal), "送信先のIPがありません。");
    Assert(receiptText.Contains("CLIENT-PC", StringComparison.Ordinal), "送信元クライアントPC名がありません。");
    Assert(receiptText.Contains("client-1", StringComparison.Ordinal), "送信側のクライアントIDがありません。");
    Assert(receiptText.Contains(details, StringComparison.Ordinal),"実際の送信内容がありません。");
    return Task.CompletedTask;
}

static Task TestFastDownloadRowRetentionAsync()
{
    DateTime firstSeen = DateTime.UtcNow;
    DateTime completed = firstSeen.AddMilliseconds(20);

    Assert(
        !DownloadRowRetentionPolicy.ShouldRemove(
            true,
            firstSeen,
            completed,
            completed,
            completed.AddMilliseconds(100)),
        "高速で完了した転送行が最初の描画前に削除されます。");
    Assert(
        !DownloadRowRetentionPolicy.ShouldRemove(
            true,
            firstSeen,
            completed,
            completed,
            firstSeen.AddMilliseconds(2999)),
        "転送行が最低表示時間より前に削除されます。");
    Assert(
        DownloadRowRetentionPolicy.ShouldRemove(
            true,
            firstSeen,
            completed,
            completed,
            completed.AddSeconds(3)),
                "最低表示時間を過ぎた完了行が削除対象になりません。");

    return Task.CompletedTask;
}

static Task TestClientDisplayNameAsync()
{
    var known = new KnownClientRecord
    {
        ClientId = "client-1",
        ReportedName = "DESKTOP-TEST"
    };
    Assert(known.EffectiveDisplayName == "DESKTOP-TEST",
        "The reported PC name was not used as the default display name.");

    known.CustomDisplayName = "Alice";
    Assert(known.EffectiveDisplayName == "Alice",
        "The host-defined client display name was not preferred.");

    known.CustomDisplayName = string.Empty;
    Assert(known.EffectiveDisplayName == "DESKTOP-TEST",
        "Resetting the host-defined name did not restore the PC name.");

    var download = new IKsCraftSyncLauncher.ActiveDownload
    {
        ClientName = "DESKTOP-TEST",
        ClientIp = "127.0.0.1"
    };
    Assert(download.ClientDisplay == "DESKTOP-TEST",
        "The host download list still exposes the Porthole loopback address.");
    return Task.CompletedTask;
}

static async Task TestConfigSyncPolicyAsync()
{
    var manifest = new ModpackManifest
    {
        AllocatedMemoryGb = 4,
        InitialSyncOnlyPatterns = PackSyncPolicy.DefaultInitialSyncOnlyPatterns.ToList(),
        Files = new List<FileEntry>
        {
            new() { Path = "mods/keep.jar", Size = 4, Hash = new string('a', 64) },
            new() { Path = "config/mineall-common.toml", Size = 4, Hash = new string('b', 64) },
            new() { Path = "config/sodium-options.json", Size = 8, Hash = new string('c', 64) },
            new() { Path = "options.txt", Size = 10, Hash = new string('d', 64) }
        }
    };

    Assert(!PackSyncPolicy.IsInitialSyncOnly(
        "config/mineall-common.toml",
        manifest), "MineAll設定が初回限定として扱われました。");
    Assert(PackSyncPolicy.IsInitialSyncOnly(
        "config/sodium-options.json",
        manifest),"グラフィック設定が初回限定になりません。");
    Assert(PackSyncPolicy.IsInitialSyncOnly(
        "options.txt",
        manifest),"ゲーム内設定を含むoptions.txtが初回限定になりません。");
    Assert(PackSyncPolicy.NormalizeInitialSyncOnlyPatterns(new[] { "config/**" }).Count == 0,
        "Config全体を対象にする広すぎるパターンが許可されました。");
    Assert(PackSyncPolicy.IsManagedPath(
        "options.txt",
        manifest),"強制同期でoptions.txtが上書きされました。");
    Assert(PackSyncPolicy.GetFilesForSync(manifest, true).Count() == 4,
        "初回導入で全設定が同期対象になりません。");
    var updatePaths = PackSyncPolicy.GetFilesForSync(manifest, false)
        .Select(file => file.Path)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    Assert(updatePaths.Contains("config/mineall-common.toml"),
        "更新時にMineAll設定が同期対象になりません。");
    Assert(!updatePaths.Contains("config/sodium-options.json") &&
           !updatePaths.Contains("options.txt"),
        "更新時に初回限定設定が同期対象になりました。");
    SyncClient.ValidateManifest(manifest);

    string root = Path.Combine(Path.GetTempPath(), $"CraftSyncPartial-{Guid.NewGuid():N}");
    try
    {
        Directory.CreateDirectory(Path.Combine(root, "mods"));
        Directory.CreateDirectory(Path.Combine(root, "config"));
        await File.WriteAllTextAsync(Path.Combine(root, "mods", "keep.jar"), "keep");
        await File.WriteAllTextAsync(Path.Combine(root, "mods", "remove.jar"), "remove");
        await File.WriteAllTextAsync(Path.Combine(root, "config", "mineall-old.toml"), "old");
        await File.WriteAllTextAsync(Path.Combine(root, "config", "sodium-options.json"), "graphics");
        await File.WriteAllTextAsync(Path.Combine(root, "options.txt"), "key_key.forward:key.keyboard.w");

        new SyncClient().CleanupObsoleteFiles(root, manifest);

        Assert(!File.Exists(Path.Combine(root, "mods", "remove.jar")), "不要MODが削除されません。");
        Assert(!File.Exists(Path.Combine(root, "config", "mineall-old.toml")), "不要なMineAll設定が削除されません。");
        Assert(File.Exists(Path.Combine(root, "config", "sodium-options.json")), "初回限定のグラフィック設定が削除されました。");
        Assert(File.Exists(Path.Combine(root, "options.txt")), "キー設定を含むoptions.txtが削除されました。");

        byte[] hostMineAll = "host-mineall"u8.ToArray();
        byte[] hostGraphics = "host-graphics"u8.ToArray();
        byte[] hostOptions = "host-options"u8.ToArray();
        string mineAllPath = Path.Combine(root, "config", "mineall-common.toml");
        string graphicsPath = Path.Combine(root, "config", "sodium-options.json");
        string optionsPath = Path.Combine(root, "options.txt");
        await File.WriteAllTextAsync(mineAllPath, "client-old");
        await File.WriteAllTextAsync(graphicsPath, "user-graphics");
        await File.WriteAllTextAsync(optionsPath, "user-options");
        await File.WriteAllTextAsync(Path.Combine(root, "manifest_local.json"), "{}");
        string stagingConfig = Path.Combine(root, ".craftsync-staging", "config");
        Directory.CreateDirectory(stagingConfig);
        await File.WriteAllBytesAsync(Path.Combine(stagingConfig, "mineall-common.toml"), hostMineAll);
        await File.WriteAllBytesAsync(Path.Combine(stagingConfig, "sodium-options.json"), hostGraphics);
        await File.WriteAllBytesAsync(Path.Combine(root, ".craftsync-staging", "options.txt"), hostOptions);

        var forceManifest = new ModpackManifest
        {
            AllocatedMemoryGb = 4,
            InitialSyncOnlyPatterns = PackSyncPolicy.DefaultInitialSyncOnlyPatterns.ToList(),
            Files = new List<FileEntry>
            {
                new() { Path = "config/mineall-common.toml", Size = hostMineAll.Length, Hash = Sha256(hostMineAll) },
                new() { Path = "config/sodium-options.json", Size = hostGraphics.Length, Hash = Sha256(hostGraphics) },
                new() { Path = "options.txt", Size = hostOptions.Length, Hash = Sha256(hostOptions) }
            }
        };
        await new SyncClient().SyncFilesAsync(
            "http://127.0.0.1:1",
            "SmokePack",
            forceManifest,
            root,
            new Progress<SyncProgressInfo>(_ => { }),
            CancellationToken.None,
            forceManifest.Files.Select(file => file.Path),
            verifyExistingFilesByHash: true);

        Assert(await File.ReadAllTextAsync(mineAllPath) == "host-mineall",
            "強制同期で常時同期configが更新されません。");
        Assert(await File.ReadAllTextAsync(graphicsPath) == "user-graphics",
            "強制同期で初回限定のグラフィック設定が上書きされました。");
        Assert(await File.ReadAllTextAsync(optionsPath) == "user-options",
            "強制同期でoptions.txtが上書きされました。");
    }
    finally
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }
}

static async Task TestSyncPauseAndResumeAsync()
{
    var controller = new SyncPauseController();
    controller.Pause();
    Task waitTask = controller.WaitIfPausedAsync(CancellationToken.None);
    await Task.Delay(100);
    Assert(!waitTask.IsCompleted,"中の同期が待機していません。");
    controller.Resume();
    await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
    Assert(!controller.IsPaused, "再開後も一時停止状態です。");
}

static async Task TestWorkingManifestRefreshAsync()
{
    string root = Path.Combine(Path.GetTempPath(), $"CraftSyncManifest-{Guid.NewGuid():N}");
    string packFolder = Path.Combine(root, "pack");
    Directory.CreateDirectory(Path.Combine(packFolder, "mods"));
    Directory.CreateDirectory(Path.Combine(packFolder, "config"));
    try
    {
        string modPath = Path.Combine(packFolder, "mods", "example.jar");
        string mineAllPath = Path.Combine(packFolder, "config", "mineall-common.toml");
        await File.WriteAllTextAsync(modPath, "working-one");
        await File.WriteAllTextAsync(mineAllPath, "mineall-one");
        await File.WriteAllTextAsync(Path.Combine(packFolder, "config", "sodium-options.json"), "graphics");

        ModpackManifest firstManifest = await new ManifestBuilder().BuildManifestAsync(
            packFolder,
            calculateHash: true,
            PackSyncPolicy.DefaultInitialSyncOnlyPatterns);
        Assert(firstManifest.Files.Any(file => file.Path == "config/mineall-common.toml"),
            "MineAll設定がmanifestに含まれません。");
        Assert(firstManifest.Files.Any(file => file.Path == "config/sodium-options.json"),
            "初回限定のグラフィック設定がmanifestに含まれません。");
        Assert(!PackSyncPolicy.GetFilesForSync(firstManifest, false)
            .Any(file => file.Path == "config/sodium-options.json"),
                "初回限定のグラフィック設定が更新時の同期対象になりました。");
        string firstHash = firstManifest.Files.Single(file => file.Path == "mods/example.jar").Hash;

        await File.WriteAllTextAsync(modPath, "working-two");
        ModpackManifest secondManifest = await new ManifestBuilder().BuildManifestAsync(
            packFolder,
            calculateHash: true,
            PackSyncPolicy.DefaultInitialSyncOnlyPatterns);
        string secondHash = secondManifest.Files.Single(file => file.Path == "mods/example.jar").Hash;
        Assert(firstHash != secondHash, "作業フォルダの変更がmanifestへ反映されません。");
    }
    finally
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }
}

static async Task TestHostHttpEndpointsAsync()
{
    int port;
    var portProbe = new TcpListener(IPAddress.Loopback, 0);
    portProbe.Start();
    port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
    portProbe.Stop();

    string hostUrl = $"http://localhost:{port}";
    string packRoot = Path.Combine(Path.GetTempPath(), $"CraftSyncHttpPack-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(packRoot, "mods"));
    string servedModPath = Path.Combine(packRoot, "mods", "served.dat");
    await File.WriteAllTextAsync(servedModPath, "working-one");
    var sharedPack = new SharedPack
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = "WorkingPack",
        FolderPath = packRoot,
        IsSharing = true,
        PackVersion = 1
    };
    ModpackManifest servedManifest = await new ManifestBuilder().BuildManifestAsync(
        packRoot,
        calculateHash: true,
        sharedPack.InitialSyncOnlyPatterns);
    servedManifest.PackName = sharedPack.Name;
    servedManifest.PackVersion = sharedPack.PackVersion;
    await File.WriteAllTextAsync(
        Path.Combine(packRoot, "manifest_host.json"),
        JsonSerializer.Serialize(servedManifest));

    var settingsService = new SettingsService();
    AppSettings originalSettings = JsonSerializer.Deserialize<AppSettings>(
        JsonSerializer.Serialize(settingsService.LoadSettings()))!;
    AppSettings testSettings = settingsService.LoadSettings();
    testSettings.SharedPacks.RemoveAll(pack =>
        pack.Name.Equals(sharedPack.Name, StringComparison.OrdinalIgnoreCase));
    testSettings.KnownClients.RemoveAll(client =>
        client.ClientId.Equals("smoke-client", StringComparison.OrdinalIgnoreCase));
    testSettings.SharedPacks.Add(sharedPack);
    settingsService.SaveSettings(testSettings);

    var historyStore = new ModHistoryStore(Path.Combine(packRoot, ".craftsync-history"));
    using var fakeApi=new HttpClient(new DistributionTests.Fake());
    var trust = new ManifestTrust(Path.Combine(packRoot, "credentials"));
    trust.Register(hostUrl, trust.HostId());
    await using var server = new HostServer($"{hostUrl}/", settingsService, historyStore)
        { Trust=trust, Distribution=new(new ModMetadataService(fakeApi)),RequestDirectory=packRoot };
    var reportReceived = new TaskCompletionSource<ClientReportEventArgs>(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var progressReceived = new TaskCompletionSource<ClientSyncProgressEventArgs>(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var requestLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
    server.ClientReportReceived += (_, e) => reportReceived.TrySetResult(e);
    server.ClientSyncProgressUpdated += (_, e) => progressReceived.TrySetResult(e);
    server.RequestLogged += (_, e) => requestLogs.Enqueue(e.Message);

    try
    {
        server.Start();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using(var post=new HttpRequestMessage(HttpMethod.Post,hostUrl+"/mod-request"))
        {
            post.Headers.Add("X-CraftSync-Action","request");
            post.Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new Discovery.Request(DateTime.UtcNow,"Test","https://modrinth.com/mod/jei")));
            using var result=await client.SendAsync(post);
            Assert((int)result.StatusCode==201 && Discovery.Read(packRoot).Single().From=="Test","リクエスト受信");
        }
        var history = new ModHistory();
        await File.WriteAllTextAsync(Path.Combine(packRoot,"mods","served.jar"),"history fixture");
        history.Import(ModHistoryScanner.Scan(packRoot));
        File.Delete(Path.Combine(packRoot,"mods","served.jar"));
        ModHistoryStore.Save(historyStore.HostFile, history);
        var synced = await historyStore.FetchAsync(hostUrl);
        Assert(synced.History.Single().Files.Single().Jar == "served.jar", "プレイ記録の取得に失敗しました。");
        Assert(ModHistoryStore.Read(historyStore.ClientFile(hostUrl)).Mods.Count == 1, "記録をキャッシュできません。");
        using var writeResult = await client.PostAsync($"{hostUrl}/mod-history", new StringContent("{}"));
        Assert(writeResult.StatusCode == HttpStatusCode.MethodNotAllowed, "クライアントからの記録変更は拒否します。");
        using HttpResponseMessage statusResponse = await client.GetAsync($"{hostUrl}/mcserver/status");
        statusResponse.EnsureSuccessStatusCode();
        using JsonDocument status = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync());
        Assert(
            status.RootElement.TryGetProperty("HostName", out JsonElement hostName) &&
            !string.IsNullOrWhiteSpace(hostName.GetString()),
            "ホスト状態にPC名がありません。");

        var syncClient = new SyncClient(
            clientId: "smoke-client",
            clientName: "SMOKE-PC") { Trust = trust };
        await syncClient.ReportClientStatusAsync(hostUrl, new ClientStatusReport
        {
            ClientId = "smoke-client",
            ClientName = "SMOKE-PC",
            LauncherVersion = AppUpdater.CurrentAppVersion,
            PackName = "SmokePack",
            PackVersion = 3
        });
        AppSettings registeredSettings = settingsService.LoadSettings();
        KnownClientRecord? registeredClient = registeredSettings.KnownClients
            .SingleOrDefault(client => client.ClientId == "smoke-client");
        Assert(registeredClient?.ReportedName == "SMOKE-PC",
            "The host did not persist the reported PC name.");

        registeredClient!.CustomDisplayName = "Alice";
        settingsService.SaveSettings(registeredSettings);
        await syncClient.ReportClientStatusAsync(hostUrl, new ClientStatusReport
        {
            ClientId = "smoke-client",
            ClientName = "SMOKE-PC",
            LauncherVersion = AppUpdater.CurrentAppVersion,
            PackName = "SmokePack",
            PackVersion = 3
        });
        ConnectedClientInfo connectedClient = server.GetConnectedClients()
            .Single(client => client.ClientId == "smoke-client");
        Assert(connectedClient.ClientName == "Alice",
            "The host-defined name was not applied to the connected client.");

        List<string> packs = await syncClient.GetAvailablePacksAsync(hostUrl);
        Assert(requestLogs.Any(message => message.Contains("[Alice]", StringComparison.Ordinal)),
            "The host communication log did not use the host-defined name.");
        Assert(packs.Contains(sharedPack.Name, StringComparer.OrdinalIgnoreCase),
            "固定リリースなしの共有パックが一覧に表示されません。");
        ModpackManifest? firstServedManifest = await syncClient.GetManifestAsync(
            hostUrl,
            sharedPack.Name,
            throwOnError: true);
        string firstServedHash = firstServedManifest!.Files
            .Single(file => file.Path == "mods/served.dat").Hash;
        string firstServedContent = await client.GetStringAsync(
            $"{hostUrl}/download?pack={Uri.EscapeDataString(sharedPack.Name)}&file=mods%2Fserved.dat");
        Assert(firstServedContent == "working-one",
            "作業フォルダのファイルが直接配信されません。");
        await File.WriteAllTextAsync(Path.Combine(packRoot,"mods","hidden.JAR"),"private");

        await File.WriteAllTextAsync(servedModPath, "working-second-longer");
        sharedPack.PackVersion++;
        servedManifest = await new ManifestBuilder().BuildManifestAsync(
            packRoot,
            calculateHash: true,
            sharedPack.InitialSyncOnlyPatterns);
        servedManifest.PackName = sharedPack.Name;
        servedManifest.PackVersion = sharedPack.PackVersion;
        await File.WriteAllTextAsync(
            Path.Combine(packRoot, "manifest_host.json"),
            JsonSerializer.Serialize(servedManifest));
        ModpackManifest? refreshedManifest = await syncClient.GetManifestAsync(
            hostUrl,
            sharedPack.Name,
            throwOnError: true);
        string refreshedHash = refreshedManifest!.Files
            .Single(file => file.Path == "mods/served.dat").Hash;
        Assert(firstServedHash != refreshedHash,
            "作業manifestの更新が配信APIへ反映されません。");
        string refreshedContent = await client.GetStringAsync(
            $"{hostUrl}/download?pack={Uri.EscapeDataString(sharedPack.Name)}&file=mods%2Fserved.dat");
        Assert(refreshedContent == "working-second-longer",
            "更新後の作業ファイルが配信されません。");
        using var blocked=await client.GetAsync($"{hostUrl}/download?pack={sharedPack.Name}&file=mods%2Fhidden.JAR");
        Assert(blocked.StatusCode==HttpStatusCode.Forbidden,"JAR 個別配信の拒否");
        using var blockedZip=await client.PostAsync(hostUrl+"/downloadzip",new StringContent(
            JsonSerializer.Serialize(new { PackName=sharedPack.Name, Files=new[]{"mods/served.dat","mods/hidden.JAR"} })));
        Assert(blockedZip.StatusCode==HttpStatusCode.Forbidden,"JAR 混在 ZIP の拒否");
        File.Delete(Path.Combine(packRoot,"mods","hidden.JAR"));

        // 共有コード: ホストの「現在配信されている」manifestから作り、貼った側のURLがそのまま配信に使えること。
        ModpackManifest? publishedForShare = await HostServer.ReadPublishedManifestAsync(sharedPack);
        Assert(publishedForShare != null,"共有コードの元になる配信manifestを読み取れません。");
        PackShareCode shareCode = PackShareCode.Create(
            HostConnectionService.PortholeMode,
            hostUrl,
            publishedForShare!,
            sharedPack.Id,
            DateTime.UtcNow);
        Assert(shareCode.PackVersion == sharedPack.PackVersion,
            $"共有コードの版本が配信と一致しません: v{shareCode.PackVersion} / v{sharedPack.PackVersion}");
        (PackShareCode? pastedCode, string? pasteError) = PackShareCode.Parse(PackShareCode.ToClipboardText(shareCode));
        Assert(pastedCode != null, $"共有コードを貼り付けて読めません: {pasteError}");
        ModpackManifest? manifestFromPaste = await syncClient.GetManifestAsync(
            pastedCode!.Url,
            pastedCode.PackName,
            throwOnError: true);
        Assert(manifestFromPaste?.PackVersion == sharedPack.PackVersion,
            "貼り付けた共有コードのURLでパック情報を取得できません。");
        string pastedContent = await client.GetStringAsync(
            $"{pastedCode.Url}/download?pack={Uri.EscapeDataString(pastedCode.PackName)}&file=mods%2Fserved.dat");
        Assert(pastedContent == "working-second-longer",
            "貼り付けた共有コードのURLからファイルを取得できません。");

        var payload = new ClientReportPayload
        {
            ReportType = "Error",
            ClientId = "smoke-client",
            ClientName = "SMOKE-PC",
            LauncherVersion = AppUpdater.CurrentAppVersion,
            PackName = "SmokePack",
            Summary = "HTTP endpoint smoke test",
            Log = "test report content"
        };
        ReportReceipt receipt = await new ClientReportService().SendAsync(
            hostUrl,
            payload);
        ClientReportEventArgs receivedReport = await reportReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(receivedReport.ReportJson.Contains("\"ClientName\":\"Alice\"", StringComparison.Ordinal),
            "The host-defined name was not applied to the received report.");
        Assert(settingsService.LoadSettings().KnownClients
                .Single(client => client.ClientId == "smoke-client")
                .LastPackVersion == 3,
            "A client report without a pack version erased the last known pack version.");
        Assert(receivedReport.ReportType == "Error", "エラーレポート種別が一致しません。");
        Assert(receivedReport.ReportJson.Contains("test report content", StringComparison.Ordinal), "エラーレポート本文が届いていません。");
        Assert(receipt.HostName == Environment.MachineName,"受領票のホストPC名が一致しません。");
        Assert(!string.IsNullOrWhiteSpace(receipt.HostIp),"受領票のホストIPがありません。");

        await CrashReportTests.Send(server,hostUrl,packRoot);
        var progress = new ClientSyncProgressReport
        {
            SessionId = "smoke-session",
            ClientId = "smoke-client",
            ClientName = "SMOKE-PC",
            PackName = "SmokePack",
            CurrentFileName = "mods/example.jar",
            BytesDownloaded = 50,
            TotalBytes = 100,
            CompletedFiles = 1,
            TotalFiles = 2,
            Percentage = 50,
            Status = "ダウンロード中"
        };
        string progressJson = JsonSerializer.Serialize(progress);
        using var progressRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"{hostUrl}/syncprogress")
        {
            Content = new StringContent(progressJson, Encoding.UTF8, "application/json")
        };
        using HttpResponseMessage progressResponse = await client.SendAsync(progressRequest);
        progressResponse.EnsureSuccessStatusCode();
        ClientSyncProgressEventArgs receivedProgress = await progressReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(receivedProgress.Report.ClientName == "Alice",
            "The host-defined name was not applied to sync progress.");
        Assert(receivedProgress.Report.CurrentFileName == "mods/example.jar", "現在のダウンロードファイルが届いていません。");
        Assert(receivedProgress.Report.Percentage == 50, "進捗が届いていません。");

        var downloadRoot = Directory.CreateTempSubdirectory("CraftSyncTransfers-");
        try
        {
            for (int i = 0; i < 8; i++)
                await File.WriteAllTextAsync(Path.Combine(packRoot, "mods", $"zip{i}.dat"), new string('a', 1500 + i));
            var files = await new ManifestBuilder().BuildManifestAsync(packRoot);
            files.PackName = sharedPack.Name;
            await File.WriteAllTextAsync(Path.Combine(packRoot, "manifest_host.json"), JsonSerializer.Serialize(files));
            var events = new ProgressRecorder();
            var messages = new System.Collections.Concurrent.ConcurrentQueue<ClientSyncProgressReport>();
            server.ClientSyncProgressUpdated += (_, e) => messages.Enqueue(e.Report);
            var receiver = new SyncClient(clientId: "smoke-client", clientName: "SMOKE-PC");
            await receiver.SyncFilesAsync(hostUrl, sharedPack.Name, files, downloadRoot.FullName, events,
                CancellationToken.None, files.Files.Select(f => f.Path));
            Assert(events.Values.Any(v => v.CurrentFileName == "差分ZIP" && v.BytesDownloaded > 0 && v.IsIndeterminate),
                "チャンク配信ZIPの受信バイト数が報告されません。");
            Assert(events.Values.Any(v => v.Status == "展開中" && v.CompletedFiles == files.Files.Count), "展開件数が不正です。");
            Assert(messages.Last().Status == "完了", "同期の終了通知が古い通知に上書きされました。");

            var partial = Directory.CreateDirectory(Path.Combine(downloadRoot.FullName, ".craftsync-staging", "mods"));
            await File.WriteAllTextAsync(Path.Combine(partial.FullName, "zip0.dat"), "aaaa");
            events.Values.Clear();
            await receiver.SyncFilesAsync(hostUrl, sharedPack.Name, files, downloadRoot.FullName, events,
                CancellationToken.None, files.Files.Select(f => f.Path));
            var final = events.Values.Last(e => e.Status == "ダウンロード中");
            Assert(final.CompletedFiles == files.Files.Count && final.Percentage == 100 &&
                final.BytesDownloaded == files.Files.Sum(f => f.Size) - 4 &&
                final.BytesDownloaded == receiver.ReceivedBytes, "並列・再開時のファイル数または転送量が不正です。");
        }
        finally { downloadRoot.Delete(true); }
    }
    finally
    {
        await server.StopAsync();
        settingsService.SaveSettings(originalSettings);
        try { if (Directory.Exists(packRoot)) Directory.Delete(packRoot, true); } catch { }
    }
}

static async Task TestProgressAsync()
{
    Assert(SyncProgressInfo.Transfer("受信中", 3, 4, 1).Percentage == 75, "受信率が実測値と異なります。");
    Assert(SyncProgressInfo.Transfer("受信中", 99, null, 1).IsIndeterminate, "総量不明時に割合が表示されます。");
    var root = Directory.CreateTempSubdirectory("CraftSyncProgress-");
    try
    {
        var events = new ProgressRecorder();
        var staging = Directory.CreateDirectory(Path.Combine(root.FullName, ".craftsync-staging", "mods"));
        var manifest = new ModpackManifest { AllocatedMemoryGb = 4 };
        foreach (var name in new[] { "first.jar", "second.jar" })
        {
            byte[] bytes = OperationsTests.Zip(name);
            string path = Path.Combine(staging.FullName, name);
            await File.WriteAllBytesAsync(path, bytes);
            manifest.Files.Add(new FileEntry { Path = $"mods/{name}", Size = bytes.Length, Hash = Sha256(bytes) });
            Assert(await AppUpdater.CalculateSha256Async(path, progress: events) == Sha256(bytes), "更新ファイルの検証不一致");
            Assert(events.Values.Last().BytesDownloaded == bytes.Length, "検証したバイト数が不正です。");
        }
        events.Values.Clear();
        var client = new SyncClient();
        await client.SyncFilesAsync("http://localhost:1", "Test", manifest, root.FullName, events,
            CancellationToken.None, deferCompletion: true);
        foreach (string status in new[] { "同期対象を確認中", "検証中", "反映中" })
        {
            var stage = events.Values.Where(e => e.Status == status).ToArray();
            Assert(stage.Select(e => e.Percentage).SequenceEqual(new double[] { 0, 50, 100 }), $"{status}の件数進捗が不正です。");
        }
        Assert(!events.Values.Any(e => e.Status == "完了" || e.BytesDownloaded != 0), "反映直後の完了または架空の転送量");
        events.Values.Clear();
        await client.SyncFilesAsync("http://localhost:1", "Test", manifest, root.FullName, events, CancellationToken.None);
        Assert(events.Values.Last().Status == "完了" && client.ReceivedBytes == 0, "変更のない同期で完了通知がありません。");
        client.CleanupObsoleteFiles(root.FullName, new ModpackManifest(), events);
        Assert(events.Values.Last().CompletedFiles == 2 && events.Values.Last().TotalFiles == 2, "整理件数の不一致");
    }
    finally { root.Delete(true); }
}

static async Task TestSyncCommitRollbackAsync()
{
    string root = Path.Combine(Path.GetTempPath(), $"CraftSyncRollback-{Guid.NewGuid():N}");
    string mods = Path.Combine(root, "mods");
    string stagingMods = Path.Combine(root, ".craftsync-staging", "mods");
    Directory.CreateDirectory(mods);
    Directory.CreateDirectory(stagingMods);

    byte[] oldFirst = "old-first"u8.ToArray();
    byte[] oldSecond = "old-second"u8.ToArray();
    byte[] newFirst = OperationsTests.Zip("first");
    byte[] newSecond = OperationsTests.Zip("second");
    string firstPath = Path.Combine(mods, "first.jar");
    string secondPath = Path.Combine(mods, "second.jar");

    try
    {
        await File.WriteAllBytesAsync(firstPath, oldFirst);
        await File.WriteAllBytesAsync(secondPath, oldSecond);
        await File.WriteAllBytesAsync(Path.Combine(stagingMods, "first.jar"), newFirst);
        await File.WriteAllBytesAsync(Path.Combine(stagingMods, "second.jar"), newSecond);

        var manifest = new ModpackManifest
        {
            AllocatedMemoryGb = 4,
            Files = new List<FileEntry>
            {
                new() { Path = "mods/first.jar", Size = newFirst.Length, Hash = Sha256(newFirst) },
                new() { Path = "mods/second.jar", Size = newSecond.Length, Hash = Sha256(newSecond) }
            }
        };

        bool failedAsExpected = false;
        using (new FileStream(secondPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                await new SyncClient().SyncFilesAsync(
                    "http://127.0.0.1:1",
                    "SmokePack",
                    manifest,
                    root,
                    new Progress<SyncProgressInfo>(_ => { }),
                    CancellationToken.None);
            }
            catch (IOException)
            {
                failedAsExpected = true;
            }
        }

        Assert(failedAsExpected,"ロック中ファイルへの反映が予期せず成功しました。");
        Assert((await File.ReadAllBytesAsync(firstPath)).SequenceEqual(oldFirst),"先に反映したファイルが元へ戻っていません。");
        Assert((await File.ReadAllBytesAsync(secondPath)).SequenceEqual(oldSecond),"ロック中の旧ファイルが変化しました。");
    }
    finally
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }
}

static async Task TestPingEofAsync()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    Task serverTask = Task.Run(async () =>
    {
        using TcpClient accepted = await listener.AcceptTcpClientAsync();
        accepted.Close();
        listener.Stop();
    });

    var stopwatch = Stopwatch.StartNew();
    PingResult? result = await new MinecraftPingService().PingAsync("127.0.0.1", port);
    stopwatch.Stop();
    await serverTask;

    Assert(result == null,"途中切断を正常応答として扱いました。");
    Assert(stopwatch.Elapsed < TimeSpan.FromSeconds(5),"途中切断後もPingが長時間停止しました。");
}

static async Task TestNeoForgeMavenAsync()
{
    var service = new LoaderVersionService();
    List<string> modernVersions = await service.GetLoaderVersionsAsync("1.21.1", "NeoForge");
    Assert(modernVersions.Count > 0, "Minecraft 1.21.1用NeoForgeバージョンを取得できません。");
    Assert(modernVersions.All(version => version.StartsWith("21.1.", StringComparison.OrdinalIgnoreCase)),
        "Minecraft 1.21.1以外のNeoForgeバージョンが混入しました。");

    List<string> legacyVersions = await service.GetLoaderVersionsAsync("1.20.1", "NeoForge");
    Assert(legacyVersions.Count > 0, "Minecraft 1.20.1用NeoForgeバージョンを取得できません。");
    Assert(legacyVersions.All(version => version.StartsWith("47.1.", StringComparison.OrdinalIgnoreCase)),
        "Minecraft 1.20.1以外の旧NeoForgeバージョンが混入しました。");

    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    await AssertUrlExistsAsync(client,
        LoaderInstallerService.GetNeoForgeInstallerUrl("1.21.1", modernVersions[0]));
    await AssertUrlExistsAsync(client,
        LoaderInstallerService.GetNeoForgeInstallerUrl("1.20.1", legacyVersions[0]));
}

static async Task AssertUrlExistsAsync(HttpClient client, string url)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, url);
    using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    Assert(response.IsSuccessStatusCode, $"公式の配布ファイルが見つかりません ({(int)response.StatusCode}): {url}");
}

static async Task TestManifestTrustAsync()
{
    var root = Directory.CreateTempSubdirectory("CraftTrust-");
    try
    {
        var host = new ManifestTrust(root.CreateSubdirectory("host").FullName);
        var client = new ManifestTrust(root.CreateSubdirectory("client").FullName);
        string id = host.HostId();
        const string url = "http://localhost:9123";
        const string pack = "テスト";
        try
        {
            await new SyncClient { Trust = client }.GetManifestAsync(url, pack);
            throw new InvalidOperationException("未登録のホストを許可しました。");
        }
        catch (ManifestTrustException) { }
        client.Register(url, id);
        Assert(new ManifestTrust(Path.Combine(root.FullName,"host")).HostId() == id, "署名IDを永続化できません。");
        Assert(client.RegisteredId(url + "/") == id && client.RegisteredId("http://localhost:9124") == null, "接続先の分離に失敗しました。");
        Assert(PackSyncPolicy.PrivateFile("config/manifest-key.bin"), "秘密鍵を配布対象に含めています。");
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        byte[] body = "{}"u8.ToArray();
        var (key, signature) = host.Sign(nonce, pack, body);
        ManifestTrust.Verify(id, nonce, pack, body, key, signature);
        AssertThrows<ManifestTrustException>(() => ManifestTrust.Verify(id, nonce, pack, body, null, null));
        AssertThrows<ManifestTrustException>(() => ManifestTrust.Verify(id, nonce, pack, body, key, "!"));
        AssertThrows<ManifestTrustException>(() => ManifestTrust.Verify(id, nonce, pack, [1], key, signature));
        AssertThrows<ManifestTrustException>(() => ManifestTrust.Verify(id, nonce, "Other", body, key, signature));
        AssertThrows<ManifestTrustException>(() => ManifestTrust.Verify(id, new string('0',64), pack, body, key, signature));
        AssertThrows<ManifestTrustException>(() => ManifestTrust.Verify(client.HostId(), nonce, pack, body, key, signature));
    }
    finally { root.Delete(true); }
}

static async Task TestInstallerIntegrityAsync()
{
    string path = Path.GetTempFileName();
    try
    {
        byte[] data = "test archive"u8.ToArray();
        await File.WriteAllBytesAsync(path, data);
        string checksum = Convert.ToHexString(SHA256.HashData(data));
        foreach (string valid in new[] { checksum.ToLowerInvariant(), Convert.ToHexString(SHA512.HashData(data)) })
        {
            await using var verified = await InstallerIntegrity.OpenVerifiedAsync(path, valid, default);
            Assert(verified.Length == data.Length, "正しいファイルを確認できません。");
        }
        await File.AppendAllTextAsync(path, "modified");
        await Reject(() => InstallerIntegrity.OpenVerifiedAsync(path, checksum, default));
        AssertThrows<InvalidDataException>(() => InstallerIntegrity.Parse(null, 64));
        AssertThrows<InvalidDataException>(() => InstallerIntegrity.Parse(new string('g', 64), 64));
        const string url = "https://maven.fabricmc.net/net/fabricmc/test.jar";
        using var missing = new HttpClient(new ChecksumHandler(null, null));
        await Reject(() => InstallerIntegrity.LoaderChecksumAsync(missing, url, default));
        using var malformed = new HttpClient(new ChecksumHandler("invalid", checksum));
        await Reject(() => InstallerIntegrity.LoaderChecksumAsync(malformed, url, default));
        using var fallback = new HttpClient(new ChecksumHandler(null, checksum));
        Assert(await InstallerIntegrity.LoaderChecksumAsync(fallback, url, default) == checksum, "SHA-256への切替に失敗しました。");
    }
    finally { File.Delete(path); }

    static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("検証失敗を無視しました。");
    }
}

static async Task TestJavaDownloadApiAsync()
{
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    foreach (int major in new[] { 17, 21 })
    {
        var package = await JavaService.ResolvePackageAsync(major, CancellationToken.None);
        Assert(package.Checksum.Length == 64, "JavaのSHA-256がありません。");
        await AssertUrlExistsAsync(client, package.Url);
    }
    string path = Path.GetTempFileName();
    try
    {
        foreach (string url in new[] {
            "https://maven.fabricmc.net/net/fabricmc/fabric-installer/1.0.1/fabric-installer-1.0.1.jar",
            "https://maven.minecraftforge.net/net/minecraftforge/forge/1.20.1-47.4.10/forge-1.20.1-47.4.10-installer.jar",
            LoaderInstallerService.GetNeoForgeInstallerUrl("1.21.1", "21.1.172") })
        {
            string expected = await InstallerIntegrity.LoaderChecksumAsync(client, url, CancellationToken.None);
            await File.WriteAllBytesAsync(path, await client.GetByteArrayAsync(url));
            await using var verified = await InstallerIntegrity.OpenVerifiedAsync(path, expected, CancellationToken.None);
        }
    }
    finally { File.Delete(path); }
}

static async Task TestJavaInstallationAsync()
{
    string runtimeDirectory = Path.Combine(AppContext.BaseDirectory, "java-runtime");
    Assert(!Directory.Exists(runtimeDirectory),
        $"テスト出力先に既存Java環境があります。誤削除防止のため中断しました: ");

    try
    {
        var progress = new Progress<SyncProgressInfo>(_ => { });
        var service = new JavaService();
        await service.DownloadAndExtractJavaAsync(progress, 21);
        Assert(File.Exists(JavaService.GetLocalJavaPath()),"導入後のjava.exeが見つかりません。");
        Assert(await service.IsJavaVersionOrHigherInstalledAsync(21),
            "導入したJava 21を実行確認できません。");
    }
    finally
    {
        try
        {
            if (Directory.Exists(runtimeDirectory)) Directory.Delete(runtimeDirectory, recursive: true);
        }
        catch
        {
            // テスト結果を一時ディレクトリの後片付け失敗で上書きしない。
        }
    }
}

static async Task TestPackShareCodeAsync()
{
    var manifest = new ModpackManifest
    {
        PackName = "身内 Pack",
        PackId = "pack-id-1",
        PackVersion = 7,
        MinecraftVersion = "1.20.1",
        Loader = "fabric-0.15.11",
        AllocatedMemoryGb = 4,
        Files = new List<FileEntry>
        {
            new() { Path = "mods/sodium.jar", Size = 1000, Hash = Sha256(Encoding.UTF8.GetBytes("sodium")) },
            new() { Path = "config/game.toml", Size = 30, Hash = Sha256(Encoding.UTF8.GetBytes("game")) },
            new() { Path = "options.txt", Size = 200, Hash = Sha256(Encoding.UTF8.GetBytes("options")) },
            new() { Path = "config/sodium-options.json", Size = 50, Hash = Sha256(Encoding.UTF8.GetBytes("sodium-options")) }
        }
    };

    PackShareCode code = PackShareCode.Create(
        HostConnectionService.HamachiMode,
        "25.123.45.6:9123",
        manifest,
        "pack-id-1",
        new DateTime(2026, 11, 5, 7, 10, 0, DateTimeKind.Utc));

    Assert(code.Url == "http://25.123.45.6:9123", $"HamachiのURLが正規化されていません: ");
    Assert(code.Mode == HostConnectionService.HamachiMode,"方式が保持されていません。");
    Assert(code.FileCount == 4 && code.InitialDownloadBytes == 1280,
        $"初回ダウンロード量とファイル数が一致しません: {code.FileCount}件 {code.InitialDownloadBytes}B");
    Assert(code.PackVersion == 7 && code.MinecraftVersion == "1.20.1" && code.Loader == "fabric-0.15.11",
        "パックの版本・MC・ローダーが共有コードに入りません。");

    // PortholeのURLは参加側のlocalhostになる(どれを転送するかは参加側のPCが決める)。
    PackShareCode portholeCode = PackShareCode.Create(
        HostConnectionService.PortholeMode,
        HostConnectionService.DefaultPortholeUrl,
        manifest,
        "pack-id-1",
        DateTime.UtcNow);
    Assert(portholeCode.Url == $"http://localhost:{HostConnectionService.DefaultPort}",
        $"PortholeのURLが参加側のlocalhostではありません: {portholeCode.Url}");
    Assert(portholeCode.Mode == HostConnectionService.PortholeMode,"/Porthole接続方式");

    string clipboard = PackShareCode.ToClipboardText(code);
    Assert(clipboard.Contains(PackShareCode.KindValue), "共有コードの種類判別子がありません。");
    Assert(clipboard.Contains("身内 Pack"),"日本語パック名がエスケープされて読みにくくなっています。");

    // 貼り付けを想定して、前後の空白・改行付きでも読めること。
    (PackShareCode? parsed, string? parseError) = PackShareCode.Parse("\n  " + clipboard + "  \n");
    Assert(parsed != null, $"共有コードを再読み取りできませんでした: {parseError}");
    Assert(parsed!.PackName == "身内 Pack" && parsed.PackId == "pack-id-1" && parsed.PackVersion == 7,
        "パック情報が往復で壊れました。");
    Assert(parsed.Url == "http://25.123.45.6:9123" && parsed.Mode == HostConnectionService.HamachiMode,
        "接続情報が往復で壊れました。");
    Assert(parsed.InitialDownloadBytes == 1280 && parsed.FileCount == 4, "容量とファイル数が往復で壊れました。");

    // mode が壊れていても、URL(25.x)からHamachiへ復元する(接続方式の入力ミスを救う)。
    (PackShareCode? recoveredMode, string? recoveredError) = PackShareCode.Parse(
        clipboard.Replace("\"mode\": \"Hamachi\"", "\"mode\": \"unknown\""));
    Assert(recoveredError == null && recoveredMode!.Mode == HostConnectionService.HamachiMode,
        "接続方式を復元できませんでした。");

    // 失敗は「何がダメだったか」を1文で返す(無反応や例外で止まらない)。
    Assert(PackShareCode.Parse(null).Error != null, "空の共有コードを失敗として返しませんでした。");
    Assert(PackShareCode.Parse("ただの").Error != null,"JSONでないテキストを失敗として返しませんでした。");
    Assert(PackShareCode.Parse("{\"kind\":\"other-thing\"}").Error != null, "他の形式のJSONを失敗として返しませんでした。");
    Assert(PackShareCode.Parse("{}").Error != null, "kindの無い共有コードを通しています。");

    (PackShareCode? newerCode, string? newerError) = PackShareCode.Parse(clipboard.Replace("\"v\": 1", "\"v\": 2"));
    Assert(newerCode == null && newerError != null && newerError.Contains("v2"),
        $"新しい版の共有コードを明確に断る文言がありません: ");
    (PackShareCode? noVersion, string? noVersionError) = PackShareCode.Parse(clipboard.Replace("\"v\": 1,", ""));
    Assert(noVersion == null && noVersionError != null,"版本の無い共有コードを通しています。");

    (PackShareCode? badPack, string? badPackError) = PackShareCode.Parse(clipboard.Replace("\"pack\": \"身内 Pack\"", "\"pack\": \"a/b\""));
    Assert(badPack == null && badPackError != null,"フォルダ名にできないパック名を共有コードで受理しました。");
    (PackShareCode? badUrl, string? badUrlError) = PackShareCode.Parse(clipboard.Replace("\"url\": \"http://25.123.45.6:9123\"", "\"url\": \"not a url\""));
    Assert(badUrl == null && badUrlError != null, "HTTPとして読めないURLを共有コードで受理しました。");
    (PackShareCode? tooLong, string? tooLongError) = PackShareCode.Parse(new string('x', 9000));
    Assert(tooLong == null && tooLongError != null,"貼り付けを断る文言がありません。");

    // ホスト側: 「現在配信されている」manifestが共有コードの元になる。
    string root = Path.Combine(Path.GetTempPath(), $"CraftSyncShareCode-{Guid.NewGuid():N}");
    try
    {
        Directory.CreateDirectory(root);
        var pack = new SharedPack
        {
            Id = "pack-id-1",
            Name = "身内 Pack",
            FolderPath = root,
            MinecraftVersion = "1.20.1",
            LoaderType = "Fabric",
            LoaderVersion = "0.15.11",
            PackVersion = 7
        };

        Assert(await HostServer.ReadPublishedManifestAsync(pack) == null,
            "manifestの無いパックを「配信中」と判定しました。");

        await File.WriteAllTextAsync(
            Path.Combine(root, "manifest_host.json"),
            JsonSerializer.Serialize(manifest));

        ModpackManifest? published = await HostServer.ReadPublishedManifestAsync(pack);
        Assert(published != null, "配信manifestを読み取れません。");
        Assert(published!.PackVersion == 7 && published.PackName == "身内 Pack", "配信manifestの版本・名前が一致しません。");
        Assert(published.Files.Count == 4, $"配信対象ファイルの絞り込みが一致しません: {published.Files.Count}");

        PackShareCode fromPublished = PackShareCode.Create(
            HostConnectionService.PortholeMode,
            HostConnectionService.DefaultPortholeUrl,
            published,
            pack.Id,
            DateTime.UtcNow);
        Assert(fromPublished.PackId == "pack-id-1" && fromPublished.PackVersion == 7,
            "配信manifestから作った共有コードがパックを指していません。");
    }
    finally
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }
}

static void AssertManifestRejected(string path, string hash)
{
    var manifest = new ModpackManifest
    {
        AllocatedMemoryGb = 4,
        Files = new List<FileEntry> { new() { Path = path, Size = 1, Hash = hash } }
    };
    AssertThrows<InvalidDataException>(() => SyncClient.ValidateManifest(manifest));
}

static string Sha256(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void AssertThrows<TException>(Action action) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }

    throw new InvalidOperationException($"{typeof(TException).Name} が発生しませんでした。");
}

sealed class ChecksumHandler(string? sha512, string? sha256) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        string? value = request.RequestUri!.AbsolutePath.EndsWith(".sha512") ? sha512 : sha256;
        return Task.FromResult(value == null ? new HttpResponseMessage(HttpStatusCode.NotFound) :
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(value) });
    }
}

sealed class ProgressRecorder : IProgress<SyncProgressInfo>
{
    public List<SyncProgressInfo> Values { get; } = new();
    public void Report(SyncProgressInfo value) => Values.Add(value);
}
