using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace IKsCraftSyncLauncher.Services
{
    public class LoaderInstallerService
    {
        public IProgress<Models.SyncProgressInfo>? Progress { get; init; }
        public string? JavaPath { get; init; }

        public Task InstallServerAsync(string folder, string mc, string loader, string version, CancellationToken token)
        {
            string url = loader.ToLowerInvariant() switch
            {
                "fabric" => "https://maven.fabricmc.net/net/fabricmc/fabric-installer/1.0.1/fabric-installer-1.0.1.jar",
                "forge" => $"https://maven.minecraftforge.net/net/minecraftforge/forge/{mc}-{version}/forge-{mc}-{version}-installer.jar",
                "neoforge" => GetNeoForgeInstallerUrl(mc, version),
                _ => throw new NotSupportedException(loader)
            };
            Directory.CreateDirectory(folder);
            return InstallAsync(loader, url, jar =>
            {
                var info = CreateJavaStartInfo();
                info.WorkingDirectory = folder;
                info.ArgumentList.Add("-jar");
                info.ArgumentList.Add(jar);
                if (loader.Equals("fabric", StringComparison.OrdinalIgnoreCase))
                    foreach (var arg in new[] { "server", "-mcversion", mc, "-loader", version, "-downloadMinecraft", "-dir", folder })
                        info.ArgumentList.Add(arg);
                else info.ArgumentList.Add("--installServer");
                return info;
            }, token, null);
        }

        private static readonly HttpClient HttpClient = new()
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private static readonly TimeSpan DefaultOperationTimeout = TimeSpan.FromMinutes(15);

        public async Task InstallFabricAsync(
            string mcVersion,
            string loaderVersion,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null)
        {
            const string downloadUrl =
                "https://maven.fabricmc.net/net/fabricmc/fabric-installer/1.0.1/fabric-installer-1.0.1.jar";

            await InstallAsync(
                "Fabric",
                downloadUrl,
                installerPath =>
                {
                    var startInfo = CreateJavaStartInfo();
                    startInfo.ArgumentList.Add("-jar");
                    startInfo.ArgumentList.Add(installerPath);
                    startInfo.ArgumentList.Add("client");
                    startInfo.ArgumentList.Add("-mcversion");
                    startInfo.ArgumentList.Add(mcVersion);
                    startInfo.ArgumentList.Add("-loader");
                    startInfo.ArgumentList.Add(loaderVersion);
                    startInfo.ArgumentList.Add("-noprofile");
                    return startInfo;
                },
                cancellationToken,
                timeout);
        }

        public async Task InstallForgeAsync(
            string mcVersion,
            string loaderVersion,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null)
        {
            string combinedVersion = $"{mcVersion}-{loaderVersion}";
            string downloadUrl =
                $"https://maven.minecraftforge.net/net/minecraftforge/forge/{combinedVersion}/forge-{combinedVersion}-installer.jar";

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string minecraftDirectory = Path.Combine(appData, ".minecraft");
            Directory.CreateDirectory(minecraftDirectory);

            await InstallAsync(
                "Forge",
                downloadUrl,
                installerPath =>
                {
                    var startInfo = CreateJavaStartInfo();
                    startInfo.WorkingDirectory = minecraftDirectory;
                    startInfo.ArgumentList.Add("-jar");
                    startInfo.ArgumentList.Add(installerPath);
                    startInfo.ArgumentList.Add("--installClient");
                    return startInfo;
                },
                cancellationToken,
                timeout);
        }

        public async Task InstallNeoForgeAsync(
            string mcVersion,
            string loaderVersion,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null)
        {
            if (!LoaderInfoService.IsNeoForgeMinecraftVersionSupported(mcVersion))
                throw new NotSupportedException($"Minecraft {mcVersion} に対応するNeoForgeは取得できません。");

            string downloadUrl = GetNeoForgeInstallerUrl(mcVersion, loaderVersion);

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string minecraftDirectory = Path.Combine(appData, ".minecraft");
            Directory.CreateDirectory(minecraftDirectory);

            await InstallAsync(
                "NeoForge",
                downloadUrl,
                installerPath =>
                {
                    var startInfo = CreateJavaStartInfo();
                    startInfo.WorkingDirectory = minecraftDirectory;
                    startInfo.ArgumentList.Add("-jar");
                    startInfo.ArgumentList.Add(installerPath);
                    startInfo.ArgumentList.Add("--installClient");
                    return startInfo;
                },
                cancellationToken,
                timeout);
        }

        public static string GetNeoForgeInstallerUrl(string mcVersion, string loaderVersion)
        {
            if (string.IsNullOrWhiteSpace(loaderVersion))
                throw new ArgumentException("NeoForgeバージョンを指定してください。", nameof(loaderVersion));
            if (!LoaderInfoService.IsNeoForgeMinecraftVersionSupported(mcVersion))
                throw new NotSupportedException($"Minecraft {mcVersion} に対応するNeoForgeは取得できません。");

            bool isLegacy = LoaderInfoService.IsLegacyNeoForge(mcVersion);
            string artifactVersion = isLegacy ? $"{mcVersion}-{loaderVersion}" : loaderVersion;
            string artifactName = isLegacy ? "forge" : "neoforge";
            return $"https://maven.neoforged.net/releases/net/neoforged/{artifactName}/{artifactVersion}/{artifactName}-{artifactVersion}-installer.jar";
        }

        private async Task InstallAsync(
            string loaderName,
            string downloadUrl,
            Func<string, ProcessStartInfo> createStartInfo,
            CancellationToken cancellationToken,
            TimeSpan? timeout)
        {
            TimeSpan effectiveTimeout = timeout ?? DefaultOperationTimeout;
            if (effectiveTimeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout), "タイムアウトは0より大きい値を指定してください。");
            }

            string operationDirectory = Path.Combine(
                Path.GetTempPath(),
                "IKsCraftSync",
                $"loader-{Guid.NewGuid():N}");
            string installerPath = Path.Combine(operationDirectory, "loader-installer.jar");
            Directory.CreateDirectory(operationDirectory);

            using var timeoutSource = new CancellationTokenSource(effectiveTimeout);
            using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutSource.Token);

            try
            {
                Progress?.Report(Models.SyncProgressInfo.Stage($"{loaderName} のチェックサムを取得中", "ローダー確認中"));
                string checksum = await InstallerIntegrity.LoaderChecksumAsync(HttpClient, downloadUrl, linkedSource.Token);
                await DownloadInstallerAsync(downloadUrl, installerPath, linkedSource.Token);
                await using var verified = await InstallerIntegrity.OpenVerifiedAsync(installerPath, checksum, linkedSource.Token);
                linkedSource.Token.ThrowIfCancellationRequested();
                Progress?.Report(Models.SyncProgressInfo.Stage($"{loaderName} インストーラーを実行中", "ローダー導入中"));
                await RunProcessAsync(
                    createStartInfo(installerPath),
                    loaderName,
                    linkedSource.Token);
            }
            catch (OperationCanceledException exception)
                when (!cancellationToken.IsCancellationRequested && timeoutSource.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"{loaderName}のダウンロードまたはインストールがタイムアウトしました。",
                    exception);
            }
            finally
            {
                TryDeleteDirectory(operationDirectory);
            }
        }

        private async Task DownloadInstallerAsync(
            string downloadUrl,
            string installerPath,
            CancellationToken cancellationToken)
        {
            string partialPath = installerPath + $".{Guid.NewGuid():N}.part";

            try
            {
                long? expectedLength = await BuildDownload.GetAsync(HttpClient,downloadUrl,cancellationToken,async (response,t)=>
                {
                    long? length = response.Content.Headers.ContentLength;
                    await using Stream input = await response.Content.ReadAsStreamAsync(t);
                    await using var output = new FileStream(partialPath,FileMode.Create,FileAccess.Write,FileShare.None,
                        81920,FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await ProgressCopy.CopyAsync(input,output,length,Progress,"ローダーのインストーラーをダウンロード中",t);
                    return length;
                });

                long downloadedLength = new FileInfo(partialPath).Length;
                if (downloadedLength == 0 ||
                    (expectedLength.HasValue && downloadedLength != expectedLength.Value))
                {
                    throw new InvalidDataException("ローダーインストーラーのダウンロードが完了していません。");
                }

                // 完全なファイルだけを確定名へ公開するため、途中ファイルは再利用されない。
                File.Move(partialPath, installerPath, overwrite: true);
            }
            finally
            {
                TryDeleteFile(partialPath);
            }
        }

        private ProcessStartInfo CreateJavaStartInfo()
        {
            return new ProcessStartInfo
            {
                FileName = JavaPath ?? JavaService.GetLocalJavaPath(),
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
        }

        private static async Task RunProcessAsync(
            ProcessStartInfo startInfo,
            string loaderName,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            startInfo.Environment.Remove("CURSEFORGE_API_KEY");
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start()) throw new Exception("Javaが見つかりませんでした。");

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                ObserveFault(stdoutTask);
                ObserveFault(stderrTask);
                throw;
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            if (process.ExitCode != 0)
            {
                string detail = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
                if (string.IsNullOrWhiteSpace(detail)) detail = "ログが出力されませんでした。";
                throw new Exception(
                    $"{loaderName}の自動インストール中にエラーが発生しました (コード {process.ExitCode}):\n\n{detail}");
            }
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 終了と競合した場合は何もしない。
            }
        }

        private static void ObserveFault(Task task)
        {
            _ = task.ContinueWith(
                completedTask => _ = completedTask.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // 元の例外を一時ファイル削除失敗で上書きしない。
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch
            {
                // 元の例外やインストール結果を一時ファイル削除失敗で上書きしない。
            }
        }
    }
}
