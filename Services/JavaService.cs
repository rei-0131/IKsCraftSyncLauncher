using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services
{
    public class JavaService
    {
        private static readonly HttpClient HttpClient = new();
        private static readonly TimeSpan VersionCheckTimeout = TimeSpan.FromSeconds(30);

        public static string GetLocalJavaPath()
        {
            string? localJavaPath = FindJavaExecutable(GetRuntimeDirectory());
            return localJavaPath ?? "java";
        }

        public Task<bool> IsJava17OrHigherInstalledAsync(CancellationToken cancellationToken = default)
        {
            return IsJavaVersionOrHigherInstalledAsync(17, cancellationToken);
        }

        public async Task<bool> IsJavaVersionOrHigherInstalledAsync(
            int minimumMajorVersion,
            CancellationToken cancellationToken = default)
        {
            ValidateMajorVersion(minimumMajorVersion);

            try
            {
                // GetLocalJavaPath がローカル runtime を返した場合も、必ず実際に起動して確認する。
                int? installedMajorVersion = await GetJavaMajorVersionAsync(
                    GetLocalJavaPath(),
                    cancellationToken);
                return installedMajorVersion >= minimumMajorVersion;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        public Task DownloadAndExtractJavaAsync(
            IProgress<SyncProgressInfo> progress,
            CancellationToken cancellationToken = default)
        {
            return DownloadAndExtractJavaAsync(progress, 17, cancellationToken);
        }

        public async Task DownloadAndExtractJavaAsync(
            IProgress<SyncProgressInfo> progress,
            int javaMajorVersion,
            CancellationToken cancellationToken = default, string? destination = null)
        {
            ArgumentNullException.ThrowIfNull(progress);
            ValidateMajorVersion(javaMajorVersion);

            string runtimeDirectory = destination ?? GetRuntimeDirectory();
            string baseDirectory = Path.GetDirectoryName(runtimeDirectory)!;
            string operationId = Guid.NewGuid().ToString("N");
            string stagingRoot = Path.Combine(baseDirectory, $".java-runtime-install-{operationId}");
            string zipPath = Path.Combine(stagingRoot, "java.zip");
            string extractedDirectory = Path.Combine(stagingRoot, "extracted");

            Directory.CreateDirectory(stagingRoot);

            try
            {
                progress.Report(SyncProgressInfo.Stage($"Java {javaMajorVersion} の配布情報を取得中", "Java確認中"));
                var (downloadUrl, checksum) = await ResolvePackageAsync(javaMajorVersion, cancellationToken);
                await DownloadJavaArchiveAsync(
                    downloadUrl,
                    zipPath,
                    javaMajorVersion,
                    progress,
                    cancellationToken);

                progress.Report(SyncProgressInfo.Stage("JavaのSHA-256を照合中", "Java確認中"));
                await using var verified = await InstallerIntegrity.OpenVerifiedAsync(zipPath, checksum, cancellationToken);
                await ExtractArchiveAsync(zipPath, extractedDirectory, progress, cancellationToken);
                progress.Report(SyncProgressInfo.Stage($"Java {javaMajorVersion} の動作を確認中", "Java確認中"));

                string? stagedJavaPath = FindJavaExecutable(extractedDirectory);
                if (stagedJavaPath == null)
                {
                    throw new InvalidDataException("ダウンロードしたJava環境に java.exe が見つかりませんでした。");
                }

                int? detectedMajorVersion = await GetJavaMajorVersionAsync(
                    stagedJavaPath,
                    cancellationToken);
                if (detectedMajorVersion != javaMajorVersion)
                {
                    string detected = detectedMajorVersion?.ToString() ?? "不明";
                    throw new InvalidDataException(
                        $"ダウンロードしたJavaを実行確認できませんでした。期待: {javaMajorVersion}, 検出: {detected}");
                }

                cancellationToken.ThrowIfCancellationRequested();

                // 同じボリューム内のディレクトリ名変更で短時間に切り替える。
                // この区間ではキャンセルを受けず、失敗時は旧 runtime を戻す。
                progress.Report(SyncProgressInfo.Stage("Java環境を切り替え中", "Java反映中"));
                ReplaceRuntimeDirectory(extractedDirectory, runtimeDirectory, operationId);
            }
            finally
            {
                TryDeleteDirectory(stagingRoot);
            }
        }

        internal static async Task<(string Url, string Checksum)> ResolvePackageAsync(int major, CancellationToken token)
        {
            ValidateMajorVersion(major);
            string api = $"https://api.adoptium.net/v3/assets/latest/{major}/hotspot?architecture=x64&image_type=jre&os=windows&vendor=eclipse";
            using var data = await BuildDownload.JsonAsync(HttpClient, api, token);
            foreach (var release in data.RootElement.EnumerateArray())
            {
                var binary = release.GetProperty("binary");
                if (release.GetProperty("version").GetProperty("major").GetInt32() != major ||
                    binary.GetProperty("os").GetString() != "windows" || binary.GetProperty("architecture").GetString() != "x64" ||
                    binary.GetProperty("image_type").GetString() != "jre") continue;
                var package = binary.GetProperty("package");
                string? link = package.GetProperty("link").GetString();
                if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
                    !uri.AbsoluteUri.StartsWith($"https://github.com/adoptium/temurin{major}-binaries/releases/download/", StringComparison.Ordinal) ||
                    !uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                string? hash = package.TryGetProperty("checksum", out var checksum) ? checksum.GetString() : null;
                return (uri.AbsoluteUri, InstallerIntegrity.Parse(hash, 64));
            }
            throw new InvalidDataException($"AdoptiumでJava {major}のWindows x64用JREと検証情報を確認できません。");
        }

        private static async Task DownloadJavaArchiveAsync(
            string downloadUrl,
            string zipPath,
            int javaMajorVersion,
            IProgress<SyncProgressInfo> progress,
            CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            using HttpResponseMessage response = await HttpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Java {javaMajorVersion} の配信サーバーからダウンロードできませんでした。" +
                    $" HTTP {(int)response.StatusCode} {response.StatusCode} / URL: {downloadUrl}",
                    null,
                    response.StatusCode);
            }

            long? totalBytes = response.Content.Headers.ContentLength;
            await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken);

            // await using のスコープを分け、展開開始前に出力 stream を必ず閉じる。
            await using (var output = new FileStream(
                zipPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await ProgressCopy.CopyAsync(input, output, totalBytes, progress,
                    $"Java {javaMajorVersion} をダウンロード中", cancellationToken);
            }
        }

        private static async Task ExtractArchiveAsync(
            string zipPath,
            string destinationDirectory,
            IProgress<SyncProgressInfo> progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(destinationDirectory);
            string destinationRoot = Path.GetFullPath(destinationDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            await using var archiveStream = new FileStream(
                zipPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);

            int total = archive.Entries.Count(e => e.Name.Length > 0);
            int completed = 0;
            progress.Report(SyncProgressInfo.Files("Javaを展開中", 0, total));
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string destinationPath = Path.GetFullPath(
                    Path.Combine(destinationDirectory, entry.FullName));
                if (!destinationPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Javaアーカイブ内のパスが不正です: {entry.FullName}");
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                string? parentDirectory = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(parentDirectory)) Directory.CreateDirectory(parentDirectory);

                await using Stream entryStream = entry.Open();
                await using var output = new FileStream(
                    destinationPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await entryStream.CopyToAsync(output, 81920, cancellationToken);
                await output.FlushAsync(cancellationToken);
                progress.Report(SyncProgressInfo.Files("Javaを展開中", ++completed, total, entry.FullName));
            }
        }

        internal static async Task<int?> GetJavaMajorVersionAsync(
            string javaPath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeoutSource = new CancellationTokenSource(VersionCheckTimeout);
            using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutSource.Token);

            var startInfo = new ProcessStartInfo
            {
                FileName = javaPath,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-version");

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start()) return null;

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            try
            {
                await process.WaitForExitAsync(linkedSource.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                ObserveFault(stdoutTask);
                ObserveFault(stderrTask);
                throw;
            }
            catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
            {
                TryKill(process);
                ObserveFault(stdoutTask);
                ObserveFault(stderrTask);
                return null;
            }

            string output = (await stderrTask) + Environment.NewLine + (await stdoutTask);
            if (process.ExitCode != 0) return null;

            Match match = Regex.Match(
                output,
                @"\bversion\s+""(?<major>\d+)(?:\.(?<minor>\d+))?",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success || !int.TryParse(match.Groups["major"].Value, out int major))
            {
                return null;
            }

            // Java 8 以前は "1.8.0" 形式。
            if (major == 1 &&
                match.Groups["minor"].Success &&
                int.TryParse(match.Groups["minor"].Value, out int legacyMajor))
            {
                return legacyMajor;
            }

            return major;
        }

        private static string GetRuntimeDirectory()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "java-runtime");
        }

        private static string? FindJavaExecutable(string rootDirectory)
        {
            if (!Directory.Exists(rootDirectory)) return null;

            try
            {
                return Directory
                    .EnumerateFiles(rootDirectory, "java.exe", SearchOption.AllDirectories)
                    .OrderBy(path => path.Length)
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private static void ReplaceRuntimeDirectory(
            string stagedDirectory,
            string runtimeDirectory,
            string operationId)
        {
            string backupDirectory = Path.Combine(
                Path.GetDirectoryName(runtimeDirectory) ?? AppDomain.CurrentDomain.BaseDirectory,
                $".java-runtime-backup-{operationId}");
            bool previousRuntimeMoved = false;

            try
            {
                if (Directory.Exists(runtimeDirectory))
                {
                    Directory.Move(runtimeDirectory, backupDirectory);
                    previousRuntimeMoved = true;
                }

                Directory.Move(stagedDirectory, runtimeDirectory);
            }
            catch (Exception installException)
            {
                if (previousRuntimeMoved && !Directory.Exists(runtimeDirectory))
                {
                    try
                    {
                        Directory.Move(backupDirectory, runtimeDirectory);
                    }
                    catch (Exception restoreException)
                    {
                        throw new IOException(
                            "Java環境の切り替えと旧環境の復元に失敗しました。",
                            new AggregateException(installException, restoreException));
                    }
                }

                throw;
            }

            if (previousRuntimeMoved) TryDeleteDirectory(backupDirectory);
        }

        private static void ValidateMajorVersion(int javaMajorVersion)
        {
            if (javaMajorVersion <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(javaMajorVersion),
                    "Javaのメジャーバージョンは1以上を指定してください。");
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

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch
            {
                // 導入結果や元の例外を、一時ファイル削除失敗で上書きしない。
            }
        }
    }
}
