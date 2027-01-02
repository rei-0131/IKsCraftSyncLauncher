using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IKsCraftSyncLauncher;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;

static class BuildTests
{
    static void Assert(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    static void Jar(string path, string descriptor, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path,ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry(descriptor).Open());
        writer.Write(text);
    }

    public static Task ViewAsync()
    {
        var result = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                var view = new PackBuildView();
                view.Configure(new(),new SettingsService(),()=>{},_=>{});
                view.Measure(new(1024,720));
                view.Arrange(new(0,0,1024,720));
                view.UpdateLayout();
                if (Environment.GetEnvironmentVariable("CRAFTSYNC_VIEW_PREVIEW") is string preview)
                {
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1024,720,96,96,System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(view);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var file = File.Create(preview);
                    encoder.Save(file);
                }
                Assert(view.FindName("Build") != null && view.FindName("Publish") != null,"画面生成");
                var failure = new BuildFailureWindow(new BuildDiagnostics("起動失敗","導入先を確認","latest.log"));
                Assert(failure.FindName("Details") is System.Windows.Controls.TextBox { IsReadOnly:true } box &&
                    box.Text.Contains("起動失敗") && box.Text.Contains("latest.log") && view.FindName("LastFailure") != null,"コピー可能なログと再表示");
                failure.Close();
                var sources=new DistributionWindow("Test",[new(){Path="mods/example.jar",Size=14}]);
                Assert(sources.Rows.Items.Count==1 && sources.Import.Visibility==System.Windows.Visibility.Collapsed,"配布元一覧の表示");
                if(Environment.GetEnvironmentVariable("CRAFTSYNC_SOURCES_PREVIEW") is string previewPath)
                {
                    var win=new DistributionWindow("テストパック",[
                        new(){Path="mods/gravestone-forge-1.20.1-1.0.35.jar",Size=328456,Origin=new("https://cdn.modrinth.com/data/demo.jar","","","公開版とSHA-512が一致")},
                        new(){Path="mods/ExampleLib-1.0.jar",Size=2340286,Hash=new string('a',64),Origin=new("","https://www.curseforge.com/minecraft/mc-mods/example","Example","自動配布の許可を確認できません。")}],host:true);
                    var panel=(System.Windows.FrameworkElement)win.Content;
                    panel.Measure(new(920,535)); panel.Arrange(new(0,0,920,535));panel.UpdateLayout();
                    panel.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    panel.UpdateLayout();
                    var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap(920,535,96,96,System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(panel);
                    var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var output=File.Create(previewPath);
                    encoder.Save(output);
                    win.Close();
                }
                sources.Close();
                var ops=new IKsCraftSyncLauncher.MainWindow(new AppSettings(),new SettingsService());
                var area=(System.Windows.FrameworkElement)ops.Content;
                for(int index=0;index<9;index++)
                {
                    ops.OpsNav.SelectedIndex=index;
                    area.Measure(new(1024,710));area.Arrange(new(0,0,1024,710));area.UpdateLayout();
                    Assert(ops.OpsTitle.Text.Length>0 && ops.OpsReport.ActualHeight>35,"運用画面 "+index);
                    if(index==4 && Environment.GetEnvironmentVariable("CRAFTSYNC_OPS_PREVIEW") is string dest)
                    {
                        area.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        area.UpdateLayout();
                        var image=new System.Windows.Media.Imaging.RenderTargetBitmap(1024,710,96,96,System.Windows.Media.PixelFormats.Pbgra32);
                        image.Render(area);
                        var save=new System.Windows.Media.Imaging.PngBitmapEncoder();
                        save.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                        using var stream=File.Create(dest);save.Save(stream);
                    }
                }
                ops.Close();
                view.Shutdown();
                result.SetResult();
            }
            catch(Exception e) { result.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    static BuildRecipe TestRecipe(DirectoryInfo temp) => new()
    {
        Source = temp.CreateSubdirectory("Source").FullName, Name = "Demo", Base = temp.CreateSubdirectory("Demo").FullName
    };

    public static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("CraftBuild-");
        try
        {
            var r = TestRecipe(temp);
            var template = temp.CreateSubdirectory("template").FullName;
            File.WriteAllText(Path.Combine(template,"server.properties"),"view-distance=8\nsimulation-distance=6\ndifficulty=hard\nrcon.password=example\nlevel-seed=123\npvp=false\n");
            Jar(Path.Combine(r.Source,"mods","demo.jar"),"META-INF/mods.toml","[[mods]]\nmodId='demo'\nversion='1.0'");
            BuildFiles.Validate(r,template);
            File.WriteAllText(Path.Combine(r.Base,".craftsync-build"),r.Id);
            Assert(BuildFiles.UnpublishedId(r.Base)==r.Id,"未公開構成の再開");
            r.SourceState = BuildFiles.Snapshot(r.Source);
            var templateStamp = BuildFiles.Inventory(template);
            for (int i=0; i<5; i++)
            {
                var draft = new BuildDraft(r,Path.Combine(r.Base,"Drafts",i.ToString()));
                Directory.CreateDirectory(draft.Server);
                Directory.CreateDirectory(draft.Client);
                BuildRuntime.WriteProperties(draft.Server,template,25565);
                var properties = BuildRuntime.ReadProperties(draft.Server);
                Assert(properties["view-distance"] == "10" && properties["simulation-distance"]=="10" &&
                    properties["pvp"]=="false" && !properties.ContainsKey("rcon.password") && !properties.ContainsKey("level-seed"),"テンプレート");
                string dir = Path.Combine(draft.Server,"libraries","net","minecraftforge","forge","1.20.1-47.4.10");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir,"win_args.txt"),"");
                BuildRuntime.WriteBat(draft.Server,r,@"C:\Program Files\Java\jdk-17\bin\java.exe");
                string bat = File.ReadAllText(Path.Combine(draft.Server,"run.bat"));
                Assert(bat.Contains("-Xms16G") && bat.Contains("-Xmx16G") && BuildRuntime.Flags.All(flag=>bat.Contains(flag))
                    && bat.Contains("forge/1.20.1-47.4.10/win_args.txt %*"),"起動BAT");
                BuildFiles.CopyTree(r.Source,draft.Client,default);
                Directory.CreateDirectory(Path.Combine(draft.Client,"kubejs","server_scripts"));
                File.WriteAllText(Path.Combine(draft.Client,"kubejs","server_scripts","recipes.js"),"");
                draft.CheckedHash = BuildFiles.Signature(draft,default);
                draft.ServerState = BuildFiles.Inventory(r.Server);
                try { await BuildPublication.PrepareAsync(draft,r.Share(i+1),default); throw new Exception("テストなしで公開可能"); }
                catch(InvalidOperationException) {}
                draft.ClientPassed = draft.ServerPassed = true;
                var history = await BuildPublication.PrepareAsync(draft,r.Share(i+1),default);
                Assert(history.Count == 1 && history.Name == r.Name,"履歴");
                var manifest = JsonSerializer.Deserialize<ModpackManifest>(File.ReadAllText(Path.Combine(draft.Client,"manifest_host.json")))!;
                Assert(manifest.Files.Any(f=>f.Path == "kubejs/server_scripts/recipes.js"),"追加フォルダ同期");
                if (i > 0) Assert(File.ReadAllText(Path.Combine(draft.Server,"world","level.dat"))=="kept","ワールド維持");
                try
                {
                    await BuildFiles.RotateAsync(draft,()=>throw new IOException("simulated"),_=>{});
                    throw new Exception("ロールバックなし");
                }
                catch(IOException ex) when (ex.Message=="simulated") {}
                Assert(Directory.Exists(draft.Directory) && Directory.Exists(r.Live)==(i>0),"公開失敗時に元へ戻す");
                await BuildFiles.RotateAsync(draft,()=>Task.CompletedTask,_=>{});
                Assert(BuildFiles.UnpublishedId(r.Base)==null,"登録済みの上書き防止");
                Assert(BuildFiles.Backups(r).Length == Math.Min(i,2),"2世代保持");
                Directory.CreateDirectory(Path.Combine(r.Server,"world"));
                File.WriteAllText(Path.Combine(r.Server,"world","level.dat"),"kept");
            }
            var trial=new BuildDraft(r,Path.Combine(r.Base,"Drafts","verify"));
            File.WriteAllText(Path.Combine(r.Client,"mods","extra.jar"),"test");
            RevisionTools.RestoreVerified(trial,default);
            Assert(!File.Exists(Path.Combine(trial.Client,"mods","extra.jar")) && File.Exists(Path.Combine(trial.Client,"mods","demo.jar")) &&
                File.ReadAllText(Path.Combine(trial.Server,"world","level.dat"))=="kept","MOD構成のみ復元");
            Assert(templateStamp == BuildFiles.Inventory(template) && BuildFiles.Difference(r,BuildFiles.Snapshot(r.Source)) == "","入力不変");
            File.WriteAllText(Path.Combine(r.Source,"mods","added.jar"),"new");
            Assert(BuildFiles.Difference(r,BuildFiles.Snapshot(r.Source)).Contains("added.jar"),"変更通知");
            r.Source = Path.Combine(temp.FullName,"offline");
            BuildFiles.Validate(r,template,restoring:true);
        }
        finally { temp.Delete(true); }
    }

    public static async Task ServerTrialAsync()
    {
        var temp = Directory.CreateTempSubdirectory("CraftServerTrial-");
        try
        {
            var r = TestRecipe(temp);
            r.Loader="Fabric";
            var draft = new BuildDraft(r,Path.Combine(r.Base,"Drafts","trial"));
            Directory.CreateDirectory(Path.Combine(draft.Server,"custom-world"));
            File.WriteAllText(Path.Combine(draft.Server,"custom-world","level.dat"),"original");
            File.WriteAllText(Path.Combine(draft.Server,"server.properties"),"level-name=custom-world\nrcon.password=secret\nenable-rcon=true\n");
            Jar(Path.Combine(draft.Server,"mods","sample.jar"),"fabric.mod.json","{}");
            string exe = Path.Combine(AppContext.BaseDirectory,"IKsCraftSyncLauncher.SmokeTests.exe");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var work = await BuildRuntime.TestServerAsync(draft,exe,_=>{},timeout.Token);
            Assert(File.ReadAllText(Path.Combine(work,"logs","latest.log"))=="stopped","自動停止");
            Assert(!Directory.Exists(Path.Combine(work,"mods")) && File.Exists(Path.Combine(draft.Server,"mods","sample.jar")),"テスト用データの整理");
            Assert(File.ReadAllText(Path.Combine(draft.Server,"custom-world","level.dat"))=="original","既存ワールドに影響なし");
            var noisy=Path.Combine(draft.Server,"mods","other.jar");
            Jar(noisy,"fabric.mod.json","{\"id\":\"other\"}");
            var isolated=await PackAudit.Isolate(draft,exe,_=>{},timeout.Token);
            Assert(isolated.Contains("other.jar") && File.Exists(noisy),"隔離テストで構成を壊さない");
        }
        finally { temp.Delete(true); }
    }

    public static async Task TrialProfileAsync()
    {
        var temp = Directory.CreateTempSubdirectory("CraftProfile-");
        try
        {
            Assert(LauncherService.IsLauncherName("Minecraft") && LauncherService.IsLauncherName("MinecraftLauncher")
                && !LauncherService.IsLauncherName("IKsCraftSyncLauncher") && !LauncherService.IsLauncherName("java"),"Store版の検出");
            var draft = new BuildDraft(TestRecipe(temp),Path.Combine(temp.FullName,"current")) { ServerPassed=true, TrialJava=@"C:\Java\bin\java.exe" };
            string old = temp.CreateSubdirectory("old").FullName;
            Directory.CreateDirectory(Path.Combine(draft.TrialClient,"mods"));
            Directory.CreateDirectory(Path.GetDirectoryName(draft.ClientLog)!);
            File.WriteAllText(draft.ClientLog,"old log");
            File.SetLastWriteTimeUtc(draft.ClientLog,DateTime.UtcNow.AddHours(-1));
            string file = Path.Combine(temp.FullName,"launcher_profiles.json");
            File.WriteAllText(file,"""{"profiles":{"untouched":{"name":"existing"}}}""");
            bool running=false;
            int launches=0;
            var launcher = new LauncherService(temp.FullName,()=>running);
            launcher.RegisterProfile(draft.TrialProfile,old,draft.TrialVersion,8);
            string before = File.ReadAllText(file);
            running=true;
            BuildRuntime.RegisterTrial(draft,launcher,()=>launches++);
            Assert(draft.ServerPassed && !draft.ClientPassed && launches==0 && File.ReadAllText(file)==before &&
                draft.LaunchMessage.Contains("再登録"),"起動中は上書きも再起動もしない");
            Assert(launcher.ProfileMismatch(draft.TrialProfile,draft.TrialClient,draft.TrialVersion)?.Contains(old)==true,"旧フォルダの検出");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var service = new PackBuilder(new(),new(),_=>{},_=>false,new Progress<SyncProgressInfo>());
            draft.RegisteredUtc=DateTime.UtcNow;
            try { await service.ReadTrialLogAsync(draft,launcher,timeout.Token); throw new Exception("旧構成を受理"); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(old) && ex.Message.Contains("再登録")) {}
            running=false;
            BuildRuntime.RegisterTrial(draft,launcher,()=>launches++);
            Assert(launches==1 && draft.ServerPassed && File.ReadAllText(file).Contains("untouched") &&
                launcher.ProfileMismatch(draft.TrialProfile,draft.TrialClient,draft.TrialVersion)==null,"再構築せずに登録を修正");
            Assert(File.ReadAllText(file+".bak")==before && File.ReadAllText(draft.ClientLog)=="old log","退避とログ維持");
            using var stop = new CancellationTokenSource();
            var wait = service.ReadTrialLogAsync(draft,launcher,stop.Token);
            Assert(!wait.IsCompleted,"再登録前のログを受理しない");
            stop.Cancel();
            try { await wait; throw new Exception("待機の中止失敗"); }
            catch (OperationCanceledException) {}
            File.WriteAllText(draft.ClientLog,"[Render thread/INFO] Stopping!");
            Task<bool> verify;
            using(var locked = new FileStream(draft.ClientLog,FileMode.Append,FileAccess.Write,FileShare.None))
            {
                verify = service.CheckClientAsync(draft,timeout.Token);
                Assert(!verify.IsCompleted,"起動中はログ解放待ち");
            }
            Assert(await verify,"ゲーム終了後に自動で確認");
        }
        finally { temp.Delete(true); }
    }

    public static async Task ClientBootstrapAsync()
    {
        var temp = Directory.CreateTempSubdirectory("CraftBootstrap-");
        try
        {
            var draft = new BuildDraft(TestRecipe(temp),Path.Combine(temp.FullName,"draft")) { ServerPassed = true };
            var logs = Directory.CreateDirectory(Path.Combine(draft.Trial,"Client","logs")).FullName;
            var path = Path.Combine(logs,"latest.log");
            var service = new PackBuilder(new(),new(),_=>{},_=>false,new Progress<SyncProgressInfo>());
            File.WriteAllText(path,"[main/INFO] [STDERR/]: [java.lang.ThreadGroup:uncaughtException:1077]: java.lang.RuntimeException\n" +
                "Caused by: java.lang.NoSuchMethodError: BoolEntry.withWarning(HighlightWarning)\n" +
                "at TRANSFORMER/mr_toad_palladium@1.1.6.1/PalladiumConfig.java:38");
            try { await service.CheckClientAsync(draft,default); throw new Exception("異常終了を見逃しました"); }
            catch(InvalidDataException e) when(e.Message.Contains("Palladium") && e.Message.Contains("ToadLib")) {}
            File.WriteAllText(path,"[main/WARN] optional java.lang.ClassNotFoundException\n[Render thread/INFO] Stopping!");
            Assert(await service.CheckClientAsync(draft,default),"通常の警告は異常終了にしない");
        }
        finally { temp.Delete(true); }
    }

    public static Task ForgeDependencyAsync()
    {
        const string text = "Mod ID: 'irons_lib', Requested by: 'irons_spellbooks', Expected range: '[1.20.1-1,1.20.1-2)', Actual version: '[MISSING]'";
        var dep = PackBuilder.MissingDependency(text)!;
        Assert(dep.Id=="irons_lib" && dep.Range=="[1.20.1-1,1.20.1-2)","Forgeの不足情報");
        Assert(BuildAnalyzer.Fits("1.20.1-1.1.0",dep.Range) && BuildAnalyzer.Fits("1.20.1-1.0.0",dep.Range) &&
            !BuildAnalyzer.Fits("1.20.1-2.0.0",dep.Range) && !BuildAnalyzer.Fits("1.20.1-2.5.0",dep.Range),"Minecraft版と前提MOD版を分けて判定");
        Assert(PackBuilder.MissingDependency("Mod §eirons_spellbooks§r requires §6irons_lib§r §o1.20.1-1 or above")?.Id=="irons_lib","色コード");
        Assert(PackBuilder.MissingDependency("Mod file fmlcore.jar is missing mods.toml file")==null,"警告を除外");
        var both = text + "\n" + text.Replace("irons_lib","codechickenlib") + "\n" + text;
        Assert(PackBuilder.MissingDependencies(both).Count==2 && PackBuilder.MissingDependency(text.Replace("[MISSING]","0.1"))==null,"複数の不足と版違いの判別");
        var failure = BuildDiagnostics.Create("構築","Forge",new InvalidDataException("起動失敗", new IOException(both)),
            "Authorization: Bearer secret1\n--accessToken, secret2, --username USERNAME1 --uuid A123 --xuid 123 --clientId ABC\nx-api-key: secret3\nrcon.password=secret4\nC:\\Users\\USERNAME2\\Downloads");
        Assert(failure.Cause.Contains("codechickenlib") && failure.Log.Contains("irons_spellbooks") &&
            !failure.Report.Contains("secret") && failure.Report.Contains("USERNAME1 --uuid A123 --xuid 123 --clientId ABC") && failure.Report.Contains("USERNAME2"),"原因の抽出と認証情報の非表示");
        Assert(BuildDiagnostics.Create("確認","",new Exception("java.lang.OutOfMemoryError"),"").Cause.Contains("メモリ"),"メモリ不足");
        Assert(BuildDiagnostics.Create("確認","",new Exception("invalid dist DEDICATED_SERVER"),"").Cause.Contains("クライアント専用"),"誤配置");
        Assert(BuildInstaller.Alias("codechickenlib")=="2gq0ALnz" && BuildInstaller.Alias("brandonscore")=="iFDWVIFV","前提の別名");
        return Task.CompletedTask;
    }

    sealed class RetryHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(Calls switch
            {
                1 => HttpStatusCode.ServiceUnavailable, 2 => HttpStatusCode.OK, _ => HttpStatusCode.NotFound
            }) { Content = JsonContent.Create(new { project_type="mod", id="demo", slug="example" }) });
        }
    }
    public static async Task RetryAsync()
    {
        var handler = new RetryHandler();
        using var http = new HttpClient(handler);
        var api = new ModrinthService(http);
        Assert((await api.GetProjectAsync("demo",default))?.Slug == "example" && handler.Calls == 2,"503 再取得");
        Assert(await api.GetProjectAsync("absent",default)==null && handler.Calls==3,"404 は再試行しない");
        try { await api.GetProjectAsync("cancel",new CancellationToken(true)); throw new Exception("中止失敗"); }
        catch(OperationCanceledException) { Assert(handler.Calls==3,"キャンセル後の再試行"); }
    }

    public static async Task CompatibilityAsync()
    {
        var temp = Directory.CreateTempSubdirectory("CraftBuildMods-");
        try
        {
            var r = TestRecipe(temp);
            r.Loader = "NeoForge";
            r.Minecraft = "1.21.1";
            r.Version = "21.1.219";
            var mods = Path.Combine(r.Source,"mods");
            Jar(Path.Combine(mods,"example-1.20.1.jar"),"META-INF/mods.toml",
                "[[mods]]\nmodId='example'\nversion='1.2.3'\n[[dependencies.example]]\nmodId='minecraft'\nmandatory=true\nversionRange='[1.20.1,1.20.2)'");
            Jar(Path.Combine(mods,"demo.jar"),"fabric.mod.json","""{"id":"demo","version":"1.2","environment":"client","depends":{"minecraft":"1.21.1","fabric-api":"*"}}""");
            Jar(Path.Combine(mods,"hidden.jar"),"META-INF/neoforge.mods.toml","[[mods]]\nmodId='distanthorizons'");
            Jar(Path.Combine(mods,"direct.jar"),"META-INF/neoforge.mods.toml","[[mods]]\nmodId='direct'");
            var universal = Path.Combine(mods,"universal-1.10.53.jar");
            Jar(universal,"fabric.mod.json","""{"id":"universal","version":"1.10.53"}""");
            using (var zip = ZipFile.Open(universal,ZipArchiveMode.Update))
            using (var writer = new StreamWriter(zip.CreateEntry("META-INF/neoforge.mods.toml").Open()))
                writer.Write("[[mods]]\nmodId='universal'\nversion='1.10.53'");
            var api = new ModrinthService();
            var rows = await BuildAnalyzer.AnalyzeAsync(r,new(){Template=""},new(),api,_=>{},default,false);
            Assert(rows.Single(x=>x.Id=="demo").Route == BuildAnalyzer.Sinytra && !rows.Single(x=>x.Id=="demo").Server,"Fabric専用");
            Assert(rows.Single(x=>x.Id=="example").Route == BuildAnalyzer.Legacy, "旧Forge");
            Assert(rows.Single(x=>x.Id=="universal").Route == BuildAnalyzer.Normal, "共通JARのローダーとMOD版判定");
            Assert(rows.Single(x=>x.Id=="distanthorizons").Route == BuildAnalyzer.Blocked, "禁止");
            Assert(BuildAnalyzer.Route(r,"1.20.1","Forge",true)==BuildAnalyzer.Native,"通常版優先");
            Assert(BuildAnalyzer.Route(r,"1.20.1","Fabric",false)==BuildAnalyzer.Unsupported,"複数段変換なし");
            var draft = new BuildDraft(r,Path.Combine(temp.FullName,"draft"));
            bool asked = false;
            try
            {
                await new BuildInstaller(api,_=>{},_=>{asked=true;return false;}).ComposeAsync(draft,rows,[],new Progress<SyncProgressInfo>(),default);
                throw new Exception("互換性MOD導入に同意なし");
            }
            catch(OperationCanceledException) {}
            Assert(asked && File.Exists(Path.Combine(draft.Client,"mods","1.20.1","example-1.20.1.jar")) &&
                !File.Exists(Path.Combine(draft.Client,"mods","hidden.jar")),"互換MODの同意・配置・除外");
            Assert(ModHistoryScanner.Scan(draft.Client).Jars.Any(j=>j.File.Compatibility?.Contains("1.20.1")==true),"履歴に旧版");
            Assert(PackBuilder.FailedJar("loading failed: example.jar",["example.jar"])=="example.jar","失敗JAR検出");
            r.Existing = Directory.CreateDirectory(Path.Combine(temp.FullName,"original")).FullName;
            File.WriteAllText(Path.Combine(r.Existing,"server.properties"),"");
            Jar(Path.Combine(r.Existing,"mods","direct-old.jar"),"META-INF/neoforge.mods.toml","[[mods]]\nmodId='direct'");
            var settings = new BuildPreferences { Template="" };
            var imported = await BuildAnalyzer.AnalyzeAsync(r,settings,new(),api,_=>{},default,false);
            Assert(imported.Single(m=>m.Id=="direct").Server && !imported.Single(m=>m.Id=="example").Server,"既存の配置");
            settings.Recipes.Add(r);
            File.Delete(Path.Combine(mods,"direct.jar"));
            Jar(Path.Combine(mods,"next.jar"),"META-INF/neoforge.mods.toml","[[mods]]\nmodId='next'");
            var updated = await BuildAnalyzer.AnalyzeAsync(r,settings,new(),api,_=>{},default,false);
            Assert(updated.All(m=>m.Id!="direct") && updated.Single(m=>m.Id=="next").Server,"元パックの削除と追加を反映");
            if (Environment.GetEnvironmentVariable("CRAFTSYNC_ANALYZE") is string source)
            {
                var live = TestRecipe(temp);
                live.Source = source;
                var readOnly = await BuildAnalyzer.AnalyzeAsync(live,new(){Template=""},new(),api,_=>{},default,false);
                Console.WriteLine(string.Join(", ",readOnly.GroupBy(x=>x.Route).Select(g=>$"{g.Key} {g.Count()}")));
                foreach (var m in readOnly.Where(m=>m.Route!=BuildAnalyzer.Normal).Take(12))
                    Console.WriteLine($"{m.File} {m.Loader} {m.Mc} {m.Route}");
            }
        }
        finally { temp.Delete(true); }
    }


    public static async Task DashboardAsync()
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var r = new BuildRecipe { Base = @"D:\Test",Name = "Test" };
        await BuildDashboard.RegisterAsync(r,"http://127.0.0.1:9080",default,client);
        Assert(handler.Payload.Contains("add_profile") && handler.Payload.Contains("run.bat"),"追加");
        handler.Id = r.ProfileId;
        await BuildDashboard.RegisterAsync(r,"http://127.0.0.1:9080",default,client);
        Assert(handler.Payload.Contains("changes") && !handler.Payload.Contains("add_profile"),"差分更新");
    }

    sealed class Handler : HttpMessageHandler
    {
        public string Payload = "", Id = "other";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
        {
            if (req.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) {Content = JsonContent.Create(new {tree = new[] {
                    new {label="servers", children = new[] {new { children = new[] {new {label="id",value=Id} } } } } } })};
            Payload = await req.Content!.ReadAsStringAsync(token);
            return new(HttpStatusCode.OK) {Content = JsonContent.Create(new {config_error=""})};
        }
    }

    public static async Task DependenciesAsync()
    {
        var temp = Directory.CreateTempSubdirectory("CraftDeps-");
        try
        {
            var r = TestRecipe(temp);
            var source = Directory.CreateDirectory(Path.Combine(r.Source,"mods")).FullName;
            if (Environment.GetEnvironmentVariable("CRAFTSYNC_DEPENDENCY_SAMPLE") is string sample)
            {
                foreach (var pattern in new[] {"Draconic-Evolution-*.jar","Mekanism-1.20.1-*.jar","MekanismWeapons-*.jar"})
                {
                    string jar = Directory.GetFiles(sample,pattern).Single();
                    File.Copy(jar,Path.Combine(source,Path.GetFileName(jar)));
                }
            }
            else
            {
                Jar(Path.Combine(source,"de.jar"),"META-INF/mods.toml","[[mods]]\nmodId='draconicevolution'\nversion='3.1.2.621'\n" +
                    "[[dependencies.draconicevolution]]\nmodId='codechickenlib'\nversionRange='[4.4.0,5.0.0)'\n" +
                    "[[dependencies.draconicevolution]]\nmodId='brandonscore'\nversionRange='[3.2.1.+,)'");
                Jar(Path.Combine(source,"mek.jar"),"META-INF/mods.toml","[[mods]]\nmodId='mekanism'\nversion='10.4.16'");
                Jar(Path.Combine(source,"weapons.jar"),"META-INF/mods.toml","[[mods]]\nmodId='mekaweapons'\nversion='3.0'\n" +
                    "[[dependencies.mekaweapons]]\nmodId='mekanism'\nversionRange='10.4.0.14'");
            }
            var api = new ModrinthService();
            var rows = await BuildAnalyzer.AnalyzeAsync(r,new(){Template=""},new(),api,Console.WriteLine,default,false);
            var de = rows.Single(m=>m.Id=="draconicevolution");
            de.Needs.Add(new("2gq0ALnz"));
            de.Needs.Add(new("iFDWVIFV"));
            var draft = new BuildDraft(r,Path.Combine(r.Base,"draft"));
            var progress = new Progress<SyncProgressInfo>();
            await new BuildInstaller(api,Console.WriteLine,_=>false).ComposeAsync(draft,rows,
                ModSidePolicy.Recommended().Where(m=>m.ModName=="gravestone-mod").ToList(),progress,default);
            Assert(!draft.Warnings.Any(),string.Join("\n",draft.Warnings));
            foreach (var dir in new[]{draft.Client,draft.Server})
            {
                var ids = ModHistoryScanner.Scan(dir).Jars.Select(j=>j.File.Id).ToList();
                foreach (var id in new[]{"gravestone","brandonscore","codechickenlib","mekanism","mekaweapons","draconicevolution"})
                    Assert(ids.Count(x=>x==id)==1,id+" 導入件数");
            }
            var retry = new BuildDraft(r,Path.Combine(r.Base,"retry"));
            Directory.CreateDirectory(Path.Combine(retry.Server,"mods"));
            var builder=new PackBuilder(new(){Retries=1},api,Console.WriteLine,_=>false,progress);
            const string error="Mod ID: 'brandonscore', Requested by: 'draconicevolution', Expected range: '[3.2.1.+,)', Actual version: '[MISSING]'\n" +
                "Mod ID: 'codechickenlib', Requested by: 'draconicevolution', Expected range: '[4.4.0,5.0.0)', Actual version: '[MISSING]'";
            Assert(await builder.RepairAsync(retry,true,error,default) && retry.Repairs.Count==1 &&
                ModHistoryScanner.Scan(retry.Server).Jars.Count==2 && !await builder.RepairAsync(retry,true,error,default),"一度の修正で複数の前提を補完");
        }
        finally { temp.Delete(true); }
    }

    public static async Task NetworkAsync()
    {
        var root = Directory.CreateTempSubdirectory("CraftBuildNet-");
        try
        {
            var r = TestRecipe(root);
            var progress = new Progress<SyncProgressInfo>();
            string java = await BuildRuntime.JavaAsync(r,progress,default);
            Console.WriteLine("Java " + java);
            var server = root.CreateSubdirectory("Installer").FullName;
            await new LoaderInstallerService {JavaPath = java}.InstallServerAsync(server,r.Minecraft,r.Loader,r.Version, default);
            BuildRuntime.WriteBat(server,r,java);
            Console.WriteLine("Forge win_args.txt OK");
            await BuildInstaller.DownloadLegacyAsync(root.FullName,default);
            var install = new BasicModImportService();
            var result = await install.ImportAsync(r.Source,r.Minecraft,"Fabric",["modmenu"]);
            Assert(result.Any(m=>m.Changed),"Fabric mod");
            var api = new ModrinthService();
            var rows = await BuildAnalyzer.AnalyzeAsync(r,new(){Template=""},new(),api,Console.WriteLine,default);
            var fabric = rows.Single(m=>m.Id=="modmenu");
            Assert(fabric.Route == BuildAnalyzer.Sinytra,"Sinytra");
            var draft = new BuildDraft(r,Path.Combine(r.Base,"draft"));
            await new BuildInstaller(api,Console.WriteLine,_=>true).ComposeAsync(draft,[fabric],[],progress,default);
            Assert(Directory.GetFiles(Path.Combine(draft.Client,"mods"),"connector*.jar").Length > 0,"Connector");
        }
        finally { root.Delete(true); }
    }
}
