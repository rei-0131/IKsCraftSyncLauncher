using IKsCraftSyncLauncher.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IKsCraftSyncLauncher.Services
{
    public partial class SyncClient
    {
        private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler { AllowAutoRedirect=false, MaxConnectionsPerServer=12 })
            { MaxResponseContentBufferSize=48L*1024*1024 };
        private static readonly HttpClient DeliveryClient = new(new SocketsHttpHandler { AllowAutoRedirect=false, UseCookies=false, MaxConnectionsPerServer=8 });
        internal ManifestTrust Trust { get; init; } = ManifestTrust.Local;
        internal HttpClient OfficialClient { get; init; } = DeliveryClient;
        internal bool ReuseInstalled { get; init; }
        public int ReusedJars { get; private set; }
        public long ReusedBytes { get; private set; }
        private readonly HttpClient _httpClient;
        private readonly int _maxKbps;
        private readonly int _maxParallel;
        private readonly string _clientId;
        private readonly string _clientName;
        private readonly SyncPauseController? _pauseController;

        private long _totalBytesToDownload = 0;
        private long _totalBytesDownloaded = 0;
        private int _completedSyncFiles;
        private int _appliedFiles;
        private readonly object _progressLock = new();
        private readonly SemaphoreSlim _postGate = new(1, 1);
        private SyncProgressInfo _latest = new();
        private long _lastRemoteProgressTick;
        private long _notificationVersion;
        public long ReceivedBytes { get; private set; }
        private readonly System.Diagnostics.Stopwatch _syncStopwatch = new System.Diagnostics.Stopwatch();
        public string CurrentSyncSessionId { get; private set; } = string.Empty;

        /// <summary>直近に握り潰された通信エラー。UI が「なぜ失敗したか」を表示できる。</summary>
        public string? LastError { get; private set; }

        private void RecordError(Exception ex)
        {
            LastError = $"{ex.GetType().Name}: {ex.Message}";
        }

        public SyncClient(
            int maxKbps = 0,
            int maxParallel = 3,
            string clientId = "",
            string clientName = "",
            SyncPauseController? pauseController = null)
        {
            _httpClient = SharedHttpClient;
            _maxKbps = maxKbps;
            _maxParallel = Math.Clamp(maxParallel,1,8);
            _clientId = clientId;
            _clientName = clientName;
            _pauseController = pauseController;
        }

        public async Task<List<string>> GetAvailablePacksAsync(string hostUrl)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{hostUrl.TrimEnd('/')}/packs");
            AddRequestHeaders(request);
            using HttpResponseMessage response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();
            string json = await response.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<List<string>>(json)
                ?? throw new InvalidDataException("ホストのパック一覧応答が空です。");
        }

        public async Task<ModpackManifest?> GetManifestAsync(
            string hostUrl,
            string packName,
            bool throwOnError = false)
        {
            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{hostUrl.TrimEnd('/')}/manifest?pack={Uri.EscapeDataString(packName)}");
                string pin = Trust.RegisteredId(hostUrl) ?? throw new ManifestTrustException(
                    "接続先の署名IDが未登録です。信頼できるホスト本人から別経路で受け取り、「署名IDを登録」で登録してください。");
                string challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                request.Headers.Add(ManifestTrust.ChallengeHeader, challenge);
                AddRequestHeaders(request);
                using HttpResponseMessage response = await _httpClient.SendAsync(request);
                response.EnsureSuccessStatusCode();
                byte[] body = await response.Content.ReadAsByteArrayAsync();
                ManifestTrust.Verify(pin, challenge, packName, body,
                    response.Headers.TryGetValues(ManifestTrust.KeyHeader, out var keys) ? string.Join(",", keys) : null,
                    response.Headers.TryGetValues(ManifestTrust.SignatureHeader, out var signatures) ? string.Join(",", signatures) : null);
                var manifest = JsonSerializer.Deserialize<ModpackManifest>(body)
                    ?? throw new InvalidDataException("ホストのmanifest応答が空です。");
                ValidateManifest(manifest);
                LastError = null;
                return manifest;
            }
            catch (Exception ex) when (!throwOnError && ex is not ManifestTrustException)
            {
                RecordError(ex);
                return null;
            }
        }

        public async Task<DiffResponse?> GetDiffAsync(string hostUrl, DiffRequest request, CancellationToken cancellationToken = default)
        {
            try
            {
                string json = JsonSerializer.Serialize(request);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var message = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl.TrimEnd('/')}/diff")
                {
                    Content = content
                };
                AddRequestHeaders(message, json);
                using var response = await _httpClient.SendAsync(message, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    RecordError(new HttpRequestException($"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})"));
                    return null;
                }
                var diff = JsonSerializer.Deserialize<DiffResponse>(await response.Content.ReadAsStringAsync(cancellationToken));
                if (diff != null)
                {
                    static bool Personal(string p) => string.Equals(p, "servers.dat", StringComparison.OrdinalIgnoreCase);
                    diff.Added.RemoveAll(Personal);
                    diff.Modified.RemoveAll(Personal);
                    diff.Deleted.RemoveAll(Personal);
                }
                LastError = null;
                return diff;
            }
            catch (Exception ex)
            {
                RecordError(ex);
                return null;
            }
        }

        public async Task ReportClientStatusAsync(string hostUrl, ClientStatusReport report, CancellationToken cancellationToken = default)
        {
            try
            {
                string json = JsonSerializer.Serialize(report);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl.TrimEnd('/')}/clientstatus")
                {
                    Content = content
                };
                AddRequestHeaders(request, json);
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                LastError = null;
            }
            catch (Exception ex)
            {
                RecordError(ex);
            }
        }

        public async Task<List<ConnectedClientInfo>> GetConnectedClientsAsync(string hostUrl)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{hostUrl.TrimEnd('/')}/clients");
                AddRequestHeaders(request);
                using var response = await _httpClient.SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    RecordError(new HttpRequestException($"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})"));
                    return new List<ConnectedClientInfo>();
                }
                var clients = JsonSerializer.Deserialize<List<ConnectedClientInfo>>(
                    await response.Content.ReadAsStringAsync()) ?? new List<ConnectedClientInfo>();
                LastError = null;
                return clients;
            }
            catch (Exception ex)
            {
                RecordError(ex);
                return new List<ConnectedClientInfo>();
            }
        }

        /// <summary>ホストの告知板を取得する。失敗時は LastError に記録して null を返す。</summary>
        public async Task<(string Text, DateTime AtUtc)?> GetAnnouncementAsync(
            string hostUrl,
            CancellationToken cancellationToken = default)
        {
            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{hostUrl.TrimEnd('/')}/announcement");
                AddRequestHeaders(request);
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    RecordError(new HttpRequestException($"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})"));
                    return null;
                }
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                string text = doc.RootElement.TryGetProperty("Text", out var textProp)
                    ? textProp.GetString() ?? string.Empty
                    : string.Empty;
                DateTime atUtc = doc.RootElement.TryGetProperty("AtUtc", out var atProp) &&
                    atProp.TryGetDateTime(out DateTime parsed)
                    ? parsed
                    : DateTime.MinValue;
                LastError = null;
                return (text, atUtc);
            }
            catch (Exception ex)
            {
                RecordError(ex);
                return null;
            }
        }

        // ★修正: キャンセルトークンに対応。レジューム可能な分だけダウンロード合計容量に加算。
        public async Task SyncFilesAsync(
            string hostUrl,
            string packName,
            ModpackManifest hostManifest,
            string localRootPath,
            IProgress<SyncProgressInfo> progress,
            CancellationToken cancellationToken,
            IEnumerable<string>? targetFilePaths = null,
            bool verifyExistingFilesByHash = false,
            bool deferCompletion = false)
        {
            ValidateManifest(hostManifest);
            ReusedJars=0;
            ReusedBytes=0;
            CurrentSyncSessionId = Guid.NewGuid().ToString("N");
            _completedSyncFiles = _appliedFiles = 0;
            _lastRemoteProgressTick = 0;
            _totalBytesToDownload = _totalBytesDownloaded = ReceivedBytes = 0;
            _syncStopwatch.Reset();
            _latest = new();
            progress = CreateSessionProgress(hostUrl, packName, progress);

            async Task FinishFilesAsync(string message)
            {
                if (deferCompletion) return;
                progress.Report(SyncProgressInfo.Stage(message, "完了"));
                await ReportSyncStateAsync(hostUrl, packName, "完了", message);
            }

            bool isInitialInstall = !File.Exists(Path.Combine(localRootPath, "manifest_local.json"));
            var targetFiles = PackSyncPolicy.GetFilesForSync(hostManifest, isInitialInstall).ToList();

            var explicitTargets = targetFilePaths?
                .Select(NormalizePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool hasExplicitTargets = explicitTargets != null;
            if (explicitTargets != null)
            {
                targetFiles = targetFiles.Where(f => explicitTargets.Contains(NormalizePath(f.Path))).ToList();
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (targetFiles.Count == 0)
            {
                await FinishFilesAsync("同期対象のファイルはありません。");
                return;
            }

            string stagingRoot = GetSafePath(localRootPath, ".craftsync-staging");
            Directory.CreateDirectory(stagingRoot);
            var syncFiles = new List<FileEntry>();
            var filesToDownload = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var preverifiedStagingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var manual = new List<FileEntry>();
            var reusable = ReuseInstalled && targetFiles.Any(f=>ModDistribution.Jar(f.Path))
                ? InstalledJars(localRootPath,cancellationToken) : new Dictionary<string,string>();

            int checkedFiles = 0;
            progress.Report(SyncProgressInfo.Files("同期対象を確認中", 0, targetFiles.Count));
            foreach (var fileInfo in targetFiles)
            {
                await WaitIfPausedAsync(cancellationToken);
                string localFilePath = GetSafePath(localRootPath, fileInfo.Path);
                bool jar=ModDistribution.Jar(fileInfo.Path);
                bool needsSync = hasExplicitTargets && !jar || await NeedsLocalSyncAsync(fileInfo, localFilePath, jar || verifyExistingFilesByHash, cancellationToken);
                if (!needsSync)
                {
                    progress.Report(SyncProgressInfo.Files("同期対象を確認中", ++checkedFiles, targetFiles.Count, fileInfo.Path));
                    continue;
                }

                syncFiles.Add(fileInfo);
                string stagingPath = GetSafePath(stagingRoot, fileInfo.Path);
                long bytesNeeded = GetStagingBytesNeeded(fileInfo, stagingPath);
                bool stagingExists = File.Exists(stagingPath);
                bool needsDownload = !stagingExists || bytesNeeded > 0;
                if (stagingExists && bytesNeeded == 0)
                {
                    bool valid = true;
                    if (!string.IsNullOrWhiteSpace(fileInfo.Hash))
                    {
                        string stagingHash = await CalculateHashAsync(stagingPath, cancellationToken);
                        valid = string.Equals(stagingHash, fileInfo.Hash, StringComparison.OrdinalIgnoreCase);
                    }

                    if (valid)
                    {
                        preverifiedStagingFiles.Add(fileInfo.Path);
                    }
                    else
                    {
                        File.Delete(stagingPath);
                        bytesNeeded = fileInfo.Size;
                        needsDownload = true;
                    }
                }
                if (needsDownload && jar && reusable.TryGetValue(fileInfo.Hash,out var candidate) &&
                    await StageCopyAsync(fileInfo,candidate,stagingPath,cancellationToken))
                {
                    needsDownload=false;
                    preverifiedStagingFiles.Add(fileInfo.Path);
                    ReusedJars++;
                    ReusedBytes+=fileInfo.Size;
                }
                if (needsDownload && jar && string.IsNullOrEmpty(fileInfo.Origin?.Url))
                {
                    manual.Add(fileInfo);
                    needsDownload=false;
                }
                if (needsDownload)
                {
                    _totalBytesToDownload += bytesNeeded;
                    filesToDownload.Add(fileInfo.Path);
                }
                progress.Report(SyncProgressInfo.Files("同期対象を確認中", ++checkedFiles, targetFiles.Count, fileInfo.Path));
            }

            if (syncFiles.Count == 0)
            {
                TryDeleteStagingDirectory(stagingRoot);
                await FinishFilesAsync("同期対象に変更はありません。");
                return;
            }

            if (manual.Count>0) throw new ManualModsRequired(manual,localRootPath);
            var downloadFiles = syncFiles.Where(f => filesToDownload.Contains(f.Path)).OrderByDescending(f=>f.Size).ToList();
            bool zipSucceeded = false;
            bool hasResumableFiles = downloadFiles.Any(file =>
            {
                string stagingPath = GetSafePath(stagingRoot, file.Path);
                return File.Exists(stagingPath) && new FileInfo(stagingPath).Length > 0;
            });
            var zipFiles=downloadFiles.Where(f=>!ModDistribution.Jar(f.Path)).ToList();
            if (!hasResumableFiles && ShouldUseDeltaZip(zipFiles, hasExplicitTargets || isInitialInstall))
            {
                _syncStopwatch.Start();
                try
                {
                    await DownloadFilesAsZipAsync(hostUrl, packName, zipFiles, stagingRoot, progress, cancellationToken);
                    await VerifyStagedFilesAsync(zipFiles, stagingRoot, preverifiedStagingFiles, progress, cancellationToken);
                    foreach (var f in zipFiles)
                    {
                        filesToDownload.Remove(f.Path);
                        preverifiedStagingFiles.Add(f.Path);
                        _totalBytesToDownload-=f.Size;
                    }
                    zipSucceeded = filesToDownload.Count==0;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DeleteStagedFiles(zipFiles, stagingRoot);
                    _totalBytesDownloaded = 0;
                    _syncStopwatch.Restart();
                    progress.Report(SyncProgressInfo.Stage("差分ZIPの取得・検証に失敗したため個別ダウンロードに切り替えます", "再試行中"));
                }
            }

            if (!zipSucceeded)
            {
                _syncStopwatch.Start();
                _completedSyncFiles = 0;
                if (filesToDownload.Count > 0)
                    progress.Report(SyncProgressInfo.Transfer("ファイルをダウンロード中", 0, _totalBytesToDownload, 0)
                        with { TotalFiles = filesToDownload.Count });
                await Parallel.ForEachAsync(downloadFiles.Where(f => filesToDownload.Contains(f.Path)),
                    new ParallelOptions { MaxDegreeOfParallelism=_maxParallel,CancellationToken=cancellationToken },
                    async (fileInfo,downloadToken) =>
                    {
                        await WaitIfPausedAsync(downloadToken);
                        downloadToken.ThrowIfCancellationRequested();
                        string stagingPath = GetSafePath(stagingRoot, fileInfo.Path);
                        string? dirPath = Path.GetDirectoryName(stagingPath);
                        if (!string.IsNullOrEmpty(dirPath) && !Directory.Exists(dirPath)) Directory.CreateDirectory(dirPath);

                        bool official=ModDistribution.Jar(fileInfo.Path);
                        string url=official ? fileInfo.Origin!.Url :
                            $"{hostUrl.TrimEnd('/')}/download?pack={Uri.EscapeDataString(packName)}&file={Uri.EscapeDataString(fileInfo.Path)}";
                        for(int attempt=0; ; attempt++)
                        {
                            try
                            {
                                await DownloadFileWithProgressAsync(url,stagingPath,fileInfo.Size,progress,fileInfo.Path,
                                    filesToDownload.Count,downloadToken,official);
                                break;
                            }
                            catch(Exception e) when (!downloadToken.IsCancellationRequested && attempt<2 &&
                                e is HttpIOException or EndOfStreamException or OperationCanceledException or
                                HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout or HttpStatusCode.InternalServerError })
                            {
                                progress.Report(SyncProgressInfo.Stage($"再接続 {attempt+1}/2  {fileInfo.Path}","再試行中"));
                                await Task.Delay(500 << attempt,downloadToken);
                            }
                            catch(Exception e) when (official && !downloadToken.IsCancellationRequested &&
                                e is HttpRequestException or HttpIOException or EndOfStreamException or OperationCanceledException)
                            {
                                string cause=e is HttpRequestException { StatusCode: {} status } ? $"HTTP {(int)status}" : "通信エラー";
                                fileInfo.Origin=fileInfo.Origin! with {Url="",Note=$"公式ファイルを取得できません（{cause}）。配布元を確認してください。"};
                                lock(manual) manual.Add(fileInfo);
                                break;
                            }
                        }
                    });
                if(manual.Count>0) throw new ManualModsRequired(manual,localRootPath);
                ReceivedBytes += _totalBytesDownloaded;
                await VerifyStagedFilesAsync(syncFiles, stagingRoot, preverifiedStagingFiles, progress, cancellationToken);
            }

            foreach(var jar in syncFiles.Where(f=>ModDistribution.Jar(f.Path)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                PackAudit.Inspect(GetSafePath(stagingRoot,jar.Path),jar.Hash);
            }
            await CommitStagedFilesAsync(syncFiles, stagingRoot, localRootPath, progress, cancellationToken);
            _appliedFiles = syncFiles.Count;
            _syncStopwatch.Stop();
            TryDeleteStagingDirectory(stagingRoot);
            await FinishFilesAsync("検証・置換まで完了しました！");
        }

        // 同期後の整理・起動準備も同じセッションに紐付ける。
        public IProgress<SyncProgressInfo> CreateSessionProgress(
            string hostUrl, string packName, IProgress<SyncProgressInfo> local) =>
            new DelegatingProgress<SyncProgressInfo>(info =>
            {
                lock (_progressLock)
                {
                    local.Report(info);
                    bool changed = info.Status != _latest.Status;
                    _latest = info;
                    if (string.IsNullOrWhiteSpace(_clientId) || info.Status == "完了" ||
                        _pauseController?.IsPaused == true) return;
                    long now = Environment.TickCount64;
                    if (!changed && now - _lastRemoteProgressTick < 400) return;
                    _lastRemoteProgressTick = now;
                    _ = SendOrderedAsync(hostUrl, CreateSyncProgressReport(packName, info), false, CancellationToken.None);
                }
            });

        public Task ReportSyncStateAsync(string hostUrl, string packName, string status,
            string detail, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(_clientId) || string.IsNullOrWhiteSpace(CurrentSyncSessionId))
                return Task.CompletedTask;
            lock (_progressLock)
            {
                var snapshot = status == "完了"
                    ? SyncProgressInfo.Files(detail, _appliedFiles, _appliedFiles, status: status) with
                      { BytesDownloaded = ReceivedBytes, TotalBytes = ReceivedBytes }
                    : _latest with { Status = status, Message = detail, SpeedBytesPerSec = 0 };
                return SendOrderedAsync(hostUrl, CreateSyncProgressReport(packName, snapshot), true, cancellationToken);
            }
        }

        // 通信中に工程が変わった場合は、送信待ちの古い通常通知だけを破棄する。
        private async Task SendOrderedAsync(string hostUrl, ClientSyncProgressReport report,
            bool required, CancellationToken token)
        {
            long version = Interlocked.Increment(ref _notificationVersion);
            await _postGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!required && version != Interlocked.Read(ref _notificationVersion)) return;
                await PostSyncProgressAsync(hostUrl, report, token).ConfigureAwait(false);
            }
            finally { _postGate.Release(); }
        }

        private ClientSyncProgressReport CreateSyncProgressReport(
            string packName,
            SyncProgressInfo info)
        {
            return new ClientSyncProgressReport
            {
                SessionId = CurrentSyncSessionId,
                ClientId = _clientId,
                ClientName = _clientName,
                PackName = packName,
                CurrentFileName = info.CurrentFileName,
                BytesDownloaded = info.BytesDownloaded,
                TotalBytes = info.TotalBytes,
                CompletedFiles = info.CompletedFiles,
                TotalFiles = info.TotalFiles,
                SpeedBytesPerSec = info.SpeedBytesPerSec,
                Percentage = info.Percentage,
                IsIndeterminate = info.IsIndeterminate,
                Status = string.IsNullOrWhiteSpace(info.Status) ? "同期中" : info.Status,
                Detail = info.Message
            };
        }

        private async Task PostSyncProgressAsync(
            string hostUrl,
            ClientSyncProgressReport report,
            CancellationToken cancellationToken)
        {
            try
            {
                using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    timeoutSource.Token);
                string json = JsonSerializer.Serialize(report);
                using var signedContent = new StringContent(json, Encoding.UTF8, "application/json");
                using var request = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{hostUrl.TrimEnd('/')}/syncprogress")
                {
                    Content = signedContent
                };
                AddRequestHeaders(request, json);
                using var response = await _httpClient.SendAsync(request, linkedSource.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 進捗通知失敗でファイル同期自体を失敗させない。
            }
        }

        private void AddRequestHeaders(HttpRequestMessage request, string body = "")
        {
            if (!string.IsNullOrWhiteSpace(_clientId))
                request.Headers.TryAddWithoutValidation("X-CraftSync-Client-Id", _clientId);
            if (!string.IsNullOrWhiteSpace(_clientName))
                request.Headers.TryAddWithoutValidation("X-CraftSync-Client-Name", _clientName);
            if (!string.IsNullOrWhiteSpace(CurrentSyncSessionId))
                request.Headers.TryAddWithoutValidation("X-CraftSync-Session-Id", CurrentSyncSessionId);
        }

        private bool ShouldUseDeltaZip(List<FileEntry> files, bool hasExplicitTargets)
        {
            if (!hasExplicitTargets || files.Count is <8 or >2000) return false;

            long totalBytes = files.Sum(f => f.Size);
            if (totalBytes <= 0 || totalBytes > 512L * 1024 * 1024) return false;

            int smallFileCount = files.Count(f => f.Size <= 8L * 1024 * 1024);
            return smallFileCount >= files.Count * 0.7 || files.Count >= 30;
        }

        private async Task DownloadFilesAsZipAsync(string hostUrl, string packName, List<FileEntry> files, string localRootPath, IProgress<SyncProgressInfo> progress, CancellationToken cancellationToken)
        {
            var requestBody = new ZipDownloadRequest
            {
                PackName = packName,
                Files = files.Select(f => f.Path).ToList()
            };

            string tempZipPath = Path.Combine(localRootPath, $".craftsync-delta-{Guid.NewGuid():N}.zip");
            try
            {
                progress.Report(SyncProgressInfo.Stage("差分ZIPの応答を待っています", "ZIP要求中"));
                string json = JsonSerializer.Serialize(requestBody);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{hostUrl.TrimEnd('/')}/downloadzip")
                {
                    Content = content
                };
                AddRequestHeaders(request, json);
                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                response.EnsureSuccessStatusCode();

                long? contentLength = response.Content.Headers.ContentLength;
                long sourceFileBytes = files.Sum(file => file.Size);
                long maximumZipBytes = sourceFileBytes + 32L * 1024 * 1024;
                if (contentLength > maximumZipBytes) throw new InvalidDataException("差分ZIPの応答サイズが想定上限を超えています。");
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using (var fs = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                {
                    byte[] buffer = new byte[65536];
                    long zipBytesDownloaded = 0;
                    int read;
                    var zipSw = System.Diagnostics.Stopwatch.StartNew();
                    long lastReport = 0;
                    void ReportZip() => progress.Report(SyncProgressInfo.Transfer(
                        "差分ZIPをダウンロード中", zipBytesDownloaded, contentLength, zipSw.Elapsed.TotalSeconds, "差分ZIP"));
                    ReportZip();

                    while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                    {
                        await WaitIfPausedAsync(cancellationToken);
                        if (zipBytesDownloaded + read > maximumZipBytes)
                            throw new InvalidDataException("差分ZIPの受信量が想定上限を超えています。");
                        await fs.WriteAsync(buffer, 0, read, cancellationToken);
                        zipBytesDownloaded += read;
                        ReceivedBytes += read;

                        if (_maxKbps > 0)
                        {
                            double elapsedSec = zipSw.Elapsed.TotalSeconds;
                            if (elapsedSec > 0.05)
                            {
                                double currentSpeed = zipBytesDownloaded / elapsedSec;
                                double targetSpeed = _maxKbps * 1024.0;
                                if (currentSpeed > targetSpeed)
                                {
                                    double expectedTime = zipBytesDownloaded / targetSpeed;
                                    double sleepSec = expectedTime - elapsedSec;
                                    if (sleepSec > 0.01) await Task.Delay((int)(sleepSec * 1000), cancellationToken);
                                }
                            }
                        }

                        if (zipSw.ElapsedMilliseconds - lastReport >= 100)
                        {
                            lastReport = zipSw.ElapsedMilliseconds;
                            ReportZip();
                        }
                    }
                    ReportZip();
                }

                await ExtractZipSafelyAsync(tempZipPath, localRootPath, files, progress, cancellationToken);
            }
            finally
            {
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            }
        }

        private async Task ExtractZipSafelyAsync(
            string zipPath,
            string localRootPath,
            List<FileEntry> expectedFiles,
            IProgress<SyncProgressInfo> progress,
            CancellationToken cancellationToken)
        {
            string fullRoot = EnsureTrailingDirectorySeparator(Path.GetFullPath(localRootPath));
            var remainingPaths = expectedFiles.ToDictionary(f => NormalizePath(f.Path).TrimStart('/'),
                f => f.Size, StringComparer.OrdinalIgnoreCase);
            using var archive = ZipFile.OpenRead(zipPath);
            var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
            int totalEntries = expectedFiles.Count;
            if (entries.Count != totalEntries) throw new InvalidDataException("差分ZIPのファイル数が一致しません。");
            progress.Report(SyncProgressInfo.Files("差分ZIPを展開中", 0, totalEntries, status: "展開中"));
            int processedEntries = 0;

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WaitIfPausedAsync(cancellationToken);

                string relativePath = NormalizePath(entry.FullName).TrimStart('/');
                if (!remainingPaths.Remove(relativePath, out long expectedSize) || expectedSize != entry.Length)
                    throw new InvalidDataException($"ZIP内に未要求・重複・サイズ不一致のファイルが含まれています: {entry.FullName}");
                string destinationPath = GetSafePath(fullRoot,relativePath);
                if (!destinationPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"ZIP内に危険なパスが含まれています: {entry.FullName}");

                string? dir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                using (var entryStream = entry.Open())
                using (var fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                {
                    await ProgressCopy.CopyAsync(entryStream,fs,expectedSize,null,"展開中",cancellationToken,expectedSize);
                }

                progress.Report(SyncProgressInfo.Files("差分ZIPを展開中", ++processedEntries, totalEntries, relativePath, "展開中"));
            }

            if (remainingPaths.Count > 0)
                throw new InvalidDataException($"ZIP内に不足ファイルがあります: {string.Join(", ", remainingPaths.Take(5))}");
        }

        private async Task<bool> NeedsLocalSyncAsync(FileEntry fileInfo, string localFilePath, bool verifyExistingFilesByHash, CancellationToken cancellationToken)
        {
            if (!File.Exists(localFilePath)) return true;

            long localSize = new FileInfo(localFilePath).Length;
            if (localSize != fileInfo.Size) return true;
            if (!verifyExistingFilesByHash || string.IsNullOrEmpty(fileInfo.Hash)) return false;

            string localHash = await CalculateHashAsync(localFilePath, cancellationToken);
            return !string.Equals(localHash, fileInfo.Hash, StringComparison.OrdinalIgnoreCase);
        }

        private static long GetStagingBytesNeeded(FileEntry fileInfo, string stagingPath)
        {
            if (!File.Exists(stagingPath)) return fileInfo.Size;
            long stagingSize = new FileInfo(stagingPath).Length;
            if (stagingSize < fileInfo.Size) return fileInfo.Size - stagingSize;
            if (stagingSize > fileInfo.Size)
            {
                File.Delete(stagingPath);
                return fileInfo.Size;
            }
            return 0;
        }

        private async Task VerifyStagedFilesAsync(
            List<FileEntry> files,
            string stagingRoot,
            HashSet<string> preverifiedFiles,
            IProgress<SyncProgressInfo> progress,
            CancellationToken cancellationToken)
        {
            progress.Report(SyncProgressInfo.Files("一時ファイルを検証中", 0, files.Count, status: "検証中"));
            for (int i = 0; i < files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WaitIfPausedAsync(cancellationToken);
                var file = files[i];
                string stagingPath = GetSafePath(stagingRoot, file.Path);
                if (!File.Exists(stagingPath)) throw new InvalidDataException($"一時領域にファイルがありません: {file.Path}");
                if (new FileInfo(stagingPath).Length != file.Size)
                {
                    File.Delete(stagingPath);
                    throw new InvalidDataException($"ファイルサイズが一致しません: {file.Path}");
                }

                if (!preverifiedFiles.Contains(file.Path) && !string.IsNullOrWhiteSpace(file.Hash))
                {
                    string hash = await CalculateHashAsync(stagingPath, cancellationToken);
                    if (!string.Equals(hash, file.Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(stagingPath);
                        throw new InvalidDataException($"SHA256検証に失敗しました: {file.Path}");
                    }
                }

                progress.Report(SyncProgressInfo.Files("一時ファイルを検証中", i + 1, files.Count, file.Path, "検証中"));
            }
        }

        private async Task CommitStagedFilesAsync(List<FileEntry> files, string stagingRoot, string localRootPath, IProgress<SyncProgressInfo> progress, CancellationToken cancellationToken)
        {
            // 反映開始後にキャンセルすると新旧ファイルが混在するため、開始直前だけ受け付ける。
            cancellationToken.ThrowIfCancellationRequested();

            string backupRoot = Path.Combine(localRootPath, $".craftsync-backup-{Guid.NewGuid():N}");
            var committed = new List<(string DestinationPath, string BackupPath, bool HadExistingFile)>();
            bool mayDeleteBackup = false;

            try
            {
                await WaitIfPausedAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                progress.Report(SyncProgressInfo.Files("検証済みファイルを反映中", 0, files.Count, status: "反映中"));
                Directory.CreateDirectory(backupRoot);
                for (int i = 0; i < files.Count; i++)
                {
                    var file = files[i];
                    string stagingPath = GetSafePath(stagingRoot, file.Path);
                    string destinationPath = GetSafePath(localRootPath, file.Path);
                    if (ModExclusion.IsModJar(file.Path) && (ModExclusion.BlockedName(file.Path) ||
                        ModExclusion.ContainsBlockedMod(stagingPath) || ModExclusion.Excluded(file.Path, destinationPath)))
                        throw new InvalidDataException($"{file.Path} の同期を停止しました。{ModExclusion.Message}");
                    string backupPath = GetSafePath(backupRoot, file.Path);
                    string? destinationDir = Path.GetDirectoryName(destinationPath);
                    if (!string.IsNullOrEmpty(destinationDir)) Directory.CreateDirectory(destinationDir);

                    bool hadExistingFile = File.Exists(destinationPath);
                    if (hadExistingFile)
                    {
                        string? backupDir = Path.GetDirectoryName(backupPath);
                        if (!string.IsNullOrEmpty(backupDir)) Directory.CreateDirectory(backupDir);
                        File.Move(destinationPath, backupPath, true);
                    }

                    committed.Add((destinationPath, backupPath, hadExistingFile));
                    File.Move(stagingPath, destinationPath, true);
                    progress.Report(SyncProgressInfo.Files("検証済みファイルを反映中", i + 1, files.Count, file.Path, "反映中"));
                    await Task.Yield();
                }

                mayDeleteBackup = true;
            }
            catch (Exception commitError)
            {
                progress.Report(SyncProgressInfo.Files("変更を取り消し中", 0, committed.Count, status: "復元中"));
                var rollbackErrors = new List<Exception>();
                for (int i = committed.Count - 1; i >= 0; i--)
                {
                    var item = committed[i];
                    try
                    {
                        if (File.Exists(item.DestinationPath)) File.Delete(item.DestinationPath);
                        if (item.HadExistingFile && File.Exists(item.BackupPath))
                        {
                            string? destinationDir = Path.GetDirectoryName(item.DestinationPath);
                            if (!string.IsNullOrEmpty(destinationDir)) Directory.CreateDirectory(destinationDir);
                            File.Move(item.BackupPath, item.DestinationPath, true);
                        }
                    }
                    catch (Exception rollbackError)
                    {
                        rollbackErrors.Add(rollbackError);
                    }
                    progress.Report(SyncProgressInfo.Files("変更を取り消し中", committed.Count - i, committed.Count,
                        Path.GetFileName(item.DestinationPath), "復元中"));
                }

                if (rollbackErrors.Count == 0)
                {
                    mayDeleteBackup = true;
                    throw;
                }

                throw new AggregateException(
                    $"同期ファイルの反映と復元に失敗しました。復元用ファイルは次の場所に残しています: {backupRoot}",
                    new[] { commitError }.Concat(rollbackErrors));
            }
            finally
            {
                if (mayDeleteBackup)
                {
                    try { if (Directory.Exists(backupRoot)) Directory.Delete(backupRoot, true); } catch { }
                }
            }
        }

        private static void DeleteStagedFiles(IEnumerable<FileEntry> files, string stagingRoot)
        {
            foreach (var file in files)
            {
                try
                {
                    string path = GetSafePath(stagingRoot, file.Path);
                    if (File.Exists(path)) File.Delete(path);
                }
                catch { }
            }
        }

        private static void TryDeleteStagingDirectory(string stagingRoot)
        {
            try
            {
                if (!Directory.Exists(stagingRoot)) return;
                foreach (string directory in Directory.GetDirectories(stagingRoot, "*", SearchOption.AllDirectories).OrderByDescending(path => path.Length))
                {
                    if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
                }
                if (Directory.Exists(stagingRoot) && !Directory.EnumerateFileSystemEntries(stagingRoot).Any()) Directory.Delete(stagingRoot, true);
            }
            catch { }
        }

        internal static string GetSafePath(string rootPath, string relativePath, bool checkLinks=true)
        {
            string fullRoot = EnsureTrailingDirectorySeparator(Path.GetFullPath(rootPath));
            string fullPath = Path.GetFullPath(Path.Combine(fullRoot, NormalizePath(relativePath).TrimStart('/')));
            if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"危険な相対パスを検出しました: {relativePath}");
            if(checkLinks)
                for(string? p=fullPath; p!=null && p.Length>=fullRoot.Length-1; p=Path.GetDirectoryName(p))
                {
                    var attributes=new FileInfo(p).Attributes;
                    if((int)attributes!=-1 && attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new InvalidDataException($"同期先のリンクは使用できません。 {relativePath}");
                }
            return fullPath;
        }

        public static void ValidateManifest(ModpackManifest manifest)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            if (manifest.Files == null) throw new InvalidDataException("manifestのファイル一覧がありません。");
            if (manifest.Files.Count > 50_000) throw new InvalidDataException("manifestのファイル数が上限を超えています。");
            if (manifest.AllocatedMemoryGb is < 1 or > 64) throw new InvalidDataException("manifestのメモリ設定が範囲外です。");

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            string validationRoot = Path.Combine(Path.GetTempPath(), "craftsync-manifest-validation-root");
            foreach (var file in manifest.Files)
            {
                if (file == null || string.IsNullOrWhiteSpace(file.Path))
                    throw new InvalidDataException("manifestに空のファイルパスがあります。");
                if (file.Size < 0) throw new InvalidDataException($"manifestのファイルサイズが不正です: {file.Path}");
                if (Path.IsPathRooted(file.Path) || file.Path.StartsWith('/') || file.Path.StartsWith('\\'))
                    throw new InvalidDataException($"manifestに絶対パスがあります: {file.Path}");

                string normalizedPath = NormalizePath(file.Path).TrimStart('/');
                if(normalizedPath.Split('/').Any(s=>s.Length==0 || s.EndsWith('.') || s.EndsWith(' ') ||
                    s.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
                    System.Text.RegularExpressions.Regex.IsMatch(s,@"(?i)^(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)")))
                    throw new InvalidDataException("Windows で使用できない同期パスです。");
                if(file.Origin is {} origin && (!ModDistribution.Jar(file.Path) || origin.Url==null || origin.Page==null ||
                    origin.Url!="" && !ModDistribution.DownloadUrl(origin.Url) || origin.Page!="" && !ModDistribution.Page(origin.Page)))
                    throw new InvalidDataException($"許可されていない配布先です。 {file.Path}");
                string validatedFullPath = GetSafePath(validationRoot, normalizedPath,false);
                string canonicalPath = NormalizePath(Path.GetRelativePath(validationRoot, validatedFullPath));
                if (!canonicalPath.Equals(normalizedPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"manifestのファイルパスが正規形ではありません: {file.Path}");
                bool managedPath = PackSyncPolicy.IsManagedPath(normalizedPath, manifest);
                // v4.4.1 以前の一覧は受理するが、クライアント固有のサーバー一覧は同期しない。
                if (!managedPath && !normalizedPath.Equals("servers.dat", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"manifestに管理対象外のパスがあります: {file.Path}");
                if (!paths.Add(normalizedPath)) throw new InvalidDataException($"manifestに重複したパスがあります: {file.Path}");

                if (string.IsNullOrWhiteSpace(file.Hash) ||
                    file.Hash.Length != 64 || file.Hash.Any(character => !Uri.IsHexDigit(character)))
                {
                    throw new InvalidDataException($"manifestのSHA256形式が不正です: {file.Path}");
                }

                try { totalBytes = checked(totalBytes + file.Size); }
                catch (OverflowException) { throw new InvalidDataException("manifestの合計サイズが不正です。"); }
            }

            if (totalBytes > 200L * 1024 * 1024 * 1024)
                throw new InvalidDataException("manifestの合計サイズが上限を超えています。");
        }

        private static string NormalizePath(string path) => path.Replace("\\", "/");

        private static string EnsureTrailingDirectorySeparator(string path)
        {
            if (path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)) return path;
            return path + Path.DirectorySeparatorChar;
        }

        // ★修正: レジューム(Rangeリクエスト)とグローバル帯域制限、キャンセルトークンに対応
        private async Task DownloadFileWithProgressAsync(
            string downloadUrl,
            string destination,
            long hostSize,
            IProgress<SyncProgressInfo> progress,
            string fileName,
            int totalFiles,
            CancellationToken cancellationToken,bool official)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            if(!official) AddRequestHeaders(request);
            else request.Headers.UserAgent.ParseAdd($"IKsCraftSyncLauncher/{AppUpdater.CurrentAppVersion}");
            long localSize = 0;

            if (File.Exists(destination))
            {
                localSize = new FileInfo(destination).Length;
                if (localSize > 0 && localSize < hostSize)
                {
                    // サーバーへレジュームを要求
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(localSize, null);
                }
            }

            using var response = await (official ? OfficialClient : _httpClient).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            bool isPartial = response.StatusCode == HttpStatusCode.PartialContent;
            if (isPartial && (response.Content.Headers.ContentRange?.From != localSize ||
                response.Content.Headers.ContentRange?.Length != hostSize || response.Content.Headers.ContentRange?.To != hostSize-1))
                throw new InvalidDataException($"再開位置が一致しません: {fileName}");
            if (!isPartial)
            {
                Interlocked.Add(ref _totalBytesToDownload, localSize);
                localSize = 0; // サーバーが Partial Content を返さなかった場合は最初から取得
            }

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var fileStream = new FileStream(destination, isPartial ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);

            var buffer = new byte[65536];
            long totalRead = 0;
            int read;
            long effectiveFileTotalBytes = isPartial ? hostSize - localSize : hostSize;
            if (response.Content.Headers.ContentLength is long actual && actual!=effectiveFileTotalBytes)
                throw new InvalidDataException($"配布元のファイルサイズが一致しません。 {fileName}");
            var fileStopwatch = System.Diagnostics.Stopwatch.StartNew();
            long lastProgressReportMs = 0;

            using var inactivity=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            while (true)
            {
                inactivity.CancelAfter(TimeSpan.FromSeconds(45));
                read=await stream.ReadAsync(buffer.AsMemory(),inactivity.Token);
                inactivity.CancelAfter(Timeout.Infinite);
                if(read==0) break;
                cancellationToken.ThrowIfCancellationRequested();
                await WaitIfPausedAsync(cancellationToken);
                if (localSize + totalRead + read > hostSize)
                    throw new InvalidDataException($"受信サイズがmanifestの値を超えています: {fileName}");
                await fileStream.WriteAsync(buffer, 0, read, cancellationToken);
                totalRead += read;

                Interlocked.Add(ref _totalBytesDownloaded, read);

                // ★修正: グローバル帯域制限（全体の総受信サイズをベースに正確に遅延を計算）
                if (_maxKbps > 0)
                {
                    long globalDownloaded = Interlocked.Read(ref _totalBytesDownloaded);
                    double elapsedSec = _syncStopwatch.Elapsed.TotalSeconds;
                    if (elapsedSec > 0.05)
                    {
                        double currentSpeed = (double)globalDownloaded / elapsedSec; // bytes/sec
                        double targetSpeed = _maxKbps * 1024.0;
                        if (currentSpeed > targetSpeed)
                        {
                            double expectedTime = (double)globalDownloaded / targetSpeed;
                            double sleepSec = expectedTime - elapsedSec;
                            if (sleepSec > 0.01)
                            {
                                await Task.Delay((int)(sleepSec * 1000), cancellationToken);
                            }
                        }
                    }
                }

                long elapsedMs = fileStopwatch.ElapsedMilliseconds;
                if (elapsedMs - lastProgressReportMs >= 100 && totalRead < effectiveFileTotalBytes)
                {
                    lastProgressReportMs = elapsedMs;
                    ReportDownload(false);
                }
            }

            if (totalRead != effectiveFileTotalBytes)
                throw new EndOfStreamException($"ファイル受信が途中で終了しました: {fileName}");
            await fileStream.FlushAsync(cancellationToken);
            ReportDownload(true);

            void ReportDownload(bool finished)
            {
                lock (_progressLock)
                {
                    if (finished) _completedSyncFiles++;
                    progress.Report(SyncProgressInfo.Transfer(official ? "公式配布元から取得中" : "ホストから取得中",
                        Interlocked.Read(ref _totalBytesDownloaded), Interlocked.Read(ref _totalBytesToDownload),
                        _syncStopwatch.Elapsed.TotalSeconds, fileName) with
                    {
                        CompletedFiles = _completedSyncFiles,
                        TotalFiles = totalFiles
                    });
                }
            }
        }

        public void CleanupObsoleteFiles(string localRootPath, ModpackManifest hostManifest, IProgress<SyncProgressInfo>? progress = null)
        {
            var previous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var saved = Path.Combine(localRootPath,"manifest_local.json");
            if (File.Exists(saved))
            {
                try
                {
                    var old = JsonSerializer.Deserialize<ModpackManifest>(File.ReadAllText(saved));
                    if (old?.Files != null) foreach (var f in old.Files)
                        if (f?.Path != null) previous.Add(f.Path.Replace('\\','/'));
                }
                catch (JsonException) { /* Unknown local files must be kept. */ }
            }
            var targetDirs = PackSyncPolicy.Folders;
            var hostFiles = new HashSet<string>(
                PackSyncPolicy.GetFilesForSync(hostManifest, false).Select(f => f.Path.Replace("\\", "/")),
                StringComparer.OrdinalIgnoreCase);
            var failures = new List<string>();

            progress?.Report(SyncProgressInfo.Stage("不要ファイルを検索中", "整理中"));
            var obsolete = new List<string>();
            foreach (var dirName in targetDirs)
            {
                bool extended = PackSyncPolicy.Folders.Skip(4).Contains(dirName);
                if (extended && !previous.Any(p => p.StartsWith(dirName + "/",StringComparison.OrdinalIgnoreCase))) continue;
                string localDirPath = Path.Combine(localRootPath, dirName);
                if (!Directory.Exists(localDirPath)) continue;
                foreach (var file in BuildFiles.Files(localDirPath))
                {
                    string relativePath = Path.GetRelativePath(localRootPath, file).Replace("\\", "/");
                    if (PackSyncPolicy.PrivateFile(relativePath) || extended && !previous.Contains(relativePath)) continue;
                    if (PackSyncPolicy.IsInitialSyncOnly(relativePath, hostManifest)) continue;
                    if (!hostFiles.Contains(relativePath) && !ModExclusion.Excluded(relativePath, file))
                    {
                        obsolete.Add(file);
                    }
                }
            }

            for (int i = 0; i < obsolete.Count; i++)
            {
                string path = Path.GetRelativePath(localRootPath, obsolete[i]);
                try { File.Delete(obsolete[i]); } catch (Exception ex) { failures.Add($"{path} ({ex.Message})"); }
                progress?.Report(SyncProgressInfo.Files("不要ファイルを整理中", i + 1, obsolete.Count, path, "整理中"));
            }

            if (failures.Count > 0)
                throw new IOException($"不要ファイルを削除できませんでした:\n{string.Join("\n", failures.Take(10))}");
        }

        public async Task<string> CalculateHashAsync(string filePath, CancellationToken cancellationToken = default)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            return BitConverter.ToString(await sha256.ComputeHashAsync(stream, cancellationToken)).Replace("-", "").ToLowerInvariant();
        }

        private Task WaitIfPausedAsync(CancellationToken cancellationToken) =>
            _pauseController?.WaitIfPausedAsync(cancellationToken) ?? Task.CompletedTask;

        private sealed class DelegatingProgress<T> : IProgress<T>
        {
            private readonly Action<T> _report;
            public DelegatingProgress(Action<T> report) => _report = report;
            public void Report(T value) => _report(value);
        }
    }
}
