using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services
{
    public class UpdateCheckResult
    {
        public string NewVersion { get; set; } = string.Empty;
        public string Changelog { get; set; } = string.Empty;
        public string Signature { get; set; } = "";
        public string Sha256 { get; set; } = string.Empty;
    }

    public class AppUpdater
    {
        public static string CurrentAppVersion { get; } =
            typeof(AppUpdater).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion
                .Split('+')[0]
            ?? "4.5.0";
        private const long MaximumUpdateBytes = 1024L * 1024 * 1024;
        private static readonly HttpClient _httpClient = new(new HttpClientHandler{AllowAutoRedirect=false});
        private readonly string _clientId;
        private readonly string _clientName;

        /// <summary>直近に握り潰された更新チェックエラー。UI が「なぜ更新通知が出ないか」を表示できる。</summary>
        public string? LastError { get; private set; }

        public AppUpdater(string clientId = "", string clientName = "")
        {
            _clientId = clientId;
            _clientName = clientName;
        }

        public async Task<UpdateCheckResult?> CheckForUpdateAsync(string hostUrl)
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Get, $"{hostUrl}/appversion");
                using var response = await _httpClient.SendAsync(request);
                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                string remoteVersion = doc.RootElement.GetProperty("Version").GetString() ?? "1.0.0";

                string changelog = "";
                if (doc.RootElement.TryGetProperty("Changelog", out var clProp))
                {
                    changelog = clProp.GetString() ?? "";
                }
                string sha256 = doc.RootElement.TryGetProperty("Sha256", out var hashProp) ? hashProp.GetString() ?? "" : "";

                if (Version.TryParse(remoteVersion, out Version? rv) &&
                    Version.TryParse(CurrentAppVersion, out Version? cv) &&
                    rv is not null &&
                    cv is not null)
                {
                    if (rv > cv)
                    {
                        string sig=doc.RootElement.Text("Signature");
                        if(!ReleaseCheck.Verify(remoteVersion,sha256,sig)) throw new InvalidDataException("更新の署名がないか無効です。ホストの EXE と .sig を確認してください。");
                        return new UpdateCheckResult { NewVersion = remoteVersion, Changelog = changelog, Sha256 = sha256, Signature=sig };
                    }
                }
                LastError = null;
                return null;
            }
            catch (Exception ex)
            {
                LastError = $"{ex.GetType().Name}: {ex.Message}";
                return null;
            }
        }

        // ★修正: 進行進捗表示とキャンセルトークンに対応
        public async Task DownloadAndApplyUpdateAsync(string hostUrl, UpdateCheckResult release, IProgress<SyncProgressInfo>? progress, CancellationToken cancellationToken)
        {
            string normalizedExpectedHash = release.Sha256.Trim();
            if (!Version.TryParse(release.NewVersion,out var version) || version<=Version.Parse(CurrentAppVersion) ||
                !ReleaseCheck.Verify(release.NewVersion,normalizedExpectedHash,release.Signature))
                throw new InvalidDataException("更新ファイルの署名またはバージョンが無効です。");
            if (normalizedExpectedHash.Length != 64 || normalizedExpectedHash.Any(character => !Uri.IsHexDigit(character)))
                throw new InvalidDataException("ホスト側の更新EXE SHA256が未設定、または形式不正です。");
            string currentExePath = Process.GetCurrentProcess().MainModule?.FileName ?? "IKsCraftSyncLauncher.exe";

            // ステージングは常時書き込み可能な LocalAppData を使う。
            // Program Files 系フォルダではダウンロード途中の残置物や bat 作成が失敗するため、
            // 適用先フォルダの書き込み可否をダウンロード前に検証する。
            string stagingDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "IKsCraftSyncLauncher",
                "update");
            Directory.CreateDirectory(stagingDirectory);
            string updateExePath = Path.Combine(stagingDirectory, $"update_{Guid.NewGuid():N}.exe");
            string batPath = Path.Combine(stagingDirectory, $"updater_{Guid.NewGuid():N}.bat");

            string? exeDirectory = Path.GetDirectoryName(currentExePath);
            if (string.IsNullOrEmpty(exeDirectory) || !IsDirectoryWritable(exeDirectory))
            {
                throw new IOException(
                    "インストールフォルダに書き込み権限がないため、自動更新を適用できません。\n" +
                    $"インストールフォルダ: {exeDirectory}\n" +
                    "アプリを書き込み可能なフォルダ(例: C:\\Tools)へ移動してください。");
            }

            try
            {
                using var request = CreateRequest(HttpMethod.Get, $"{hostUrl}/appupdate");
                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                response.EnsureSuccessStatusCode();

                long? totalBytes = response.Content.Headers.ContentLength;
                if (totalBytes > MaximumUpdateBytes) throw new InvalidDataException("更新EXEが許容サイズを超えています。");
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using (var fs = new FileStream(updateExePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                {
                    await ProgressCopy.CopyAsync(stream, fs, totalBytes, progress,
                        "ランチャー更新ファイルをダウンロード中", cancellationToken, MaximumUpdateBytes);
                }

                string actualSha256 = await CalculateSha256Async(updateExePath, cancellationToken, progress);
                if (!string.Equals(actualSha256, normalizedExpectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"更新EXEのSHA256が一致しません。\n期待値: {normalizedExpectedHash}\n実際値: {actualSha256}");
            }
            catch
            {
                try { File.Delete(updateExePath); } catch { }
                throw;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(SyncProgressInfo.Stage("更新ファイルを確認しました。再起動を準備中", "再起動準備中"));
                string batContent = $@"
                    @echo off
                    echo アプリケーションを更新しています... (画面を閉じないでください)
                    ping 127.0.0.1 -n 3 > nul
                    move /Y ""{updateExePath}"" ""{currentExePath}""
                    start """" ""{currentExePath}""
                    del ""%~f0""
                    ";
                File.WriteAllText(batPath, batContent);

                var psi = new ProcessStartInfo
                {
                    FileName = batPath,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                if (Process.Start(psi) == null) throw new InvalidOperationException("更新処理を開始できませんでした。");
            }
            catch
            {
                try { File.Delete(updateExePath); } catch { }
                try { File.Delete(batPath); } catch { }
                throw;
            }
            Environment.Exit(0);
        }

        private HttpRequestMessage CreateRequest(HttpMethod method, string url)
        {
            var request = new HttpRequestMessage(method, url);
            if (!string.IsNullOrWhiteSpace(_clientId))
                request.Headers.TryAddWithoutValidation("X-CraftSync-Client-Id", _clientId);
            if (!string.IsNullOrWhiteSpace(_clientName))
                request.Headers.TryAddWithoutValidation("X-CraftSync-Client-Name", _clientName);
            return request;
        }

        private static bool IsDirectoryWritable(string directory)
        {
            try
            {
                Directory.CreateDirectory(directory);
                string probePath = Path.Combine(directory, $".write-probe-{Guid.NewGuid():N}.tmp");
                using (new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) { }
                File.Delete(probePath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<string> CalculateSha256Async(string filePath, CancellationToken cancellationToken = default,
            IProgress<SyncProgressInfo>? progress = null)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            using var hashing = new CryptoStream(Stream.Null, sha256, CryptoStreamMode.Write);
            await ProgressCopy.CopyAsync(stream, hashing, stream.Length, progress,
                "更新ファイルのSHA256を検証中", cancellationToken, verifyFile: Path.GetFileName(filePath));
            await hashing.FlushFinalBlockAsync(cancellationToken);
            return Convert.ToHexStringLower(sha256.Hash!);
        }
    }
}
