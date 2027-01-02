using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public static class BuildRuntime
{
    public static int Major(string mc)
    {
        var v = Version.Parse(mc);
        return v >= new Version(1,20,5) ? 21 : v >= new Version(1,18) ? 17 : v >= new Version(1,17) ? 16 : 8;
    }

    public static async Task<string> JavaAsync(BuildRecipe recipe, IProgress<SyncProgressInfo> progress, CancellationToken token)
    {
        int major = Major(recipe.Minecraft);
        var runtime = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IKsCraftSyncLauncher","Java", major.ToString());
        var candidates = new List<string> {recipe.Java, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Java", $"jdk-{major}", "bin","java.exe")};
        foreach (string root in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Java"),
            runtime, Path.Combine(AppContext.BaseDirectory,"java-runtime"), Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData),".minecraft","runtime") })
            if (Directory.Exists(root)) candidates.AddRange(Directory.GetFiles(root, "java.exe", SearchOption.AllDirectories));
        if (Environment.GetEnvironmentVariable("JAVA_HOME") is string home) candidates.Add(Path.Combine(home, "bin","java.exe"));
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(Path.IsPathFullyQualified))
            candidates.Add(Path.Combine(dir,"java.exe"));
        foreach (string path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !Path.GetFileName(path).Equals("java.exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (await JavaService.GetJavaMajorVersionAsync(path, token) == major) return path;
        }
        await new JavaService().DownloadAndExtractJavaAsync(progress, major, token, runtime);
        return Directory.GetFiles(runtime, "java.exe", SearchOption.AllDirectories).OrderBy(s => s.Length).First();
    }

    public static readonly string[] Flags = [
        "-XX:+UseG1GC","-XX:+ParallelRefProcEnabled","-XX:MaxGCPauseMillis=200","-XX:+UnlockExperimentalVMOptions",
        "-XX:+DisableExplicitGC","-XX:+AlwaysPreTouch","-XX:G1NewSizePercent=30","-XX:G1MaxNewSizePercent=40",
        "-XX:G1HeapRegionSize=8M","-XX:G1ReservePercent=20","-XX:G1HeapWastePercent=5","-XX:G1MixedGCCountTarget=4",
        "-XX:InitiatingHeapOccupancyPercent=15","-XX:G1MixedGCLiveThresholdPercent=90","-XX:G1RSetUpdatingPauseTimePercent=5",
        "-XX:SurvivorRatio=32","-XX:+PerfDisableSharedMem","-XX:MaxTenuringThreshold=1","-XX:MaxMetaspaceSize=1536M",
        "-XX:ReservedCodeCacheSize=512M","-XX:-DontCompileHugeMethods","-Dfile.encoding=UTF-8","-Dsun.jnu.encoding=UTF-8"
    ];

    public static string[] Arguments(string folder, BuildRecipe recipe)
    {
        var args = new List<string> { $"-Xms{recipe.ServerMemory}G", $"-Xmx{recipe.ServerMemory}G" };
        args.AddRange(Flags);
        if (recipe.Loader == "Fabric") args.AddRange(["-jar", "fabric-server-launch.jar"]);
        else
        {
            string lib = recipe.Loader == "Forge" ? "net/minecraftforge/forge/" + recipe.Minecraft + "-" + recipe.Version :
                recipe.Minecraft == "1.20.1" ? "net/neoforged/forge/" + recipe.Minecraft + "-" + recipe.Version :
                "net/neoforged/neoforge/" + recipe.Version;
            string path = "libraries/" + lib + "/win_args.txt";
            if (File.Exists(Path.Combine(folder,path))) args.Add("@" + path);
            else
            {
                var jar = Directory.GetFiles(folder, "forge-*.jar").SingleOrDefault();
                if (jar == null || !Regex.IsMatch(Path.GetFileName(jar), @"^forge-[a-zA-Z0-9+_.-]+\.jar$"))
                    throw new InvalidDataException("起動引数ファイルがありません " + path);
                args.AddRange(["-jar", Path.GetFileName(jar)]);
            }
        }
        return args.ToArray();
    }

    public static void WriteBat(string folder, BuildRecipe recipe, string java)
    {
        if (java.IndexOfAny(['\r','\n','"','%','!']) >= 0) throw new IOException("Java パスに BAT で使用できない文字があります。");
        var text = "@echo off\r\ncd /d \"%~dp0\"\r\n\"" + java + "\" ^\r\n" +
            string.Join(" ^\r\n", Arguments(folder, recipe)) + " %*\r\npause\r\n";
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var code = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        File.WriteAllText(Path.Combine(folder, "run.bat"), text, Encoding.GetEncoding(code, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback));
    }

    public static Dictionary<string,string> ReadProperties(string folder)
    {
        string path = Path.Combine(folder, "server.properties");
        var properties = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(path))
            foreach (string line in File.ReadLines(path))
            {
                var parts = line.Split('=',2);
                if (parts.Length == 2 && !line.StartsWith('#')) properties[parts[0].Trim()] = parts[1];
            }
        return properties;
    }

    public static void WriteProperties(string destination, string template, int port, bool existing = false, bool test = false)
    {
        var p = ReadProperties(template);
        if (!existing)
        {
            foreach (var key in new[] { "rcon.password","resource-pack","resource-pack-sha1","resource-pack-id","server-ip",
                "level-name","level-seed","motd","management-server-secret","text-filtering-config" }) p.Remove(key);
            p["view-distance"] = p["simulation-distance"] = "10";
            p["enable-rcon"] = "false";
        }
        p["server-port"] = port.ToString();
        if (test)
        {
            p["server-ip"] = "127.0.0.1";
            p["level-name"] = "craftsync-test";
            p["enable-rcon"] = p["enable-query"] = p["enable-jmx-monitoring"] = p["management-server-enabled"] = "false";
            p.Remove("rcon.password");
        }
        File.WriteAllLines(Path.Combine(destination, "server.properties"), p.Select(kv => kv.Key+"="+kv.Value));
    }

    public static async Task<string> TestServerAsync(BuildDraft draft, string java, Action<string> log, CancellationToken token, HashSet<string>? skip=null)
    {
        string work = Path.Combine(draft.Trial, "Server-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        BuildFiles.CopyTree(draft.Server, work, token, f =>
        {
            if(skip?.Contains(f)==true) return false;
            var top = f.Split(Path.DirectorySeparatorChar)[0];
            return PackSyncPolicy.Folders.Contains(top, StringComparer.OrdinalIgnoreCase) ||
                top is "libraries" or "versions" or ".fabric" or "eula.txt" ||
                top == f && f.EndsWith(".jar",StringComparison.OrdinalIgnoreCase);
        });
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        WriteProperties(work,draft.Server,port,true,true);
        var start = new ProcessStartInfo(java) { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment.Remove("CURSEFORGE_API_KEY");
        foreach (string arg in Arguments(work,draft.Recipe)) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("nogui");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var process = new Process { StartInfo = start };
        var tail = new Queue<string>();
        void Read(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            lock (tail)
            {
                tail.Enqueue(e.Data);
                if (tail.Count > 300) tail.Dequeue();
            }
            if (e.Data.Contains("Done (") && e.Data.Contains("For help")) done.TrySetResult();
        }
        process.OutputDataReceived += Read;
        process.ErrorDataReceived += Read;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            var exit = process.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(done.Task, exit) == done.Task)
            {
                log("サーバー起動を確認。テストワールドを停止中");
                await process.StandardInput.WriteLineAsync("stop");
            }
            await exit;
            var failures = ReadFailures(work);
            if (!done.Task.IsCompletedSuccessfully || process.ExitCode != 0 || failures.Length > 0)
            {
                var output = string.Join('\n',tail);
                File.WriteAllText(Path.Combine(work,"console-tail.txt"),output);
                string latest = Path.Combine(work,"logs","latest.log");
                if (File.Exists(latest))
                {
                    var lines = File.ReadLines(latest).Where(line=>Regex.IsMatch(line,
                        @"(?i)Expected range:|/FATAL\]|/ERROR\]|Caused by:|Failure message:")).TakeLast(80);
                    output = latest + "\n" + string.Join('\n',lines) + "\n" + output;
                }
                var reports = Path.Combine(work,"crash-reports");
                if (Directory.Exists(reports) && Directory.GetFiles(reports,"*.txt").MaxBy(File.GetLastWriteTimeUtc) is string crash)
                    output += "\n" + crash + "\n" + string.Join('\n',File.ReadLines(crash).Take(160));
                throw new InvalidDataException("起動失敗 " + work + "\n" + failures + "\n" + output);
            }
            return work;
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            lock (tail)
                throw new TimeoutException("サーバーテストが15分でタイムアウトしました。\n" + work + "\n" + string.Join('\n',tail),ex);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
            // Keep diagnostics, remove only scratch data in this invocation's server sandbox.
            if (process.HasExited)
            {
                try
                {
                    _ = BuildFiles.Files(work).Count();
                    foreach (var dir in Directory.GetDirectories(work))
                        if (Path.GetFileName(dir) is not ("logs" or "crash-reports")) Directory.Delete(dir,true);
                    foreach (var file in Directory.GetFiles(work,"*.jar")) File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { log("サーバーテスト用ファイルの整理を保留  " + ex.Message); }
            }
        }
    }

    public static string ReadFailures(string folder)
    {
        var path = Path.Combine(folder,"logs","legacyconnector-report.txt");
        if (!File.Exists(path)) return "";
        return string.Join('\n',File.ReadLines(path).Where(line => Regex.IsMatch(line,
            @"(?i)(?:failed|quarantined|missing|skipped).+\.jar|\.jar.*(?:failed|quarantined|missing|skipped)")).Take(30));
    }

    public static async Task PrepareClientAsync(BuildDraft draft, string java, IProgress<SyncProgressInfo> progress, CancellationToken token)
    {
        var r = draft.Recipe;
        var inst = new LoaderInstallerService { JavaPath = java, Progress = progress };
        var id = draft.TrialVersion;
        string versions = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),".minecraft","versions");
        if (!File.Exists(Path.Combine(versions, id, id + ".json")))
        {
            if (r.Loader == "Fabric") await inst.InstallFabricAsync(r.Minecraft,r.Version,token);
            else if (r.Loader == "Forge") await inst.InstallForgeAsync(r.Minecraft,r.Version,token);
            else await inst.InstallNeoForgeAsync(r.Minecraft,r.Version,token);
        }
        string work = draft.TrialClient;
        if (Directory.Exists(work)) Directory.Move(work,work + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        BuildFiles.CopyTree(draft.Client,work,token);
        draft.TrialJava = java;
        RegisterTrial(draft);
    }

    // Retrying the launch must never recreate the trial or discard a successful server test.
    internal static void RegisterTrial(BuildDraft draft, LauncherService? launcher = null, Action? start = null)
    {
        launcher ??= new LauncherService();
        if (!draft.ServerPassed || draft.TrialJava.Length == 0 || !Directory.Exists(Path.Combine(draft.TrialClient,"mods")))
            throw new InvalidOperationException("テスト用構成の準備が完了していません。再構築してください。");
        draft.ClientPassed = false;
        draft.RegisteredUtc = default;
        draft.LaunchError = null;
        try
        {
            launcher.RegisterProfile(draft.TrialProfile,draft.TrialClient,draft.TrialVersion,
                draft.Recipe.ClientMemory,draft.TrialJava);
            draft.RegisteredUtc = DateTime.UtcNow;
            (start ?? launcher.LaunchOfficialLauncher)();
            draft.LaunchMessage = $"公式ランチャーで「CraftSync - {draft.TrialProfile}」をプレイし、タイトル画面に到達してゲームを終了してから「クライアント確認」を押してください。";
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            draft.LaunchMessage = $"{e.Message}\nサーバーテストは完了しています。ゲームと公式ランチャーを終了し、「再登録・起動」を押してください。";
            draft.LaunchError = new InvalidOperationException(draft.LaunchMessage,e);
        }
    }
}
