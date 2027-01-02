using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services
{
    public class ClientReportEventArgs : EventArgs
    {
        public string ClientIp { get; }
        public string ReportType { get; }
        public string ReportJson { get; }
        public ClientReportEventArgs(string ip, string reportType, string json)
        {
            ClientIp = ip;
            ReportType = reportType;
            ReportJson = json;
        }
    }
    public class LogEventArgs : EventArgs { public string Message { get; } public LogEventArgs(string message) { Message = message; } }
    public class ClientSyncProgressEventArgs : EventArgs
    {
        public string ClientIp { get; }
        public ClientSyncProgressReport Report { get; }
        public ClientSyncProgressEventArgs(string clientIp, ClientSyncProgressReport report)
        {
            ClientIp = clientIp;
            Report = report;
        }
    }

    public class DownloadProgressEventArgs : EventArgs
    {
        public string TransferId { get; }
        public string ClientIp { get; }
        public string PackName { get; }
        public string FileName { get; }
        public long BytesSent { get; }
        public long TotalBytes { get; }
        public double SpeedBytesPerSec { get; } // ★追加: セッションごとの送信速度(Bytes/sec)
        public bool IsFinished { get; }
        public bool Interrupted { get; }
        public string ClientId { get; }
        public string ClientName { get; }
        public string SessionId { get; }

        public DownloadProgressEventArgs(
            string transferId,
            string ip,
            string pack,
            string file,
            long sent,
            long total,
            double speed,
            bool finished,
            string clientId = "",
            string clientName = "",
            string sessionId = "",
            bool interrupted = false)
        {
            TransferId = transferId;
            ClientIp = ip;
            PackName = pack;
            FileName = file;
            BytesSent = sent;
            TotalBytes = total;
            SpeedBytesPerSec = speed;
            IsFinished = finished;
            Interrupted = interrupted;
            ClientId = clientId;
            ClientName = clientName;
            SessionId = sessionId;
        }
    }

    public class HostServer : IDisposable, IAsyncDisposable
    {
        internal ManifestTrust Trust { get; init; } = ManifestTrust.Local;
        internal ModDistribution Distribution { get; init; } = new(new ModMetadataService());
        private HttpListener? _listener;
        private volatile bool _isRunning;
        private readonly object _lifecycleLock = new();
        private readonly object _knownClientsLock = new();
        private CancellationTokenSource? _runCts;
        private Task? _receiveLoopTask;
        private TaskCompletionSource<bool>? _stopCompletion;
        private bool _disposed;
        private readonly SettingsService _settingsService;
        private readonly string _listenerPrefix;
        private readonly ConcurrentQueue<HostLogRecord> _recentHostLogs = new();
        private DateTime _startedAtUtc;
        public event EventHandler<ClientReportEventArgs>? ClientReportReceived;
        public event EventHandler<LogEventArgs>? RequestLogged;
        public event EventHandler<DownloadProgressEventArgs>? DownloadProgressUpdated;
        public event EventHandler<ClientSyncProgressEventArgs>? ClientSyncProgressUpdated;

        private readonly ConcurrentDictionary<string, ConnectedClientInfo> ConnectedClients = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim ZipStreamSlots = new(2, 2);
        private readonly SemaphoreSlim AppUpdateHashLock = new(1, 1);
        private CachedFileHash? AppUpdateHashCache;
        private const int MaximumRecentHostLogs = 500;
        private const int MaximumMobileLogLines = 200;
        // 起動直後(グレースピリオド内)はPing失敗を「起動中」とみなす。
        private static readonly TimeSpan MinecraftStartupGracePeriod = TimeSpan.FromMinutes(5);

        private sealed class CachedFileHash
        {
            public string FilePath { get; init; } = string.Empty;
            public long Length { get; init; }
            public long LastWriteTimeUtcTicks { get; init; }
            public string Hash { get; init; } = string.Empty;
        }

        private sealed class HostLogRecord
        {
            public DateTime TimestampUtc { get; init; }
            public string Message { get; init; } = string.Empty;
        }

        private sealed class MinecraftStatusSnapshot
        {
            public string Status { get; init; } = "Stopped";
            public int PlayersOnline { get; init; }
            public int PlayersMax { get; init; }
            public List<string> PlayerNames { get; init; } = new();
            public DateTime StatusCheckedAtUtc { get; init; }
            public DateTime? HostServerStartedAtUtc { get; init; }
        }

        public HostServer(
            string? listenerPrefix = null,
            SettingsService? settingsService = null,
            ModHistoryStore? modHistory = null)
        {
            listenerPrefix ??= HostConnectionService.DefaultListenPrefix;
            if (string.IsNullOrWhiteSpace(listenerPrefix) ||
                !listenerPrefix.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                !listenerPrefix.EndsWith("/", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "HttpListenerのプレフィックスは末尾が/の絶対HTTP URLで指定してください。",
                    nameof(listenerPrefix));
            }

            _listenerPrefix = listenerPrefix;
            _settingsService = settingsService ?? new SettingsService();
            _dataDirectory = _settingsService.DataDirectory;
            _modHistory = modHistory ?? new ModHistoryStore(_dataDirectory);
            _fileLogger = new HostFileLogger(_dataDirectory);
        }

        private readonly string _dataDirectory;
        private readonly ModHistoryStore _modHistory;
        private readonly HostFileLogger _fileLogger;

        /// <summary>受信レポートの永続化先(ホストUIの「レポートフォルダを開く」用)。</summary>
        internal string? RequestDirectory {get;init;}
        public string ReportsDirectory => Path.Combine(RequestDirectory??_dataDirectory, "reports");

        private sealed class ActivePackContent
        {
            public required SharedPack Pack { get; init; }
            public required ModpackManifest Manifest { get; init; }
        }

        private static async Task<ActivePackContent?> ResolvePackContentAsync(SharedPack pack)
        {
            ModpackManifest? manifest = await ReadPublishedManifestAsync(pack);
            if (manifest == null) return null;
            return new ActivePackContent { Pack = pack, Manifest = manifest };
        }

        /// <summary>
        /// 共有パックの「現在配信されている」manifest。無効・不正なら null。
        /// 配信処理とホストUIの共有コード作成が同じ読み取りを使う(版本・容量の権威を1つに保つ)。
        /// </summary>
        public static async Task<ModpackManifest?> ReadPublishedManifestAsync(SharedPack pack)
        {
            if (pack == null) return null;
            if (!Directory.Exists(pack.FolderPath)) return null;
            string manifestPath = Path.Combine(pack.FolderPath, "manifest_host.json");
            if (!File.Exists(manifestPath)) return null;

            try
            {
                var manifest = JsonSerializer.Deserialize<ModpackManifest>(
                    await File.ReadAllTextAsync(manifestPath));
                if (manifest == null) return null;
                // 旧manifestにPackIdが無い場合、共有パックの実体IDを配信に反映する。
                if (string.IsNullOrWhiteSpace(manifest.PackId)) manifest.PackId = pack.Id;
                manifest.InitialSyncOnlyPatterns =
                    PackSyncPolicy.NormalizeInitialSyncOnlyPatterns(
                        manifest.InitialSyncOnlyPatterns is { Count: > 0 }
                            ? manifest.InitialSyncOnlyPatterns
                            : pack.InitialSyncOnlyPatterns);
                manifest.Files = PackSyncPolicy.GetManagedFiles(manifest).ToList();
                SyncClient.ValidateManifest(manifest);
                manifest.Files.RemoveAll(file => ModExclusion.IsModJar(file.Path) &&
                    ModExclusion.Excluded(file.Path, SyncClient.GetSafePath(pack.FolderPath,file.Path)));
                return manifest;
            }
            catch
            {
                return null;
            }
        }

        private static string ResolvePackFilePath(ActivePackContent content, FileEntry file) =>
            SyncClient.GetSafePath(content.Pack.FolderPath, file.Path);

        private HttpListener CreateListener()
        {
            var listener = new HttpListener();
            listener.Prefixes.Add(_listenerPrefix);
            return listener;
        }

        private static bool IsMinecraftServerProcess(Process process)
        {
            try
            {
                return !string.IsNullOrEmpty(process.MainWindowTitle) &&
                    process.MainWindowTitle.Contains("Minecraft server", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private Process? FindMinecraftServerProcess()
        {
            Process[] processes = Process.GetProcesses();
            Process? match = null;
            try
            {
                // ウィンドウタイトルで検出する。headlessサーバーはPingで判定するためここには出ない。
                match = processes.FirstOrDefault(IsMinecraftServerProcess);
                return match;
            }
            finally
            {
                foreach (Process process in processes)
                {
                    if (!ReferenceEquals(process, match)) process.Dispose();
                }
            }
        }

        private static DateTime? TryGetProcessStartTimeUtc(Process process)
        {
            try { return process.StartTime.ToUniversalTime(); }
            catch { return null; }
        }

        private static bool? TryGetProcessResponding(Process process)
        {
            try { return process.Responding; }
            catch { return null; }
        }

        private void LogRequest(HttpListenerRequest? req, string message, string? displayName = null)
        {
            string source;
            if (req == null)
            {
                source = "System";
            }
            else if (!string.IsNullOrWhiteSpace(displayName))
            {
                source = NormalizeClientText(displayName, 128);
            }
            else
            {
                string clientId = NormalizeClientText(req.Headers["X-CraftSync-Client-Id"], 128);
                string reportedName = NormalizeClientText(req.Headers["X-CraftSync-Client-Name"], 128);
                source = ResolveClientDisplayName(
                    _settingsService.LoadSettings(),
                    clientId,
                    reportedName,
                    "Porthole");
            }

            RequestLogged?.Invoke(
                this,
                new LogEventArgs($"[{DateTime.Now:HH:mm:ss}] [{source}] {message}"));

            _recentHostLogs.Enqueue(new HostLogRecord
            {
                TimestampUtc = DateTime.UtcNow,
                Message = message
            });
            while (_recentHostLogs.Count > MaximumRecentHostLogs)
                _recentHostLogs.TryDequeue(out _);

            _fileLogger.Log($"[{source}] {message}");
        }

        private static string ResolveClientDisplayName(
            AppSettings settings,
            string clientId,
            string reportedName,
            string fallback = "Unknown")
        {
            KnownClientRecord? known = string.IsNullOrWhiteSpace(clientId)
                ? null
                : settings.KnownClients.FirstOrDefault(client =>
                    client.ClientId.Equals(clientId, StringComparison.OrdinalIgnoreCase));
            if (known != null && !string.IsNullOrWhiteSpace(known.CustomDisplayName))
                return known.CustomDisplayName;
            if (!string.IsNullOrWhiteSpace(reportedName)) return reportedName;
            if (known != null && !string.IsNullOrWhiteSpace(known.ReportedName))
                return known.ReportedName;
            return fallback;
        }

        private string TrackKnownClient(
            AppSettings settings,
            string clientId,
            string reportedName,
            string launcherVersion = "",
            string packName = "",
            int packVersion = 0)
        {
            clientId = NormalizeClientText(clientId, 128);
            reportedName = NormalizeClientText(reportedName, 128);
            if (string.IsNullOrWhiteSpace(clientId))
                return string.IsNullOrWhiteSpace(reportedName) ? "Unknown" : reportedName;

            lock (_knownClientsLock)
            {
                settings.KnownClients ??= new List<KnownClientRecord>();
                KnownClientRecord? known = settings.KnownClients.FirstOrDefault(client =>
                    client.ClientId.Equals(clientId, StringComparison.OrdinalIgnoreCase));
                DateTime now = DateTime.UtcNow;
                if (known == null)
                {
                    known = new KnownClientRecord
                    {
                        ClientId = clientId,
                        FirstSeenUtc = now
                    };
                    settings.KnownClients.Add(known);
                }

                if (!string.IsNullOrWhiteSpace(reportedName)) known.ReportedName = reportedName;
                if (!string.IsNullOrWhiteSpace(launcherVersion))
                    known.LauncherVersion = NormalizeClientText(launcherVersion, 32);
                if (!string.IsNullOrWhiteSpace(packName))
                {
                    string normalizedPackName = NormalizeClientText(packName, 128);
                    bool packChanged = !known.LastPackName.Equals(
                        normalizedPackName,
                        StringComparison.OrdinalIgnoreCase);
                    known.LastPackName = normalizedPackName;
                    if (packChanged || packVersion > 0)
                        known.LastPackVersion = Math.Max(0, packVersion);
                }
                known.LastSeenUtc = now;
                _settingsService.SaveSettings(settings);
                return known.EffectiveDisplayName;
            }
        }

        private static string NormalizeClientText(string? value, int maximumLength)
        {
            string normalized = (value ?? string.Empty)
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Trim();
            return normalized.Length <= maximumLength
                ? normalized
                : normalized[..maximumLength];
        }

        private void LogBackgroundError(string message)
        {
            try { LogRequest(null, message); }
            catch { Console.WriteLine(message); }
        }

        public void Start()
        {
            lock (_lifecycleLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_isRunning) return;
                if (_stopCompletion != null) throw new InvalidOperationException("ホストサーバーは停止処理中です。");

                var listener = CreateListener();
                var runCts = new CancellationTokenSource();
                try
                {
                    listener.Start();
                }
                catch (HttpListenerException ex) when (ex.ErrorCode == 5)
                {
                    listener.Close();
                    runCts.Dispose();
                    throw new UnauthorizedAccessException("アプリを『管理者として実行』してください。");
                }
                catch
                {
                    listener.Close();
                    runCts.Dispose();
                    throw;
                }

                _listener = listener;
                _runCts = runCts;
                _isRunning = true;
                _startedAtUtc = DateTime.UtcNow;
                _receiveLoopTask = HandleIncomingConnectionsAsync(listener, runCts.Token);
            }
        }

        // 既存呼び出しとの互換性を維持しつつ、バックグラウンド処理の終了まで待つ。
        public void Stop() => StopAsync().GetAwaiter().GetResult();

        public Task StopAsync()
        {
            HttpListener? listener;
            CancellationTokenSource? runCts;
            Task? receiveLoopTask;
            TaskCompletionSource<bool> completion;

            lock (_lifecycleLock)
            {
                if (_stopCompletion != null) return _stopCompletion.Task;
                if (_listener == null && _runCts == null && _receiveLoopTask == null)
                    return Task.CompletedTask;

                _isRunning = false;
                listener = _listener;
                runCts = _runCts;
                receiveLoopTask = _receiveLoopTask;
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _stopCompletion = completion;
            }

            // このヘルパーは内部ですべての例外を処理し、必ずcompletionを完了させる。
            _ = CompleteStopAsync(listener, runCts, receiveLoopTask, completion);
            return completion.Task;
        }

        private async Task CompleteStopAsync(
            HttpListener? listener,
            CancellationTokenSource? runCts,
            Task? receiveLoopTask,
            TaskCompletionSource<bool> completion)
        {
            try
            {
                try { runCts?.Cancel(); }
                catch (Exception ex) { LogBackgroundError($"停止通知中にエラーが発生しました: {ex.Message}"); }

                try { if (listener?.IsListening == true) listener.Stop(); }
                catch (Exception ex) { LogBackgroundError($"HTTPリスナー停止中にエラーが発生しました: {ex.Message}"); }

                await AwaitBackgroundTaskAsync(receiveLoopTask, "HTTP受信処理")
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogBackgroundError($"ホストサーバー停止中に予期しないエラーが発生しました: {ex.Message}");
            }
            finally
            {
                try { listener?.Close(); }
                catch (Exception ex) { LogBackgroundError($"HTTPリスナー破棄中にエラーが発生しました: {ex.Message}"); }

                try { runCts?.Dispose(); }
                catch (Exception ex) { LogBackgroundError($"停止トークン破棄中にエラーが発生しました: {ex.Message}"); }

                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_listener, listener)) _listener = null;
                    if (ReferenceEquals(_runCts, runCts)) _runCts = null;
                    if (ReferenceEquals(_receiveLoopTask, receiveLoopTask)) _receiveLoopTask = null;
                    if (ReferenceEquals(_stopCompletion, completion)) _stopCompletion = null;
                }

                completion.TrySetResult(true);
            }
        }

        private async Task AwaitBackgroundTaskAsync(Task? task, string taskName)
        {
            if (task == null) return;
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 通常の停止経路。
            }
            catch (Exception ex)
            {
                LogBackgroundError($"{taskName}の終了待機中にエラーが発生しました: {ex.Message}");
            }
        }

        private async Task HandleIncomingConnectionsAsync(HttpListener listener, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    // HttpListener自体にはCancellationToken付きAPIがないため、
                    // StopAsyncでlistener.Stop()を呼んで待機を解除する。
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (HttpListenerException ex)
                {
                    if (!cancellationToken.IsCancellationRequested)
                        LogBackgroundError($"HTTP受信処理を終了しました: {ex.Message}");
                    break;
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogBackgroundError($"HTTP受信処理を終了しました: {ex.Message}");
                    break;
                }

                // 要求処理自体は並行実行するが、例外を安全に観測するラッパーを通す。
                _ = ProcessRequestSafelyAsync(context);
            }
        }

        private async Task ProcessRequestSafelyAsync(HttpListenerContext context)
        {
            try
            {
                await ProcessRequestAsync(context).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogBackgroundError($"要求処理の終了時にエラーが発生しました: {ex.Message}");
                try { context.Response.Close(); } catch { }
            }
        }

        private async Task ProcessRequestAsync(HttpListenerContext context)
        {
            var req = context.Request; var res = context.Response; var settings = _settingsService.LoadSettings();
            string requestPath = req.Url?.AbsolutePath ?? "/";
            string clientIp = req.RemoteEndPoint?.Address.ToString() ?? "Unknown";
            try
            {
                if(requestPath=="/mod-request")
                {
                    res.StatusCode=await Discovery.Receive(req,RequestDirectory??_dataDirectory);
                    return;
                }
                if (requestPath == "/mod-history")
                {
                    if (req.HttpMethod != "GET") { res.StatusCode = 405; return; }
                    await SendJsonResponseAsync(res, JsonSerializer.Serialize(_modHistory.LoadHost()));
                    return;
                }
                if (requestPath == "/mcserver/status")
                {
                    MinecraftStatusSnapshot snapshot = await GetMinecraftStatusSnapshotAsync();
                    await SendJsonResponseAsync(res, JsonSerializer.Serialize(new
                    {
                        snapshot.Status,
                        snapshot.PlayersOnline,
                        snapshot.PlayersMax,
                        snapshot.PlayerNames,
                        snapshot.StatusCheckedAtUtc,
                        snapshot.HostServerStartedAtUtc,
                        HostName = Environment.MachineName
                    }));
                    return;
                }
                if (requestPath == "/announcement" && req.HttpMethod == "GET")
                {
                    await SendJsonResponseAsync(res, JsonSerializer.Serialize(new
                    {
                        Text = settings.HostAnnouncement,
                        AtUtc = settings.HostAnnouncementAtUtc
                    }));
                    return;
                }
                if (requestPath == "/mobile/overview" && req.HttpMethod == "GET")
                {
                    await SendMobileOverviewAsync(req, res, settings);
                    return;
                }
                if (requestPath == "/clientstatus" && req.HttpMethod == "POST")
                {
                    await ReceiveClientStatusAsync(req, res, clientIp, settings);
                    return;
                }
                if (requestPath == "/syncprogress" && req.HttpMethod == "POST")
                {
                    await ReceiveSyncProgressAsync(req, res, clientIp, settings);
                    return;
                }
                if (requestPath == "/clients" && req.HttpMethod == "GET")
                {
                    if (req.RemoteEndPoint == null || !IPAddress.IsLoopback(req.RemoteEndPoint.Address))
                    {
                        res.StatusCode = 403;
                        return;
                    }
                    await SendJsonResponseAsync(res, JsonSerializer.Serialize(GetConnectedClients()));
                    return;
                }
                if (requestPath == "/diff" && req.HttpMethod == "POST")
                {
                    await SendDiffResponseAsync(req, res, settings);
                    return;
                }
                if ((requestPath == "/crashreport" || requestPath == "/clienterror") &&
                    req.HttpMethod == "POST")
                {
                    string reportType = requestPath == "/crashreport" ? "Crash" : "Error";
                    await ReceiveClientReportAsync(req, res, clientIp, reportType, settings);
                    return;
                }
                if (requestPath == "/appversion")
                {
                    LogRequest(req, "ランチャーのバージョンを確認されました。");
                    string appUpdateSha256 = settings.AppUpdateSha256;
                    if (File.Exists(settings.AppUpdateFilePath))
                    {
                        try { appUpdateSha256 = await GetAppUpdateSha256Async(settings.AppUpdateFilePath); }
                        catch (Exception ex) { LogRequest(req, $"更新EXEのSHA256自動計算に失敗: {ex.Message}"); }
                    }
                    var responseObj = new { Version = settings.AppUpdateVersion, Changelog = settings.AppUpdateChangelog, Sha256 = appUpdateSha256, Signature=ReleaseCheck.Read(settings.AppUpdateFilePath) };
                    await SendJsonResponseAsync(res, JsonSerializer.Serialize(responseObj));
                    return;
                }
                else if (requestPath == "/appupdate")
                {
                    string path=settings.AppUpdateFilePath;
                    if(!File.Exists(path)){res.StatusCode=404;return;}
                    using var fs=File.OpenRead(path);
                    string hash=Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(fs));
                    if(!ReleaseCheck.Verify(settings.AppUpdateVersion,hash,ReleaseCheck.Read(path)))
                    {
                        LogRequest(req,"署名を確認できない更新EXEの配信を中止しました。");
                        res.StatusCode=403;return;
                    }
                    fs.Position=0;
                    res.ContentType="application/vnd.microsoft.portable-executable";
                    res.ContentLength64=fs.Length;
                    await fs.CopyToAsync(res.OutputStream);
                    return;
                }

                if (requestPath == "/packs")
                {
                    LogRequest(req, "配信中のパック一覧を要求されました。");
                    var activePacks = new List<string>();
                    foreach (var pack in settings.SharedPacks.Where(pack => pack.IsSharing))
                    {
                        if (await ResolvePackContentAsync(pack) != null)
                            activePacks.Add(pack.Name);
                    }
                    await SendJsonResponseAsync(res, JsonSerializer.Serialize(activePacks));
                }
                else if (requestPath == "/manifest")
                {
                    string? challenge = req.Headers[ManifestTrust.ChallengeHeader];
                    if (!ManifestTrust.IsId(challenge)) { res.StatusCode = 400; return; }
                    string? packName = req.QueryString["pack"]; LogRequest(req, $"パック '{packName}' の構成を要求されました。");
                    var pack = settings.SharedPacks.FirstOrDefault(p => p.Name == packName && p.IsSharing);
                    if (pack == null) { res.StatusCode = 404; return; }

                    var content = await ResolvePackContentAsync(pack);
                    if (content != null)
                    {
                        await Distribution.ResolveAsync(content.Manifest,pack.FolderPath,ModDistribution.Key,CancellationToken.None);
                        byte[] body = JsonSerializer.SerializeToUtf8Bytes(content.Manifest);
                        var proof = Trust.Sign(challenge!, pack.Name, body);
                        res.Headers[ManifestTrust.KeyHeader] = proof.PublicKey;
                        res.Headers[ManifestTrust.SignatureHeader] = proof.Signature;
                        res.Headers["Cache-Control"] = "no-store";
                        res.ContentType = "application/json";
                        res.ContentLength64 = body.Length;
                        await res.OutputStream.WriteAsync(body);
                    }
                    else
                        res.StatusCode = 404;
                }
                else if (requestPath == "/downloadzip" && req.HttpMethod == "POST")
                {
                    await SendZipArchiveAsync(req, res, settings, clientIp);
                    return;
                }
                else if (requestPath == "/download")
                {
                    string? packName = req.QueryString["pack"]; string? fileName = req.QueryString["file"];
                    var pack = settings.SharedPacks.FirstOrDefault(p => p.Name == packName && p.IsSharing);
                    if (pack == null || string.IsNullOrEmpty(fileName)) { res.StatusCode = 400; return; }

                    string normalizedFileName = NormalizeZipPath(fileName);
                    if (Path.IsPathRooted(fileName) ||
                        normalizedFileName.Contains("../", StringComparison.Ordinal) ||
                        normalizedFileName.Contains("/..", StringComparison.Ordinal))
                    {
                        res.StatusCode = 400;
                        LogRequest(req, $"⚠️ 危険なトラバーサルアクセスを検知して遮断しました: {fileName}");
                        return;
                    }

                    var packContent = await ResolvePackContentAsync(pack);
                    var fileEntry = packContent?.Manifest.Files.FirstOrDefault(file =>
                        NormalizeZipPath(file.Path).Equals(normalizedFileName, StringComparison.OrdinalIgnoreCase));
                    if (packContent == null ||
                        fileEntry == null ||
                        !PackSyncPolicy.IsManagedPath(normalizedFileName, packContent.Manifest))
                    {
                        res.StatusCode = 404;
                        return;
                    }
                    if (ModDistribution.Jar(fileEntry.Path)) { res.StatusCode=403; return; }
                    fileName = normalizedFileName;
                    string fullPath = ResolvePackFilePath(packContent, fileEntry);

                    if (File.Exists(fullPath))
                    {
                        res.ContentType = "application/octet-stream";
                        using var fs = File.OpenRead(fullPath);
                        long fileLength = fs.Length;

                        long start = 0;
                        bool isPartial = false;
                        string? rangeHeader = req.Headers["Range"];

                        if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes="))
                        {
                            var rangeParts = rangeHeader.Substring(6).Split('-');
                            if (long.TryParse(rangeParts[0], out long parsedStart) && parsedStart >= 0)
                            {
                                start = parsedStart;
                                if (start < fileLength)
                                {
                                    isPartial = true;
                                }
                            }
                        }

                        if (isPartial)
                        {
                            res.StatusCode = 206;
                            res.Headers.Add("Content-Range", $"bytes {start}-{fileLength - 1}/{fileLength}");
                            res.ContentLength64 = fileLength - start;
                            fs.Position = start;
                        }
                        else
                        {
                            res.StatusCode = 200;
                            res.ContentLength64 = fileLength;
                        }

                        byte[] buffer = new byte[65536];
                        int read;
                        long totalSent = start;
                        long sessionRead = 0;
                        var downloadSw = Stopwatch.StartNew();
                        long lastProgressReportMs = 0;
                        string transferId = Guid.NewGuid().ToString("N");
                        var transferClient = GetTransferClientInfo(req, settings);

                        DownloadProgressUpdated?.Invoke(this, new DownloadProgressEventArgs(
                            transferId, clientIp, packName ?? "Unknown", fileName,
                            totalSent, fileLength, 0, false,
                            transferClient.ClientId, transferClient.ClientName, transferClient.SessionId));

                        try
                        {
                            while ((read = await fs.ReadAsync(buffer, 0, buffer.Length)) > 0)
                            {
                                await res.OutputStream.WriteAsync(buffer, 0, read);
                                totalSent += read;
                                sessionRead += read;

                                // ★追加: セッション経過時間から通信速度(Bytes/sec)をリアルタイム計測
                                double elapsedSec = downloadSw.Elapsed.TotalSeconds;
                                double speedBytesPerSec = elapsedSec > 0.05 ? sessionRead / elapsedSec : 0;

                                long elapsedMs = downloadSw.ElapsedMilliseconds;
                                if (elapsedMs - lastProgressReportMs >= 100 || totalSent >= fileLength)
                                {
                                    lastProgressReportMs = elapsedMs;
                                    DownloadProgressUpdated?.Invoke(this, new DownloadProgressEventArgs(
                                        transferId, clientIp, packName ?? "Unknown", fileName,
                                        totalSent, fileLength, speedBytesPerSec, false,
                                        transferClient.ClientId, transferClient.ClientName, transferClient.SessionId));
                                }
                            }
                            DownloadProgressUpdated?.Invoke(this, new DownloadProgressEventArgs(
                                transferId, clientIp, packName ?? "Unknown", fileName,
                                totalSent, fileLength, 0, true,
                                transferClient.ClientId, transferClient.ClientName, transferClient.SessionId));
                        }
                        catch (Exception)
                        {
                            DownloadProgressUpdated?.Invoke(this, new DownloadProgressEventArgs(
                                transferId, clientIp, packName ?? "Unknown", fileName,
                                totalSent, fileLength, 0, true,
                                transferClient.ClientId, transferClient.ClientName, transferClient.SessionId, interrupted: true));
                            throw;
                        }
                    }
                    else res.StatusCode = 404;
                }
                else res.StatusCode = 404;
            }
            catch (Exception ex)
            {
                try { res.StatusCode = 500; } catch { }
                // ホストUIログへ残し、クライアントへもJSONボディで理由を返す。
                LogRequest(req, $"内部エラー: {ex.Message}");
                try
                {
                    await SendJsonResponseAsync(res, JsonSerializer.Serialize(new
                    {
                        error = ex.Message,
                        path = requestPath
                    }));
                }
                catch { }
            }
            finally
            {
                try { res.Close(); } catch { }
            }
        }

        private async Task<MinecraftStatusSnapshot> GetMinecraftStatusSnapshotAsync()
        {
            string status = "Stopped";
            int online = 0;
            int max = 0;
            var names = new List<string>();

            using Process? process = FindMinecraftServerProcess();
            if (process != null)
            {
                status = "Running";
                DateTime? processStartedAtUtc = TryGetProcessStartTimeUtc(process);
                bool? processResponding = TryGetProcessResponding(process);
                var ping = await new MinecraftPingService().PingAsync().ConfigureAwait(false);
                if (ping != null)
                {
                    online = ping.OnlinePlayers;
                    max = ping.MaxPlayers;
                    names = ping.PlayerNames;
                }
                else if (processResponding == false)
                {
                    status = "Unresponsive";
                }
                else if (!processStartedAtUtc.HasValue ||
                    DateTime.UtcNow - processStartedAtUtc.Value >= MinecraftStartupGracePeriod)
                {
                    status = "PingFailed";
                }
                else
                {
                    status = "Starting";
                }
            }
            else
            {
                // headlessサーバー(ウィンドウなし)はPing成功で稼働とみなす。
                var headlessPing = await new MinecraftPingService().PingAsync().ConfigureAwait(false);
                if (headlessPing != null)
                {
                    status = "Running";
                    online = headlessPing.OnlinePlayers;
                    max = headlessPing.MaxPlayers;
                    names = headlessPing.PlayerNames;
                }
            }

            return new MinecraftStatusSnapshot
            {
                Status = status,
                PlayersOnline = online,
                PlayersMax = max,
                PlayerNames = names,
                StatusCheckedAtUtc = DateTime.UtcNow,
                HostServerStartedAtUtc = _startedAtUtc == default ? null : _startedAtUtc
            };
        }

        private async Task SendMobileOverviewAsync(
            HttpListenerRequest req,
            HttpListenerResponse res,
            AppSettings settings)
        {
            int requestedLines = int.TryParse(req.QueryString["lines"], out int parsedLines)
                ? parsedLines
                : 60;
            int lineCount = Math.Clamp(requestedLines, 1, MaximumMobileLogLines);
            MinecraftStatusSnapshot status = await GetMinecraftStatusSnapshotAsync();
            var hostLogs = _recentHostLogs
                .ToArray()
                .TakeLast(lineCount)
                .Select(log => new
                {
                    log.TimestampUtc,
                    log.Message
                })
                .ToList();
            await SendJsonResponseAsync(res, JsonSerializer.Serialize(new
            {
                status.Status,
                status.PlayersOnline,
                status.PlayersMax,
                status.PlayerNames,
                status.StatusCheckedAtUtc,
                status.HostServerStartedAtUtc,
                HostName = Environment.MachineName,
                HostLogs = hostLogs,
                Announcement = settings.HostAnnouncement,
                AnnouncementAtUtc = settings.HostAnnouncementAtUtc
            }));
        }

        public List<ConnectedClientInfo> GetConnectedClients()
        {
            DateTime cutoff = DateTime.Now.AddMinutes(-5);
            foreach (var item in ConnectedClients.Where(kv => kv.Value.LastSeen < cutoff).ToList())
                ConnectedClients.TryRemove(item.Key, out _);
            AppSettings settings = _settingsService.LoadSettings();
            return ConnectedClients.Values
                .Select(client => new ConnectedClientInfo
                {
                    ClientId = client.ClientId,
                    ClientName = ResolveClientDisplayName(
                        settings,
                        client.ClientId,
                        string.Empty),
                    ClientIp = client.ClientIp,
                    LauncherVersion = client.LauncherVersion,
                    PackName = client.PackName,
                    PackVersion = client.PackVersion,
                    LastSeen = client.LastSeen
                })
                .OrderByDescending(client => client.LastSeen)
                .ToList();
        }

        private async Task ReceiveClientStatusAsync(
            HttpListenerRequest req,
            HttpListenerResponse res,
            string clientIp,
            AppSettings settings)
        {
            if (req.ContentLength64 < 0 || req.ContentLength64 > 64 * 1024)
            {
                res.StatusCode = 413;
                return;
            }
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
            string body = await reader.ReadToEndAsync();
            var report = JsonSerializer.Deserialize<ClientStatusReport>(body);
            if (report == null || string.IsNullOrWhiteSpace(report.ClientId))
            {
                res.StatusCode = 400;
                return;
            }

            string clientId = Truncate(report.ClientId.Trim(), 128);
            string reportedName = NormalizeClientText(report.ClientName, 128);
            string displayName = TrackKnownClient(
                settings,
                clientId,
                reportedName,
                report.LauncherVersion,
                report.PackName,
                report.PackVersion);
            ConnectedClients[clientId] = new ConnectedClientInfo
            {
                ClientId = clientId,
                ClientName = displayName,
                ClientIp = clientIp,
                LauncherVersion = Truncate(report.LauncherVersion ?? string.Empty, 32),
                PackName = Truncate(report.PackName ?? string.Empty, 128),
                PackVersion = report.PackVersion,
                LastSeen = DateTime.Now
            };
            res.StatusCode = 200;
        }

        private async Task ReceiveSyncProgressAsync(
            HttpListenerRequest req,
            HttpListenerResponse res,
            string clientIp,
            AppSettings settings)
        {
            if (req.ContentLength64 < 0 || req.ContentLength64 > 256 * 1024)
            {
                res.StatusCode = 413;
                return;
            }

            using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
            string body = await reader.ReadToEndAsync();
            var report = JsonSerializer.Deserialize<ClientSyncProgressReport>(body);
            if (report == null ||
                string.IsNullOrWhiteSpace(report.SessionId) ||
                string.IsNullOrWhiteSpace(report.ClientId))
            {
                res.StatusCode = 400;
                return;
            }

            report.SessionId = Truncate(report.SessionId.Trim(), 128);
            report.ClientId = Truncate(report.ClientId.Trim(), 128);
            string reportedName = NormalizeClientText(report.ClientName, 128);
            report.ClientName = ResolveClientDisplayName(
                settings,
                report.ClientId,
                reportedName);
            report.PackName = Truncate(report.PackName ?? string.Empty, 128);
            report.CurrentFileName = Truncate(report.CurrentFileName ?? string.Empty, 1024);
            report.Status = Truncate(report.Status ?? string.Empty, 64);
            report.Detail = Truncate(report.Detail ?? string.Empty, 2048);
            report.BytesDownloaded = Math.Max(0, report.BytesDownloaded);
            report.TotalBytes = Math.Max(0, report.TotalBytes);
            report.CompletedFiles = Math.Max(0, report.CompletedFiles);
            report.TotalFiles = Math.Max(0, report.TotalFiles);
            report.Percentage = Math.Clamp(report.Percentage, 0, 100);
            report.SpeedBytesPerSec = Math.Max(0, report.SpeedBytesPerSec);

            ClientSyncProgressUpdated?.Invoke(
                this,
                new ClientSyncProgressEventArgs(clientIp, report));
            res.StatusCode = 200;
        }

        private async Task ReceiveClientReportAsync(
            HttpListenerRequest req,
            HttpListenerResponse res,
            string clientIp,
            string reportType,
            AppSettings settings)
        {
            const long maximumReportBytes = CrashReports.MaxBytes;
            if (req.ContentLength64 < 0 || req.ContentLength64 > maximumReportBytes)
            {
                res.StatusCode = 413;
                return;
            }

            using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
            string json = await reader.ReadToEndAsync();
            if (Encoding.UTF8.GetByteCount(json) > maximumReportBytes)
            {
                res.StatusCode = 413;
                return;
            }

            string displayName = string.Empty;
            try
            {
                ClientReportPayload? payload = JsonSerializer.Deserialize<ClientReportPayload>(json);
                if (payload != null)
                {
                    payload.ReportType=reportType;
                    CrashReports.Sanitize(payload);
                    if (!string.IsNullOrWhiteSpace(payload.ClientId))
                    {
                        displayName = TrackKnownClient(settings,payload.ClientId,payload.ClientName,
                            payload.LauncherVersion,payload.PackName);
                        payload.ClientName = displayName;
                    }
                    if(reportType=="Crash") CrashReports.Analyze(payload,RequestDirectory??_dataDirectory);
                    json = JsonSerializer.Serialize(payload);
                }
            }
            catch (JsonException)
            {
                // 旧形式のレポートは受信内容をそのまま保持する。
            }

            string reportId = Guid.NewGuid().ToString("N");
            LogRequest(
                req,
                reportType.Equals("Crash", StringComparison.OrdinalIgnoreCase)
                    ? $"クラッシュログを受信しました (ID: {reportId})。"
                    : $"クライアントエラーログを受信しました (ID: {reportId})。",
                displayName);
            ClientReportReceived?.Invoke(
                this,
                new ClientReportEventArgs(clientIp, reportType, json));

            // レポートをデータフォルダへ永続化し、ホストUIの閉じ忘れ・再起動後も参照できるようにする。
            try
            {
                Directory.CreateDirectory(ReportsDirectory);
                await File.WriteAllTextAsync(
                    Path.Combine(ReportsDirectory, $"{DateTime.Now:yyyyMMdd-HHmmss}-{reportId}.json"),
                    json);
            }
            catch (Exception persistEx)
            {
                LogRequest(req, $"レポートの永続化に失敗しました: {persistEx.Message}", displayName);
            }

            var receipt = new ReportReceipt
            {
                ReportId = reportId,
                ReportType = reportType,
                HostName = Environment.MachineName,
                HostIp = req.LocalEndPoint?.Address.ToString() ?? "Unknown",
                ReceivedAtUtc = DateTime.UtcNow
            };
            await SendJsonResponseAsync(res, JsonSerializer.Serialize(receipt));
        }

        private static (string ClientId, string ClientName, string SessionId) GetTransferClientInfo(
            HttpListenerRequest req,
            AppSettings settings)
        {
            string clientId = NormalizeClientText(req.Headers["X-CraftSync-Client-Id"], 128);
            string reportedName = NormalizeClientText(req.Headers["X-CraftSync-Client-Name"], 128);
            return (
                clientId,
                ResolveClientDisplayName(settings, clientId, reportedName),
                Truncate(req.Headers["X-CraftSync-Session-Id"] ?? string.Empty, 128));
        }

        private async Task SendDiffResponseAsync(
            HttpListenerRequest req,
            HttpListenerResponse res,
            AppSettings settings)
        {
            if (req.ContentLength64 < 0 || req.ContentLength64 > 16L * 1024 * 1024)
            {
                res.StatusCode = 413;
                return;
            }
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
            string body = await reader.ReadToEndAsync();
            var request = JsonSerializer.Deserialize<DiffRequest>(body);
            if (request == null || string.IsNullOrWhiteSpace(request.PackName))
            {
                res.StatusCode = 400;
                return;
            }

            var pack = settings.SharedPacks.FirstOrDefault(p => p.Name == request.PackName && p.IsSharing);
            if (pack == null)
            {
                res.StatusCode = 404;
                return;
            }

            var packContent = await ResolvePackContentAsync(pack);
            if (packContent == null)
            {
                res.StatusCode = 404;
                return;
            }
            var hostManifest = packContent.Manifest;

            request.LocalFiles ??= new List<FileEntry>();
            request.ActualFiles ??= new List<string>();
            if (request.LocalFiles.Count > 50_000 || request.ActualFiles.Count > 50_000)
            {
                res.StatusCode = 413;
                return;
            }

            var hostFilesQuery = PackSyncPolicy.GetFilesForSync(
                hostManifest,
                isInitialInstall: false);
            var localFilesQuery = request.LocalFiles
                .Where(f => f != null && !string.IsNullOrWhiteSpace(f.Path))
                .Where(f => PackSyncPolicy.IsManagedPath(f.Path, hostManifest))
                .Where(f => !PackSyncPolicy.IsInitialSyncOnly(f.Path, hostManifest));

            var hostFiles = hostFilesQuery.ToDictionary(f => NormalizeZipPath(f.Path), StringComparer.OrdinalIgnoreCase);
            var localFiles = localFilesQuery
                .GroupBy(f => NormalizeZipPath(f.Path), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
            var response = new DiffResponse { HostPackVersion = hostManifest.PackVersion };

            foreach (var hostFile in hostFiles)
            {
                if (!localFiles.TryGetValue(hostFile.Key, out var localFile))
                {
                    response.Added.Add(hostFile.Key);
                    response.DownloadBytes += hostFile.Value.Size;
                    continue;
                }

                bool changed = !string.IsNullOrWhiteSpace(hostFile.Value.Hash) && !string.IsNullOrWhiteSpace(localFile.Hash)
                    ? !string.Equals(hostFile.Value.Hash, localFile.Hash, StringComparison.OrdinalIgnoreCase)
                    : hostFile.Value.Size != localFile.Size;
                if (changed)
                {
                    response.Modified.Add(hostFile.Key);
                    response.DownloadBytes += hostFile.Value.Size;
                }
            }

            var actualFiles = request.HasActualFileList
                ? request.ActualFiles.Where(path => !string.IsNullOrWhiteSpace(path)).Select(NormalizeZipPath)
                : localFiles.Keys;
            response.Deleted = actualFiles
                .Where(path => PackSyncPolicy.IsManagedPath(path, hostManifest))
                .Where(path => !PackSyncPolicy.IsInitialSyncOnly(path, hostManifest))
                .Where(path => !hostFiles.ContainsKey(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            response.IsUpToDate = response.Added.Count == 0 && response.Modified.Count == 0 && response.Deleted.Count == 0 && request.LocalPackVersion >= hostManifest.PackVersion;
            await SendJsonResponseAsync(res, JsonSerializer.Serialize(response));
        }

        private async Task SendZipArchiveAsync(
            HttpListenerRequest req,
            HttpListenerResponse res,
            AppSettings settings,
            string clientIp)
        {
            if (req.ContentLength64 < 0 || req.ContentLength64 > 4L * 1024 * 1024)
            {
                res.StatusCode = 413;
                return;
            }
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
            string body = await reader.ReadToEndAsync();
            var zipRequest = JsonSerializer.Deserialize<ZipDownloadRequest>(body);
            if (zipRequest == null || string.IsNullOrWhiteSpace(zipRequest.PackName) || zipRequest.Files == null || zipRequest.Files.Count == 0)
            {
                res.StatusCode = 400;
                return;
            }

            var pack = settings.SharedPacks.FirstOrDefault(p => p.Name == zipRequest.PackName && p.IsSharing);
            if (pack == null)
            {
                res.StatusCode = 404;
                return;
            }

            var packContent = await ResolvePackContentAsync(pack);
            if (packContent == null)
            {
                res.StatusCode = 404;
                return;
            }
            var requestedFiles = zipRequest.Files
                .Select(NormalizeZipPath)
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (requestedFiles.Count > 2000)
            {
                res.StatusCode = 413;
                return;
            }

            var files = new List<(string RelativePath, string FullPath, long Size)>();
            foreach (string relativePath in requestedFiles)
            {
                if (Path.IsPathRooted(relativePath) ||
                    relativePath.Contains("../", StringComparison.Ordinal) ||
                    relativePath.Contains("/..", StringComparison.Ordinal))
                {
                    res.StatusCode = 400;
                    LogRequest(req, $"⚠️ ZIP配信で危険なトラバーサルアクセスを検知して遮断しました: {relativePath}");
                    return;
                }

                var fileEntry = packContent.Manifest.Files.FirstOrDefault(file =>
                    NormalizeZipPath(file.Path).Equals(relativePath, StringComparison.OrdinalIgnoreCase));
                if (fileEntry == null ||
                    !PackSyncPolicy.IsManagedPath(relativePath, packContent.Manifest))
                {
                    res.StatusCode = 400;
                    return;
                }
                if (ModDistribution.Jar(fileEntry.Path)) { res.StatusCode=403; return; }
                string fullPath = ResolvePackFilePath(packContent, fileEntry);
                if (File.Exists(fullPath))
                {
                    files.Add((relativePath, fullPath, new FileInfo(fullPath).Length));
                }
            }

            if (files.Count != requestedFiles.Count)
            {
                res.StatusCode = 404;
                return;
            }

            long totalSourceBytes = files.Sum(f => f.Size);
            if (totalSourceBytes > 512L * 1024 * 1024)
            {
                res.StatusCode = 413;
                return;
            }
            long sentSourceBytes = 0;
            var sw = Stopwatch.StartNew();
            string zipName = $"craftsync_delta_{DateTime.Now:yyyyMMddHHmmss}.zip";
            string transferId = Guid.NewGuid().ToString("N");
            var transferClient = GetTransferClientInfo(req, settings);

            bool zipComplete = false;
            await ZipStreamSlots.WaitAsync();
            try
            {
                LogRequest(req, $"パック '{pack.Name}' の差分ZIP配信を開始 ({files.Count} ファイル / {FormatBytes(totalSourceBytes)})");
                res.StatusCode = 200;
                res.ContentType = "application/zip";
                res.SendChunked = true;
                res.Headers.Add("Content-Disposition", $"attachment; filename=\"{zipName}\"");

                DownloadProgressUpdated?.Invoke(this, new DownloadProgressEventArgs(
                    transferId, clientIp, pack.Name, "差分ZIP（圧縮前）",
                    0, totalSourceBytes, 0, false,
                    transferClient.ClientId, transferClient.ClientName, transferClient.SessionId));

                using (var archive = new ZipArchive(res.OutputStream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    byte[] buffer = new byte[65536];
                    long lastProgressReportMs = 0;
                    foreach (var file in files)
                    {
                        var entry = archive.CreateEntry(file.RelativePath, GetZipCompressionLevel(file.RelativePath));
                        using var entryStream = entry.Open();
                        using var fs = File.OpenRead(file.FullPath);
                        int read;
                        while ((read = await fs.ReadAsync(buffer, 0, buffer.Length)) > 0)
                        {
                            await entryStream.WriteAsync(buffer, 0, read);
                            sentSourceBytes += read;
                            long elapsedMs = sw.ElapsedMilliseconds;
                            if (elapsedMs - lastProgressReportMs >= 100 || sentSourceBytes >= totalSourceBytes)
                            {
                                lastProgressReportMs = elapsedMs;
                                double elapsedSec = sw.Elapsed.TotalSeconds;
                                double speedBytesPerSec = elapsedSec > 0.05 ? sentSourceBytes / elapsedSec : 0;
                                DownloadProgressUpdated?.Invoke(this, new DownloadProgressEventArgs(
                                    transferId, clientIp, pack.Name, "差分ZIP（圧縮前）",
                                    sentSourceBytes, totalSourceBytes, speedBytesPerSec, false,
                                    transferClient.ClientId, transferClient.ClientName, transferClient.SessionId));
                            }
                        }
                    }
                }

                zipComplete = true;
                LogRequest(req, $"パック '{pack.Name}' の差分ZIP配信が完了しました。");
            }
            finally
            {
                DownloadProgressUpdated?.Invoke(this, new DownloadProgressEventArgs(
                    transferId, clientIp, pack.Name, "差分ZIP（圧縮前）",
                    sentSourceBytes, totalSourceBytes, 0, true,
                    transferClient.ClientId, transferClient.ClientName, transferClient.SessionId, interrupted: !zipComplete));
                ZipStreamSlots.Release();
            }
        }

        private static CompressionLevel GetZipCompressionLevel(string relativePath)
        {
            string ext = Path.GetExtension(relativePath).ToLowerInvariant();
            string[] alreadyCompressed = { ".jar", ".zip", ".png", ".jpg", ".jpeg", ".webp", ".ogg", ".mp3", ".mp4", ".gz", ".xz", ".7z", ".rar" };
            return alreadyCompressed.Contains(ext) ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
        }

        private static string EnsureTrailingDirectorySeparator(string path)
        {
            if (path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)) return path;
            return path + Path.DirectorySeparatorChar;
        }

        private static string NormalizeZipPath(string path) => path.Replace("\\", "/").TrimStart('/');

        private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];

        private async Task<string> GetAppUpdateSha256Async(string filePath)
        {
            string fullPath = Path.GetFullPath(filePath);
            var info = new FileInfo(fullPath);
            if (!info.Exists) return string.Empty;
            info.Refresh();

            var cached = AppUpdateHashCache;
            if (cached != null &&
                cached.FilePath.Equals(fullPath, StringComparison.OrdinalIgnoreCase) &&
                cached.Length == info.Length &&
                cached.LastWriteTimeUtcTicks == info.LastWriteTimeUtc.Ticks)
            {
                return cached.Hash;
            }

            await AppUpdateHashLock.WaitAsync();
            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    info.Refresh();
                    long lengthBeforeHash = info.Length;
                    long writeTimeBeforeHash = info.LastWriteTimeUtc.Ticks;
                    cached = AppUpdateHashCache;
                    if (cached != null &&
                        cached.FilePath.Equals(fullPath, StringComparison.OrdinalIgnoreCase) &&
                        cached.Length == lengthBeforeHash &&
                        cached.LastWriteTimeUtcTicks == writeTimeBeforeHash)
                    {
                        return cached.Hash;
                    }

                    string hash = await AppUpdater.CalculateSha256Async(fullPath);
                    info.Refresh();
                    if (info.Length != lengthBeforeHash || info.LastWriteTimeUtc.Ticks != writeTimeBeforeHash) continue;

                    AppUpdateHashCache = new CachedFileHash
                    {
                        FilePath = fullPath,
                        Length = lengthBeforeHash,
                        LastWriteTimeUtcTicks = writeTimeBeforeHash,
                        Hash = hash
                    };
                    return hash;
                }

                throw new IOException("SHA256計算中に更新EXEが変更されました。");
            }
            finally
            {
                AppUpdateHashLock.Release();
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{(double)bytes / 1024 / 1024 / 1024:F2} GB";
            if (bytes >= 1024L * 1024) return $"{(double)bytes / 1024 / 1024:F1} MB";
            if (bytes >= 1024L) return $"{(double)bytes / 1024:F0} KB";
            return $"{bytes} B";
        }

        public void Dispose()
        {
            lock (_lifecycleLock) _disposed = true;
            Stop();
            GC.SuppressFinalize(this);
        }

        public async ValueTask DisposeAsync()
        {
            lock (_lifecycleLock) _disposed = true;
            await StopAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        private async Task SendJsonResponseAsync(HttpListenerResponse res, string json) { var buffer = Encoding.UTF8.GetBytes(json); res.ContentType = "application/json"; res.ContentLength64 = buffer.Length; await res.OutputStream.WriteAsync(buffer, 0, buffer.Length); }
    }
}
