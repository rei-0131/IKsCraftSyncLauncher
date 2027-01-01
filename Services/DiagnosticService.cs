using System;
using System.Net.Http;
using System.Net.Sockets;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services
{
    public class DiagnosticService
    {
        public IProgress<SyncProgressInfo>? Progress { get; init; }

        public async Task<string> RunDiagnosticsAsync(string url, string connectionMode = HostConnectionService.PortholeMode)
        {
            string transport = HostConnectionService.GetDiagnosticLabel(connectionMode);
            string report = $"【接続診断レポート】\n接続方式: {transport}\n対象URL: {url}\n\n";

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
                return report + "❌ URLの形式が正しくありません。\nhttp:// から始まる正しいアドレスを入力してください。";

            string host = uri.Host;
            int port = uri.Port;

            Progress?.Report(SyncProgressInfo.Files("接続診断中", 0, 2, "TCP接続"));
            // ① 選択された経路のTCPポートを確認する。
            report += $"① {transport}経由 ポート {port} (TCP) 接続テスト ... ";
            bool tcpSuccess = false;
            try
            {
                using var tcpClient = new TcpClient();
                var connectTask = tcpClient.ConnectAsync(host, port);
                if (await Task.WhenAny(connectTask, Task.Delay(3000)) == connectTask) { await connectTask; report += "OK\n"; tcpSuccess = true; }
                else report += "NG (タイムアウト)\n";
            }
            catch (Exception ex) { report += $"NG ({ex.Message})\n"; }

            Progress?.Report(SyncProgressInfo.Files("接続診断中", 1, 2, "HTTP API"));
            // ② HTTP APIテスト
            report += "② サーバーAPI 応答テスト ... ";
            bool httpSuccess = false;
            if (tcpSuccess)
            {
                try
                {
                    using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                    using var response = await httpClient.GetAsync($"{url.TrimEnd('/')}/appversion");
                    if (response.IsSuccessStatusCode) { report += "OK\n"; httpSuccess = true; }
                    else report += $"NG (HTTP {response.StatusCode})\n";
                }
                catch (Exception ex) { report += $"NG ({ex.Message})\n"; }
            }
            else report += "スキップ (ポートが閉じているため)\n";

            report += "\n【診断結果・アドバイス】\n";
            if (httpSuccess)
            {
                report += $"🟢 {transport}経由でホストAPIへ接続できています。";
            }
            else if (!tcpSuccess)
            {
                report += $"🔴 {transport}経由のTCP接続を確認できません。\n" +
                    (transport == HostConnectionService.HamachiMode
                        ? "👉 Hamachiの参加状態、ホストPCの25.x.x.xアドレス、TCP 9123の待受とWindows Firewall、入力URLを確認してください。"
                        : "👉 Portholeの接続状態、ホスト側のTCP 9123共有、参加側のポート承認、入力URLを確認してください。");
            }
            else if (tcpSuccess && !httpSuccess)
            {
                report += "🟡 ポートは開いていますが、APIが応答しません。\n👉 原因: ホスト側でこのアプリの「配信開始」ボタンが押されていない可能性があります。\n👉 対策: ホストにアプリを起動してサーバーを開始してもらってください。";
            }
            Progress?.Report(SyncProgressInfo.Files("接続診断終了", 2, 2));
            return report;
        }

        public async Task ExportDiagnosticZipAsync(string outputPath, string url, AppSettings settings, string clientLog, string hostLog)
        {
            string connectionReport = await RunDiagnosticsAsync(url, settings.ConnectionMode);
            string root = Path.GetPathRoot(Path.GetFullPath(settings.ClientInstancesFolder)) ?? string.Empty;
            string driveInfo = "取得できません";
            try
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady) driveInfo = $"{drive.Name} 空き {drive.AvailableFreeSpace:N0} bytes / 合計 {drive.TotalSize:N0} bytes";
            }
            catch { }

            string systemInfo =
                $"作成日時: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
                $"Launcher: {AppUpdater.CurrentAppVersion}\n" +
                $"OS: {Environment.OSVersion}\n" +
                $"64bit OS: {Environment.Is64BitOperatingSystem}\n" +
                $"64bit Process: {Environment.Is64BitProcess}\n" +
                $".NET: {Environment.Version}\n" +
                $"CPU数: {Environment.ProcessorCount}\n" +
                $"保存先ドライブ: {driveInfo}\n";

            var settingsSummary = new
            {
                settings.LastHostUrl,
                settings.ConnectionMode,
                ClientInstancesFolder = BuildDiagnostics.Mask(settings.ClientInstancesFolder),
                SharedPacks = settings.SharedPacks.Select(p => new { p.Name, p.MinecraftVersion, p.LoaderType, p.LoaderVersion, p.PackVersion, p.IsSharing }),
                settings.MaxDownloadSpeedKbps,
                settings.MaxParallelDownloads,
                settings.OverrideHostMemory,
                settings.ClientAllocatedMemoryGb,
                settings.AutoLaunchAfterSync,
                settings.ForceStrictHashCheck,
                AppUpdateFileName = Path.GetFileName(settings.AppUpdateFilePath)
            };

            string fullOutputPath = Path.GetFullPath(outputPath);
            string tempPath = fullOutputPath + $".tmp-{Guid.NewGuid():N}";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true))
                using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
                {
                    var entries = new (string Name, string Text)[]
                    {
                        ("connection.txt", connectionReport),
                        ("system.txt", systemInfo),
                        ("settings-summary.json", JsonSerializer.Serialize(settingsSummary, new JsonSerializerOptions { WriteIndented = true })),
                        ("client-log.txt", TakeTail(clientLog, 200_000)),
                        ("host-log.txt", TakeTail(hostLog, 200_000)),
                    };
                    for (int i = 0; i < entries.Length; i++)
                    {
                        await WriteTextEntryAsync(archive, entries[i].Name, BuildDiagnostics.Mask(entries[i].Text));
                        Progress?.Report(SyncProgressInfo.Files("診断ZIPを作成中", i + 1, entries.Length, entries[i].Name));
                    }
                }
                File.Move(tempPath, fullOutputPath, true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        private static async Task WriteTextEntryAsync(ZipArchive archive, string name, string content)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
            using var stream = entry.Open();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(content);
        }

        private static string TakeTail(string value, int maxChars) => value.Length <= maxChars ? value : value[^maxChars..];
    }
}
