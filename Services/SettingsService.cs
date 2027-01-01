using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services
{
    public class SettingsService
    {
        private const string SettingsFileName = "settings.json";

        private readonly string _portableSettingsPath;
        private readonly string _fallbackSettingsPath;
        private readonly string _fallbackMarkerPath;
        private readonly string _errorLogPath;
        private readonly object _syncRoot = new();
        private string _settingsPath;
        private AppSettings? _cachedSettings;
        private string? _cachedJson;
        private string? _cachedSourcePath;
        private long _cachedLength = -1;
        private long _cachedWriteTimeUtcTicks = -1;
        private readonly System.Threading.Timer _debounceTimer;
        private AppSettings? _pendingDebouncedSettings;
        private const int DebounceMilliseconds = 300;

        public SettingsService()
        {
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            string localDataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "IKsCraftSyncLauncher");

            _portableSettingsPath = Path.Combine(baseDirectory, SettingsFileName);
            _fallbackSettingsPath = Path.Combine(localDataDirectory, SettingsFileName);
            _fallbackMarkerPath = Path.Combine(localDataDirectory, "settings.fallback-source");
            _errorLogPath = Path.Combine(localDataDirectory, "settings-errors.log");
            _settingsPath = SelectInitialSettingsPath(baseDirectory);
            _debounceTimer = new System.Threading.Timer(
                OnDebounceTick,
                null,
                System.Threading.Timeout.Infinite,
                System.Threading.Timeout.Infinite);
        }

        /// <summary>
        /// キーストローク等の高頻度変更で全設定の書き込みを1回に束ねる。
        /// 重要な保存(同期確定・履歴追加)は従来どおり SaveSettings を使う。
        /// </summary>
        public void SaveSettingsDebounced(AppSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            lock (_syncRoot)
            {
                _pendingDebouncedSettings = settings;
            }
            _debounceTimer.Change(DebounceMilliseconds, System.Threading.Timeout.Infinite);
        }

        /// <summary>保留中のデバウンス保存を即座に書き込む(終了時・ウィンドウ閉じ時)。</summary>
        public void FlushPendingSave()
        {
            AppSettings? pending;
            lock (_syncRoot)
            {
                pending = _pendingDebouncedSettings;
                _pendingDebouncedSettings = null;
            }
            if (pending != null) SaveSettings(pending);
        }

        private void OnDebounceTick(object? state)
        {
            try { FlushPendingSave(); }
            catch
            {
                // 保存失敗は SaveSettings 側の LastError と settings-errors.log に残る。
            }
        }

        /// <summary>現在利用中の設定ファイルのパス。</summary>
        public string SettingsPath
        {
            get
            {
                lock (_syncRoot) return _settingsPath;
            }
        }

        /// <summary>直近に発生した設定入出力エラー。フォールバックで復旧した場合も確認できる。</summary>
        public Exception? LastError { get; private set; }

        /// <summary>常時書き込み可能なデータフォルダ(ログ・レポート・更新ステージング用)。</summary>
        public string DataDirectory
        {
            get
            {
                lock (_syncRoot) return Path.GetDirectoryName(_fallbackSettingsPath)!;
            }
        }

        // 設定の読み込み
        public AppSettings LoadSettings()
        {
            lock (_syncRoot)
            {
                foreach (var candidate in GetLoadCandidates())
                {
                    if (!File.Exists(candidate.SourcePath)) continue;

                    try
                    {
                        var settings = LoadFromFile(candidate.SourcePath);
                        _settingsPath = candidate.SavePath;
                        LastError = null;
                        return settings;
                    }
                    catch (Exception ex)
                    {
                        RecordError($"設定の読み込み ({candidate.SourcePath})", ex);
                    }
                }

                return _cachedSettings ??= CreateDefaultSettings();
            }
        }

        // 設定の保存
        public void SaveSettings(AppSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);

            lock (_syncRoot)
            {
                NormalizeSettings(settings);
                string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });

                try
                {
                    if (TryUseUnchangedFile(settings, json))
                    {
                        LastError = null;
                        return;
                    }

                    SaveToFile(_settingsPath, settings, json);
                    LastError = null;
                    return;
                }
                catch (Exception primaryError)
                {
                    RecordError($"設定の保存 ({_settingsPath})", primaryError);

                    if (PathsEqual(_settingsPath, _fallbackSettingsPath)) return;

                    try
                    {
                        SaveToFile(_fallbackSettingsPath, settings, json);
                        _settingsPath = _fallbackSettingsPath;
                    }
                    catch (Exception fallbackError)
                    {
                        RecordError($"設定のフォールバック保存 ({_fallbackSettingsPath})", fallbackError);
                        return;
                    }

                    try
                    {
                        WriteAtomically(_fallbackMarkerPath, Path.GetFullPath(_portableSettingsPath));
                    }
                    catch (Exception markerError)
                    {
                        RecordError($"設定のフォールバック元記録 ({_fallbackMarkerPath})", markerError);
                    }
                }
            }
        }

        private string SelectInitialSettingsPath(string baseDirectory)
        {
            bool portableExists = File.Exists(_portableSettingsPath);
            bool fallbackExists = File.Exists(_fallbackSettingsPath);

            if (portableExists && fallbackExists)
            {
                // 通常は同梱されたポータブル設定を優先する。同じ実行フォルダから
                // LocalAppData へ退避した記録がある場合だけ、新しい退避設定を継続利用する。
                if (FallbackBelongsToCurrentPortableLocation() &&
                    GetLastWriteTimeOrMinValue(_fallbackSettingsPath) > GetLastWriteTimeOrMinValue(_portableSettingsPath))
                {
                    return _fallbackSettingsPath;
                }

                return _portableSettingsPath;
            }

            if (portableExists) return _portableSettingsPath;
            if (fallbackExists) return _fallbackSettingsPath;

            return CanWriteToDirectory(baseDirectory) ? _portableSettingsPath : _fallbackSettingsPath;
        }

        private IEnumerable<(string SourcePath, string SavePath)> GetLoadCandidates()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string alternatePath = PathsEqual(_settingsPath, _portableSettingsPath)
                ? _fallbackSettingsPath
                : _portableSettingsPath;

            foreach (string savePath in new[] { _settingsPath, alternatePath })
            {
                if (seen.Add(savePath)) yield return (savePath, savePath);

                string backupPath = savePath + ".bak";
                if (seen.Add(backupPath)) yield return (backupPath, savePath);
            }
        }

        private AppSettings LoadFromFile(string sourcePath)
        {
            var info = new FileInfo(sourcePath);
            info.Refresh();
            if (_cachedSettings != null &&
                PathsEqual(sourcePath, _cachedSourcePath) &&
                info.Length == _cachedLength &&
                info.LastWriteTimeUtc.Ticks == _cachedWriteTimeUtcTicks)
            {
                return _cachedSettings;
            }

            string json = File.ReadAllText(sourcePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json)
                ?? throw new InvalidDataException("設定ファイルの内容が空です。");

            if (!settings.DashboardPortMigrated)
            {
                settings.StatusDashboardUrl = DashboardUrl.MigrateSavedUrl(settings.StatusDashboardUrl ?? "");
                settings.DashboardPortMigrated = true;
            }
            NormalizeSettings(settings);
            info.Refresh();
            UpdateCache(settings, json, info, sourcePath);
            return settings;
        }

        private bool TryUseUnchangedFile(AppSettings settings, string json)
        {
            if (!string.Equals(json, _cachedJson, StringComparison.Ordinal) ||
                !File.Exists(_settingsPath) ||
                !PathsEqual(_settingsPath, _cachedSourcePath))
            {
                return false;
            }

            var currentInfo = new FileInfo(_settingsPath);
            currentInfo.Refresh();
            if (currentInfo.Length != _cachedLength ||
                currentInfo.LastWriteTimeUtc.Ticks != _cachedWriteTimeUtcTicks)
            {
                return false;
            }

            _cachedSettings = settings;
            return true;
        }

        private void SaveToFile(string path, AppSettings settings, string json)
        {
            WriteAtomically(path, json);
            var info = new FileInfo(path);
            info.Refresh();
            UpdateCache(settings, json, info, path);
        }

        private static void WriteAtomically(string destinationPath, string contents)
        {
            string? directory = Path.GetDirectoryName(destinationPath);
            if (string.IsNullOrWhiteSpace(directory))
                throw new InvalidOperationException("設定ファイルの保存先を特定できませんでした。");

            Directory.CreateDirectory(directory);
            string tempPath = Path.Combine(directory, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
            string backupPath = destinationPath + ".bak";

            try
            {
                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    4096,
                    FileOptions.WriteThrough))
                {
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true))
                    {
                        writer.Write(contents);
                        writer.Flush();
                    }
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(destinationPath))
                {
                    try
                    {
                        File.Replace(tempPath, destinationPath, backupPath, ignoreMetadataErrors: true);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        File.Copy(destinationPath, backupPath, overwrite: true);
                        File.Move(tempPath, destinationPath, overwrite: true);
                    }
                    catch (IOException) when (File.Exists(tempPath))
                    {
                        // FAT 等で File.Replace が利用できない場合も、同一ディレクトリ内の
                        // rename を使ってポータブル保存を継続する。
                        File.Copy(destinationPath, backupPath, overwrite: true);
                        File.Move(tempPath, destinationPath, overwrite: true);
                    }
                }
                else
                {
                    File.Move(tempPath, destinationPath);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // 一時ファイルの削除失敗は、本来の保存結果を上書きしない。
                }
            }
        }

        private void UpdateCache(AppSettings settings, string json, FileInfo info, string sourcePath)
        {
            _cachedSettings = settings;
            _cachedJson = json;
            _cachedSourcePath = sourcePath;
            _cachedLength = info.Length;
            _cachedWriteTimeUtcTicks = info.LastWriteTimeUtc.Ticks;
        }

        private void RecordError(string operation, Exception exception)
        {
            LastError = exception;
            string message = $"[{DateTimeOffset.Now:O}] {operation}: {exception}\r\n";
            Trace.TraceError(message);

            try
            {
                string? logDirectory = Path.GetDirectoryName(_errorLogPath);
                if (!string.IsNullOrWhiteSpace(logDirectory)) Directory.CreateDirectory(logDirectory);
                File.AppendAllText(_errorLogPath, message, new UTF8Encoding(false));
            }
            catch
            {
                // ログ保存先も利用できない場合は Trace の記録を残す。
            }
        }

        private static bool CanWriteToDirectory(string directory)
        {
            string probePath = Path.Combine(directory, $".craftsync-write-test-{Guid.NewGuid():N}.tmp");
            try
            {
                using (new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                File.Delete(probePath);
                return true;
            }
            catch
            {
                try
                {
                    if (File.Exists(probePath)) File.Delete(probePath);
                }
                catch { }
                return false;
            }
        }

        private static DateTime GetLastWriteTimeOrMinValue(string path)
        {
            try { return File.GetLastWriteTimeUtc(path); }
            catch { return DateTime.MinValue; }
        }

        private bool FallbackBelongsToCurrentPortableLocation()
        {
            try
            {
                if (!File.Exists(_fallbackMarkerPath)) return false;
                string sourcePath = File.ReadAllText(_fallbackMarkerPath).Trim();
                return PathsEqual(sourcePath, _portableSettingsPath);
            }
            catch
            {
                return false;
            }
        }

        private static bool PathsEqual(string? left, string? right)
        {
            return left != null && right != null &&
                string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }

        private static void NormalizeSettings(AppSettings settings)
        {
            settings.SharedPacks ??= new List<SharedPack>();
            settings.SyncHistory ??= new List<SyncHistoryEntry>();
            settings.KnownClients ??= new List<KnownClientRecord>();
            settings.FavoritePacks ??= new List<string>();
            settings.RecentPacks ??= new List<string>();
            if (string.IsNullOrWhiteSpace(settings.ClientId)) settings.ClientId = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(settings.ClientDisplayName)) settings.ClientDisplayName = Environment.MachineName;
            settings.LastHostUrl = HostConnectionService.NormalizeUrl(settings.LastHostUrl);
            settings.ConnectionMode = HostConnectionService.NormalizeMode(
                settings.ConnectionMode,
                settings.LastHostUrl);
            if (string.IsNullOrWhiteSpace(settings.AppUpdateVersion) ||
                (settings.AppUpdateVersion == "1.0.0" &&
                 string.IsNullOrWhiteSpace(settings.AppUpdateFilePath) &&
                 string.IsNullOrWhiteSpace(settings.AppUpdateChangelog)))
            {
                settings.AppUpdateVersion = AppUpdater.CurrentAppVersion;
            }
            settings.MaxDownloadSpeedKbps = Math.Max(0, settings.MaxDownloadSpeedKbps);
            settings.MaxParallelDownloads = Math.Clamp(settings.MaxParallelDownloads, 1, 8);
            settings.ClientAllocatedMemoryGb = Math.Clamp(settings.ClientAllocatedMemoryGb, 2, 16);
            settings.HostMonitorSelectedTab = Math.Clamp(settings.HostMonitorSelectedTab, 0, 3);
            foreach (var pack in settings.SharedPacks)
            {
                if (string.IsNullOrWhiteSpace(pack.Id)) pack.Id = Guid.NewGuid().ToString("N");
                pack.AllocatedMemoryGb = Math.Clamp(pack.AllocatedMemoryGb, 2, 16);
                pack.PackVersion = Math.Max(1, pack.PackVersion);
                pack.InitialSyncOnlyPatterns ??= new List<string>();
                pack.InitialSyncOnlyPatterns =
                    PackSyncPolicy.NormalizeInitialSyncOnlyPatterns(
                        pack.InitialSyncOnlyPatterns.Count > 0
                            ? pack.InitialSyncOnlyPatterns
                            : PackSyncPolicy.DefaultInitialSyncOnlyPatterns);
            }
            settings.KnownClients = settings.KnownClients
                .Where(client => client != null && !string.IsNullOrWhiteSpace(client.ClientId))
                .GroupBy(client => client.ClientId.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(client => client.LastSeenUtc).First())
                .OrderByDescending(client => client.LastSeenUtc)
                .Take(500)
                .ToList();
            foreach (var client in settings.KnownClients)
            {
                client.ClientId = NormalizeClientText(client.ClientId, 128);
                client.ReportedName = NormalizeClientText(client.ReportedName, 128);
                client.CustomDisplayName = NormalizeClientText(client.CustomDisplayName, 128);
                client.LauncherVersion = NormalizeClientText(client.LauncherVersion, 32);
                client.LastPackName = NormalizeClientText(client.LastPackName, 128);
                client.LastPackVersion = Math.Max(0, client.LastPackVersion);
                if (client.FirstSeenUtc == default) client.FirstSeenUtc = client.LastSeenUtc == default ? DateTime.UtcNow : client.LastSeenUtc;
                if (client.LastSeenUtc == default) client.LastSeenUtc = client.FirstSeenUtc;
            }
            if (settings.SyncHistory.Count > 100) settings.SyncHistory.RemoveRange(100, settings.SyncHistory.Count - 100);
            if (settings.RecentPacks.Count > 10) settings.RecentPacks.RemoveRange(10, settings.RecentPacks.Count - 10);

            settings.HostAnnouncement = NormalizeClientText(settings.HostAnnouncement, 512);
            settings.AutoSyncIntervalMinutes = Math.Clamp(settings.AutoSyncIntervalMinutes, 1, 1440);
            settings.RecentHostUrls ??= new List<string>();
            settings.RecentHostUrls = settings.RecentHostUrls
                .Where(url => !string.IsNullOrWhiteSpace(url))
                .Select(url => url.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();

            settings.BasicModInstallations ??= new List<BasicModEntry>();
            settings.BasicModInstallations = settings.BasicModInstallations
                .Where(entry => entry != null && !string.IsNullOrWhiteSpace(entry.ModName))
                .GroupBy(entry => entry.ModName.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .Take(ModSidePolicy.MaxEntries)
                .ToList();
            foreach (var entry in settings.BasicModInstallations)
                entry.ModName = NormalizeClientText(entry.ModName, 80);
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

        // 初期状態（デフォルト設定）の作成
        private AppSettings CreateDefaultSettings()
        {
            string dataDirectory = PathsEqual(_settingsPath, _fallbackSettingsPath)
                ? Path.GetDirectoryName(_fallbackSettingsPath)!
                : AppDomain.CurrentDomain.BaseDirectory;

            return new AppSettings
            {
                ClientInstancesFolder = Path.Combine(dataDirectory, "ClientInstances"),
                SharedPacks = new List<SharedPack>(),
                DashboardPortMigrated = true,
                LastHostUrl = "http://localhost:9123"
            };
        }
    }
}
