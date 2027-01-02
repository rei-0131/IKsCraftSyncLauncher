using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public sealed class PackBuilder(BuildPreferences options, ModrinthService api, Action<string> log,
    Func<string,bool> confirm, IProgress<SyncProgressInfo> progress)
{
    private static string Previous(BuildRecipe r) => Directory.Exists(r.Server) ? r.Server : r.Existing;

    public async Task<BuildDraft> BuildAsync(BuildRecipe r, List<BuildMod> rows, List<BasicModEntry> choices, CancellationToken token,
        string? restore = null)
    {
        BuildFiles.Validate(r,options.Template,restore != null);
        if (restore != null && restore!=r.Live && !BuildFiles.Backups(r).Contains(restore))
            throw new InvalidDataException("復元元が無効です。");
        if (restore == null && BuildFiles.Difference(r,BuildFiles.Snapshot(r.Source,token)) != "")
            throw new InvalidOperationException("解析後に元パックが変更されました。再解析してください。");
        var prior = Previous(r);
        if (prior != "") BuildFiles.EnsureStopped(prior);
        Directory.CreateDirectory(r.Base);
        File.WriteAllText(Path.Combine(r.Base,".craftsync-build"),r.Id);
        string root = Path.Combine(r.Base,"Drafts",Guid.NewGuid().ToString("N"));
        var draft = new BuildDraft(r,root) { ServerState = BuildFiles.Inventory(prior), Restored = restore != null };
        Directory.CreateDirectory(draft.Server);
        Directory.CreateDirectory(draft.Client);
        log("作業先  " + root);
        if (restore != null)
        {
            if(restore==r.Live)
            {
                RevisionTools.RestoreVerified(draft,token);
                draft.ModsOnly=true;
            }
            else
            {
                BuildFiles.CopyTree(Path.Combine(restore,"Client"), draft.Client,token);
                BuildFiles.CopyTree(Path.Combine(restore,"Server"),draft.Server,token);
            }
            var routes = Path.Combine(restore,"routes.json");
            if (File.Exists(routes))
                foreach (var item in JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(routes))!)
                    draft.Routes.Add(item.Key,item.Value);
        }
        else
        {
            foreach (var dir in PackSyncPolicy.Folders.Skip(1))
            {
                var source = Path.Combine(r.Source,dir);
                BuildFiles.CopyTree(source,Path.Combine(draft.Client,dir),token,f=> BuildFiles.IncludeAsset(dir+"/"+f,false));
                BuildFiles.CopyTree(source,Path.Combine(draft.Server,dir),token,f=> BuildFiles.IncludeAsset(dir+"/"+f,true));
                if (prior == "" || dir is "shaderpacks" or "resourcepacks") continue;
                BuildFiles.CopyTree(Path.Combine(prior,dir),Path.Combine(draft.Server,dir),token, f =>
                {
                    string relative = Path.Combine(dir,f);
                    // Preserve server overrides, but let changed common files follow the source.
                    return !File.Exists(Path.Combine(r.Source,relative)) && !File.Exists(Path.Combine(r.Client,relative)) ||
                        dir == "config" && (!File.Exists(Path.Combine(r.Client,relative)) ||
                        !SameBytes(Path.Combine(prior,relative),Path.Combine(r.Client,relative)));
                });
            }
            foreach (string name in PackSyncPolicy.RootInitialSettingFiles)
                if (File.Exists(Path.Combine(r.Source,name))) BuildFiles.Copy(Path.Combine(r.Source,name), Path.Combine(draft.Client,name),token);
            var template = prior == "" ? options.Template : prior;
            if (!File.Exists(Path.Combine(template,"server.properties"))) throw new FileNotFoundException("標準設定の server.properties がありません。");
            BuildRuntime.WriteProperties(draft.Server, template,r.Port,prior != "");
            await new BuildInstaller(api,log,confirm).ComposeAsync(draft,rows,choices,progress,token);
        }
        token.ThrowIfCancellationRequested();
        var java = await BuildRuntime.JavaAsync(r,progress,token);
        log("使用する Java  " + java);
        if (restore == null)
            await new LoaderInstallerService {JavaPath = java, Progress = progress}
                .InstallServerAsync(draft.Server,r.Minecraft,r.Loader,r.Version,token);
        BuildRuntime.WriteBat(draft.Server,r,java);
        File.WriteAllText(Path.Combine(draft.Server,"eula.txt"),"eula=true\r\n");
        await CheckAsync(draft,java,token);
        return draft;
    }

    private static bool SameBytes(string a, string b)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        using var x = File.OpenRead(a);
        using var y = File.OpenRead(b);
        return System.Security.Cryptography.SHA256.HashData(x).SequenceEqual(System.Security.Cryptography.SHA256.HashData(y));
    }

    public static string? FailedJar(string output, IEnumerable<string> files)
    {
        var names = files.Select(Path.GetFileName).OfType<string>().ToList();
        foreach (var line in output.Split('\n').Reverse())
        {
            if (!Regex.IsMatch(line, @"(?i)failed|error|quarantined|invalid dist|missing|failure|exception|incompatible|skipped")) continue;
            var match = names.Where(file => line.Contains(file,StringComparison.OrdinalIgnoreCase)).ToArray();
            if (match.Length == 1) return match[0];
        }
        return null;
    }

    private async Task<bool> OfferConnectorUpdateAsync(BuildDraft draft, string root, string error, CancellationToken token)
    {
        if (!error.Contains("connector",StringComparison.OrdinalIgnoreCase)) return false;
        var r = draft.Recipe;
        foreach (var old in Directory.GetFiles(Path.Combine(root,"mods"),"*connector-*.jar"))
        {
            string file = Path.GetFileName(old);
            bool legacy = file.StartsWith("legacyconnector-",StringComparison.OrdinalIgnoreCase);
            if (!legacy && !file.StartsWith("connector-",StringComparison.OrdinalIgnoreCase)) continue;
            string name = legacy ? BuildAnalyzer.Legacy : BuildAnalyzer.Sinytra;
            if (draft.Repairs.Any(s=>s.StartsWith(name+" 更新"))) continue;
            string version, release = "";
            if (legacy)
            {
                if (!Version.TryParse(Path.GetFileNameWithoutExtension(file)["legacyconnector-".Length..],out var current)
                    || current >= Version.Parse(BuildInstaller.LegacyRelease)) continue;
                version = BuildInstaller.LegacyRelease;
            }
            else
            {
                var versions = await api.GetVersionsAsync("u58R1TMW",r.Minecraft,r.Loader,token);
                string hash;
                using (var stream = File.OpenRead(old))
                    hash = Convert.ToHexStringLower(await System.Security.Cryptography.SHA512.HashDataAsync(stream,token));
                var current = versions.FirstOrDefault(v=>v.File.Sha512.Equals(hash,StringComparison.OrdinalIgnoreCase));
                if (current == null) continue;
                var newer = ModrinthService.SelectBestVersion(versions.Where(v=>v.PublishedUtc>current.PublishedUtc));
                if (newer == null) continue;
                version = newer.VersionNumber;
                release = newer.VersionId;
            }
            log($"{name} 更新候補  {file} → {version}");
            if (!confirm($"起動失敗時のログに Connector が含まれています。\n{file}\n\n生成先の {name} を {version} に更新して再試行しますか？")) continue;
            foreach (var folder in new[] {draft.Server,draft.Client})
            {
                var dir = Path.Combine(folder,"mods");
                var original = Path.Combine(dir,file);
                if (!File.Exists(original)) continue;
                string to = Path.Combine(draft.Directory,"Excluded",Path.GetRelativePath(draft.Directory,original));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(original,to);
                if (legacy) await BuildInstaller.DownloadLegacyAsync(dir,token);
                else
                {
                    var importer = new BasicModImportService(api) { RequestedVersions = new() { ["u58R1TMW"] = release }, PreserveExisting = true };
                    var results = await importer.ImportAsync(folder,r.Minecraft,r.Loader,["u58R1TMW"],progress,token,
                        folder == draft.Server ? ModTarget.Server : ModTarget.Client,r.Version);
                    token.ThrowIfCancellationRequested();
                    if (!results.Any(x=>x.ModName=="u58R1TMW" && x.Changed))
                        throw new InvalidDataException("Connector の更新に失敗しました。再構築してください。");
                }
            }
            draft.Repairs.Add($"{name} 更新 {version}");
            return true;
        }
        return false;
    }

    public static BuildDependency? MissingDependency(string error) => MissingDependencies(error).FirstOrDefault();

    internal static List<BuildDependency> MissingDependencies(string error)
    {
        var forge = Regex.Matches(error,
            @"(?i)Mod ID:\s*'([\w-]+)',\s*Requested by:\s*'([\w-]+)',\s*Expected range:\s*'([^'\r\n]*)',\s*Actual version:\s*'\[MISSING\]'");
        if (forge.Count > 0 || error.Contains("Actual version:",StringComparison.OrdinalIgnoreCase))
            return forge.Select(m=>new BuildDependency(m.Groups[1].Value,m.Groups[3].Value)).Distinct().ToList();
        var clean = Regex.Replace(error,@"(?:§|ﾂｧ)[0-9a-fk-or]","",RegexOptions.IgnoreCase);
        var missing = Regex.Matches(clean,@"(?i)\brequires\s+(?:mod\s+)?['""]?([a-z][\w-]{1,63})['""]?\s+(?:version|[0-9]|of|or)");
        return missing.Select(m=>new BuildDependency(m.Groups[1].Value)).Distinct().ToList();
    }

    internal async Task<bool> RepairAsync(BuildDraft draft, bool server, string error, CancellationToken token)
    {
        var root = server ? draft.Server : draft.Client;
        var files = BuildFiles.Files(Path.Combine(root,"mods")).Where(f=>f.EndsWith(".jar",StringComparison.OrdinalIgnoreCase)).ToList();
        if (draft.Repairs.Count >= options.Retries || Regex.IsMatch(error,
            @"(?i)OutOfMemoryError|Could not reserve enough space|UnsupportedClassVersionError|BindException")) return false;
        var missing = MissingDependencies(error);
        if (missing.Count > 0)
        {
            var r = draft.Recipe;
            var target = server ? ModTarget.Server : ModTarget.Client;
            var excluded = draft.Exclusions.GetValueOrDefault(target) ?? [];
            var importer = new BasicModImportService(api) { PreserveExisting = true, ExcludedProjects = excluded };
            var requests = new HashSet<string>();
            foreach (var dep in missing)
            {
                log($"{target.Label()}の前提MODが不足  {dep.Id} {dep.Range}");
                if (!r.Dependencies || dep.Id is "minecraft" or "forge" or "neoforge" or "java" or "fabricloader" or
                    "connector" or "legacyconnector" || ModExclusion.IsBlocked(dep.Id)) continue;
                var reference = BuildInstaller.Alias(dep.Id);
                if (excluded.Contains(reference)) continue;
                if (dep.Id == reference) importer.DependencyIds.Add(dep.Id);
                importer.RequireRange(reference,dep.Range,r.Minecraft);
                requests.Add(reference);
            }
            if (requests.Count == 0) return false;
            var fixes = await importer.ImportAsync(root,r.Minecraft,r.Loader,requests,progress,token,target,r.Version);
            token.ThrowIfCancellationRequested();
            foreach (var fix in fixes.Where(x=>!x.Changed))
                log($"前提MODの確認  {fix.ModName}  {fix.Status}  {fix.Message}");
            var added = fixes.Where(x=>x.Changed).Select(x=>x.FileName + " " + x.Source).ToList();
            if (added.Count == 0) return false;
            draft.Repairs.Add($"{target.Label()}の前提MODを修正  " + string.Join("、",added));
            log(draft.Repairs.Last());
            return true;
        }
        if (error.Contains("Actual version:",StringComparison.OrdinalIgnoreCase)) return false;
        if (await OfferConnectorUpdateAsync(draft,root,error,token)) return true;
        var file = FailedJar(error, files);
        if (file == null || files.Count(f => Path.GetFileName(f) == file) != 1) return false;
        bool sideOnly = server && error.Contains("invalid dist DEDICATED_SERVER",StringComparison.OrdinalIgnoreCase);
        if (!confirm($"読み込み失敗の候補  {file}\n\n{(sideOnly ? "サーバー" : "両方の生成先")}からこのJARを退避し、再テストしますか？\n元パックは変更しません。")) return false;
        foreach (string dir in sideOnly ? new[] {draft.Server} : new[] {draft.Server,draft.Client})
            foreach (string path in BuildFiles.Files(Path.Combine(dir,"mods")).Where(f => Path.GetFileName(f) == file).ToList())
            {
                string to = Path.Combine(draft.Directory,"Excluded", Path.GetRelativePath(draft.Directory,path));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(path,to);
            }
        draft.Repairs.Add((sideOnly ? "サーバーのみ退避 " : "承認済み除外 ") + file);
        log(draft.Repairs.Last());
        return true;
    }

    private async Task CheckAsync(BuildDraft draft, string java, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            foreach(var root in new[]{draft.Server,draft.Client})
                foreach(var jar in BuildFiles.Files(Path.Combine(root,"mods")).Where(ModDistribution.Jar))
                { token.ThrowIfCancellationRequested(); PackAudit.Inspect(jar); }
            log("サーバーテスト開始  修正 " + draft.Repairs.Count + " / " + options.Retries);
            try
            {
                string work = await BuildRuntime.TestServerAsync(draft, java, log,token);
                if (draft.Routes.Values.Any(s=>s.StartsWith(BuildAnalyzer.Legacy)) &&
                    BuildFiles.Files(Path.Combine(draft.Server,"mods")).Any(f=>Path.GetFileName(f).StartsWith("legacyconnector-",StringComparison.OrdinalIgnoreCase)) &&
                    !File.Exists(Path.Combine(work,"logs","legacyconnector-report.txt")))
                    draft.Warnings.Add("サーバーで Legacy Connector のレポートを確認できません。");
                draft.ServerPassed = true;
                break;
            }
            catch (InvalidDataException e)
            {
                if (draft.Repairs.Count < options.Retries && !draft.Repairs.Contains("テスト用ポートを再割り当て") &&
                    Regex.IsMatch(e.Message,@"(?i)failed to bind to port|address already in use"))
                {
                    draft.Repairs.Add("テスト用ポートを再割り当て");
                    log(draft.Repairs.Last());
                    continue;
                }
                if (draft.Repairs.Count >= options.Retries || !await RepairAsync(draft,true,e.Message,token))
                {
                    if (MissingDependency(e.Message) is { } missing)
                        throw new InvalidDataException($"サーバーの前提MODを確認してください。{missing.Id} {missing.Range}\n" +
                            e.Message.Split('\n')[0] + @"\logs\latest.log",e);
                    if(!Regex.IsMatch(e.Message,@"(?i)OutOfMemoryError|BindException|UnsupportedClassVersionError") &&
                        confirm("依存関係を考慮し、一時サーバーで MOD の切り分けを実行しますか？ 最大8回の試験を行います。構成は変更しません。"))
                    {
                        var result=await PackAudit.Isolate(draft,java,log,token);
                        throw new InvalidDataException(result,e);
                    }
                    throw;
                }
            }
        }
        draft.CheckedHash = BuildFiles.Signature(draft,token);
        log("クライアント確認用プロフィールを準備中");
        await BuildRuntime.PrepareClientAsync(draft,java,progress,token);
        log("今回のテスト  " + draft.TrialClient);
        log(draft.LaunchMessage);
    }

    // Forge can terminate during bootstrap before creating a crash-reports file.
    // Don't treat a recoverable warning from an unrelated worker as a fatal exit.
    public static string ClientFailure(string text)
    {
        if (!Regex.IsMatch(text, @"(?im)failed to load mods|crash report saved|mod loading has failed|" +
            @"exception in thread ""(?:main|render thread)""|\[(?:main|render thread)/[A-Z]+\][^\r\n]*ThreadGroup:uncaughtException:"))
            return "";
        if (text.Contains("BoolEntry.withWarning",StringComparison.Ordinal) &&
            text.Contains("mr_toad_palladium",StringComparison.Ordinal))
            return "Palladium と ToadLib の版が一致しません。Forge 1.20.1 用の ToadLib 1.3.5 で再構築してください。";
        var causes = Regex.Matches(text,@"(?im)Caused by:\s*([^\r\n]+)");
        return causes.Count == 0 ? "MODの読み込み中にゲームが異常終了しました。" : causes[^1].Groups[1].Value;
    }

    internal async Task<string> ReadTrialLogAsync(BuildDraft draft, LauncherService launcher, CancellationToken token)
    {
        string path = draft.ClientLog;
        string lastMessage = "";
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string message;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.LastWriteTimeUtc < draft.RegisteredUtc)
            {
                var problem = launcher.ProfileMismatch(draft.TrialProfile,draft.TrialClient,draft.TrialVersion);
                if (problem != null)
                    throw new InvalidOperationException(problem + "\nゲームと公式ランチャーを完全に終了し、「再登録・起動」を押してください。再構築は不要です。");
                message = $"起動待ちです。公式ランチャーで「CraftSync - {draft.TrialProfile}」をプレイしてください。";
                if (draft.RegisteredUtc == default)
                    throw new InvalidOperationException(draft.LaunchMessage + "\n公式ランチャーを終了し、「再登録・起動」を押してください。");
            }
            else
            {
                try
                {
                    using var reader = new StreamReader(new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None));
                    return await reader.ReadToEndAsync(token);
                }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
                {
                    message = "ゲームの終了待ちです。タイトル画面でゲームを終了すると、自動でログを確認します。";
                }
            }
            if (message != lastMessage)
            {
                log(message);
                progress.Report(SyncProgressInfo.Stage(message + "「中止」で待機を解除できます。"));
                lastMessage = message;
            }
            await Task.Delay(1000,token);
        }
    }

    public async Task<bool> CheckClientAsync(BuildDraft draft, CancellationToken token)
    {
        string work = draft.TrialClient;
        string path = draft.ClientLog;
        string logText = await ReadTrialLogAsync(draft,new LauncherService(),token);
        var failures = BuildRuntime.ReadFailures(work);
        string? crash = Directory.Exists(Path.Combine(work,"crash-reports"))
            ? Directory.GetFiles(Path.Combine(work,"crash-reports"),"*.txt")
                .Where(p=>File.GetLastWriteTimeUtc(p)>=draft.RegisteredUtc)
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        string failure = ClientFailure(logText);
        if (crash != null || failures != "" || failure != "")
        {
            string error = failures + "\n" + logText + (crash == null ? "" : "\n" + crash + "\n" + await File.ReadAllTextAsync(crash,token));
            if (draft.Repairs.Count >= options.Retries || !await RepairAsync(draft,false,error,token))
                throw new InvalidDataException($"クライアントの起動失敗を検出しました。\n{failure}\n{path}\n{error}");
            draft.ServerPassed = false;
            await CheckAsync(draft,await BuildRuntime.JavaAsync(draft.Recipe,progress,token),token);
            return false;
        }
        foreach (var route in draft.Routes.Values.Distinct())
            if (!logText.Contains(route.StartsWith(BuildAnalyzer.Legacy) ? "legacyconnector" : "connector",StringComparison.OrdinalIgnoreCase))
                draft.Warnings.Add(route + " の読み込みがログから確認できません。");
        return true;
    }

    public static void PreserveServer(BuildDraft draft, CancellationToken token)
    {
        var prior = Previous(draft.Recipe);
        if (prior.Length == 0) return;
        BuildFiles.EnsureStopped(prior);
        if (BuildFiles.Inventory(prior) != draft.ServerState)
            throw new IOException("検証中にサーバーが変更されました。停止後に再構築してください。");
        if (draft.Restored) return;
        BuildFiles.CopyTree(prior,draft.Server,token,relative =>
        {
            var top = relative.Split(Path.DirectorySeparatorChar)[0];
            if (PackSyncPolicy.Folders.Contains(top,StringComparer.OrdinalIgnoreCase)) return false;
            if (top is "libraries" or "versions" or ".fabric" or ".craftsync" or "logs" or "crash-reports" or "cache") return false;
            return !File.Exists(Path.Combine(draft.Server,relative)) &&
                (relative != top || !(top.EndsWith(".jar",StringComparison.OrdinalIgnoreCase) || top.EndsWith(".bat",StringComparison.OrdinalIgnoreCase)));
        });
    }
}
